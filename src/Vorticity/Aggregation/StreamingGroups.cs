using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Compute;
using Vorticity.Execution;
using Vorticity.Expressions;
using Vorticity.Paging;
using Vorticity.Scanning;
using Vorticity.Types;
using Vorticity.Writing;

namespace Vorticity.Aggregating;

/// <summary>
/// The batches of a group by whose key the statistics say is sorted: a group is final as soon as a
/// row of a greater key is read, so after each batch every group but the last one met, and the
/// null group, goes out, in key order. The first batch waits for the first group closed, not for the
/// file; the memory is the groups still open.
/// </summary>
/// <remarks>
/// <para>
/// The operators on groups run on each closed table of groups in the order written: a filter on
/// its results, a window by counting, and an order on the key ascending, which the stream already
/// is. Once a window has delivered its last group the scan is asked for nothing more.
/// </para>
/// <para>
/// The groups closed keep the table they came in, given like any other's (<see cref="TableRows"/>): the open ones move to a
/// new one, which takes the rows to come. When the memory is short that one is let go rather than written, since its rows can
/// be read again: the rest of the result is then the query's over the rows of the groups not delivered, by the pass that
/// lays its groups out in pages (<see cref="GiveOverAsync"/>).
/// </para>
/// </remarks>
internal sealed class StreamingGroupBatches : ResultBatches
{
    private readonly AggregationQuery _query;
    private readonly CancellationToken _cancellationToken;
    private readonly int _batchRows;

    // What the windows have left, counted from one closed table to the next, and where the groups delivered end.
    private readonly WindowsLeft _windows;
    private readonly StreamMark _mark;

    // On a key its zones prove final as the read goes: the floors, and the first row not read yet.
    private readonly ZoneFinality? _zones;
    private long _nextRow;

    private WorkOwner? _owner;
    private PartLane? _lane;
    private Func<AggregationPartition>? _newTable;

    // The table that takes the rows, and the one its open groups are moving to; the closed groups of the last one that had
    // some, a batch at a time.
    private AggregationPartition? _table;
    private AggregationPartition? _next;
    private TableRows? _rows;

    // The table whose groups were all given, for the rows after those the other takes; and what the last ones were read by.
    private AggregationPartition? _spare;
    private TableRows? _reader;

    // The groups of a table that are closed, in the order they go out, and those still open.
    private ScratchBlock<int> _closed;
    private int _closedCount;
    private ScratchBlock<int> _open;
    private int _openCount;

    // The batch the reader holds, and the rows given before it.
    private PartSlate? _given;
    private RecordBatch? _current;
    private long _position;

    // The scan of the query, and the one its rows are read by, on one lane.
    private ScanSpec? _spec;
    private ScanSpec? _pass;
    private IAsyncEnumerator<RecordBatch>? _inner;

    // On several lanes: the ranges grouped side by side, their rows, how many were followed, the one that is being, and what
    // each did.
    private StreamingRanges<AggregationPartition>? _ranges;
    private RowRange[] _rangeRows = [];
    private int _followed;
    private AggregationPartition? _range;
    private List<AggregationRun.Lane>? _lanes;
    private long _mergeTicks;

    // Whether a range takes in the groups open before it, rather than they its own: a sorted key of one column, and states
    // that merge alike whichever comes first.
    private bool _absorbs;

    // The blocks the zone maps settle: what the rest of the rows need once they stream on one lane (NarrowAsync).
    private ZoneSettling? _settling;

    // The rest of the result, once the stream gave it over, and what the stream had done by then.
    private GroupBatches? _rest;
    private VortexExpr? _window;
    private long _peakGroups;
    private long _peakBytes;

    private long _started;
    private bool _begun;
    private bool _drained;
    private bool _done;

    internal StreamingGroupBatches(AggregationQuery query, CancellationToken cancellationToken, ZoneFinality? zones = null)
    {
        _query = query;
        _cancellationToken = cancellationToken;
        _zones = zones;
        int asked = query.Host.Spec().Options.BatchRows;
        _batchRows = asked > 0 ? asked : GroupBatches.Rows;
        _windows = new WindowsLeft(query, inKeyOrder: query.Plan.Keys.Length == 1);
        _mark = new StreamMark(query, zones is null ? Streaming(query) : 0);
    }

    /// <summary>
    /// The component of a query's key its groups stream on, or -1: the first the statistics say is
    /// sorted, or the source reads in its order when asked (<see cref="IRowsCapability.OrdersOnAsking"/>),
    /// and no order but those that start with it, all one way. Descending, the rows are read in the
    /// component's order backwards.
    /// </summary>
    /// <remarks>
    /// Backwards, a group's rows come last first and a window before the order would take the groups
    /// from the other end, so a descending order streams only where nothing before it reads an order:
    /// no window, no first or last row, no tie, no custom aggregate. And only under a window after it,
    /// which stops the read: that is what the backward read is for, where a whole read is the
    /// blocking pass's, on every lane and with the blocks the zone maps settle.
    /// </remarks>
    internal static int Streaming(AggregationQuery query)
    {
        ColumnShape[] keys = query.Plan.Keys;
        ScanSource source = query.Host.Source;
        int streaming = -1;
        for (int c = 0; c < keys.Length && streaming < 0; c++)
        {
            streaming = AggregationEngine.IsSorted(source, keys[c]) || source.Rows.OrdersOnAsking(keys[c].Column.Field, StopsEarly(query)) ? c : -1;
        }

        if (streaming < 0)
        {
            return -1;
        }

        bool? descending = null;
        bool windowFirst = false;
        bool bounded = query.Take != long.MaxValue;
        foreach (GroupOperator op in query.Operators)
        {
            if (op is GroupWindow window)
            {
                windowFirst |= descending is null;
                bounded |= descending is not null && window.Take != long.MaxValue;
            }
            else if (op is GroupOrder order)
            {
                if (order.Keys[0].Field.Component != streaming || (descending is { } way && way != order.Keys[0].Descending))
                {
                    return -1;
                }

                descending = order.Keys[0].Descending;
            }
        }

        return descending == true && (windowFirst || !bounded || !OrderFree(query.Plan)) ? -1 : streaming;
    }

    /// <summary>Whether a take or a window stops the query's read early: what a source's order asked for is worth most to (<see cref="IRowsCapability.OrdersOnAsking"/>).</summary>
    internal static bool StopsEarly(AggregationQuery query)
    {
        if (query.Take != long.MaxValue)
        {
            return true;
        }

        foreach (GroupOperator op in query.Operators)
        {
            if (op is GroupWindow { Take: not long.MaxValue })
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Whether every aggregate of the plan gives the same answer whatever the order its rows come in.</summary>
    private static bool OrderFree(AggregationPlan plan)
    {
        foreach (IAggregateNode aggregate in plan.Aggregates)
        {
            if (aggregate.Kind is AggregateKind.First or AggregateKind.Last or AggregateKind.MinBy or AggregateKind.MaxBy or AggregateKind.Custom)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Whether a query that streams orders its groups on the streaming component descending: its rows are then read backwards.</summary>
    internal static bool Descends(AggregationQuery query)
    {
        foreach (GroupOperator op in query.Operators)
        {
            if (op is GroupOrder order)
            {
                return order.Keys[0].Descending;
            }
        }

        return false;
    }

    internal override Work? Work => _rest is { } rest ? rest.Work : _done ? null : _owner?.Work;

    internal override RecordBatch Built => _rest?.Built ?? _current!;

    [AsyncMethodBuilder(typeof(KeptAsyncMethodBuilder<>))]
    internal override async ValueTask<bool> BuildAsync()
    {
        if (_rest is not null)
        {
            return await RestAsync().ConfigureAwait(false);
        }

        if (_done)
        {
            return false;
        }

        GiveBack();
        if (!_begun)
        {
            await StartAsync().ConfigureAwait(false);
        }

        while (true)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            if (_rows is { } rows)
            {
                if (await rows.NextAsync(_cancellationToken).ConfigureAwait(false) is { } slate)
                {
                    Give(slate);
                    return true;
                }

                _rows = null;
                _spare ??= rows.TakeEmptied();
                if (_spare is null || !rows.IsOf(_spare))
                {
                    await rows.DisposeAsync().ConfigureAwait(false);
                }
            }

            // No other group goes out once a window gave its last: nothing more is read.
            if (_drained || _windows.IsServed)
            {
                await EndAsync().ConfigureAwait(false);
                return false;
            }

            if (!await TryAdvanceAsync().ConfigureAwait(false))
            {
                await GiveOverAsync().ConfigureAwait(false);
                return await RestAsync().ConfigureAwait(false);
            }
        }
    }

    public override async ValueTask DisposeAsync()
    {
        ReaderIsDone();
        if (_rest is not null)
        {
            await _rest.DisposeAsync().ConfigureAwait(false);
        }

        await EndAsync().ConfigureAwait(false);
        _current?.Dispose();
    }

    /// <summary>The batch of <paramref name="slate"/> is the current one.</summary>
    private void Give(PartSlate slate)
    {
        if (_position == 0)
        {
            _query.Plan.LastFirstBatchTicks = Stopwatch.GetTimestamp() - _started;
        }

        _given = slate;
        _current = RecordBatch.Over(slate.Arena, slate.Root, _position, _current);
        _position += slate.Rows;
    }

    /// <summary>The batch the reader came back from goes back to its lane.</summary>
    private void GiveBack()
    {
        _current?.Dispose();
        if (_given is { } given)
        {
            _given = null;
            given.Give();
        }
    }

    /// <summary>
    /// The next batch of rows, or range of them, taken in, and the groups it closed ready to be read; false when the memory
    /// does not hold the open groups, or let them go: the rest of the result is to be given over.
    /// </summary>
    private async ValueTask<bool> TryAdvanceAsync()
    {
        try
        {
            if (_ranges is not null)
            {
                return await FollowAsync().ConfigureAwait(false);
            }

            if (await _inner!.MoveNextAsync().ConfigureAwait(false))
            {
                RecordBatch batch = _inner.Current;
                await _table!.ProcessAsync(batch, _cancellationToken).ConfigureAwait(false);
                _nextRow = Math.Max(_nextRow, batch.StartRow + batch.RowCount);
                return await CloseAsync(all: false).ConfigureAwait(false);
            }

            // The blocks the zone maps settled after the last batch are folded before the end.
            await _table!.EndRangeAsync(_started, _cancellationToken).ConfigureAwait(false);
            return await DrainAsync().ConfigureAwait(false);
        }
        catch (VortexMemoryException)
        {
            return false;
        }
    }

    /// <summary>The next range of rows, grouped on its lane, follows those before it as its batches would have.</summary>
    private async ValueTask<bool> FollowAsync()
    {
        AggregationPartition? range;
        try
        {
            range = _range = await _ranges!.NextAsync().ConfigureAwait(false);
        }
        catch (VortexMemoryException)
        {
            // A batch of the range did not fit beside the others.
            await NarrowAsync().ConfigureAwait(false);
            return true;
        }

        if (range is null)
        {
            return await DrainAsync().ConfigureAwait(false);
        }

        await range.PinAsync(_cancellationToken).ConfigureAwait(false);
        if (range.IsLost)
        {
            await NarrowAsync().ConfigureAwait(false);
            return true;
        }

        // On a key its zones prove final, most of a range's groups are closed by the floor its own rows raise: the few groups
        // left open go into the range, which becomes the table, rather than every group of the range into them. On 4M rows of
        // a key late by 2 500 at fourteen lanes, following put 31 ranges of 33 000 groups each into the open ones, in series:
        // 6.3 ms of 15.7. On a sorted key, every group of a range is closed but its last, and one value is open before it.
        long merging = Stopwatch.GetTimestamp();
        AggregationPartition open = _table!;
        await open.PinAsync(_cancellationToken).ConfigureAwait(false);
        if (open.IsLost)
        {
            return false;
        }

        (long arrays, long bytes, long copied) = range.Growth;
        AggregationRun.Lane lane = new AggregationRun.Lane(range.ActiveTicks, range.Ranges, range.GroupsAtEnd, range.RowsFolded, arrays, bytes, copied);
        if ((_zones is not null || _absorbs) && open.GroupCount < range.GroupCount)
        {
            range.Unpin();
            await range.TakeInAsync(open, groups: null, isEarlier: true, _cancellationToken).ConfigureAwait(false);
            await range.PinAsync(_cancellationToken).ConfigureAwait(false);
            if (range.IsLost)
            {
                open.Unpin();
                await NarrowAsync().ConfigureAwait(false);
                return true;
            }

            _table = range;
            _range = null;
            open.Dispose();
        }
        else
        {
            open.Unpin();
            await open.TakeInAsync(range, groups: null, isEarlier: false, _cancellationToken).ConfigureAwait(false);
            _range = null;
            range.Dispose();
        }

        _mergeTicks += Stopwatch.GetTimestamp() - merging;
        _nextRow = _rangeRows[_followed++].End;
        (_lanes ??= []).Add(lane);
        return await CloseAsync(all: false).ConfigureAwait(false);
    }

    /// <summary>
    /// The ranges let go once the memory does not hold one, each in flight with what it held, and the rows from the first of
    /// that one on streamed through the table on one lane, which lets each group go as it closes where a range
    /// holds every group of its rows: under 16 to 192 MiB, fourteen lanes of the distinct users of each
    /// day failed where one stream fit.
    /// </summary>
    private async ValueTask NarrowAsync()
    {
        StreamingRanges<AggregationPartition> ranges = _ranges!;
        _ranges = null;
        _range?.Dispose();
        _range = null;
        await ranges.DisposeAsync().ConfigureAwait(false);
        RowRange rest = new RowRange(_rangeRows[_followed].Start, _rangeRows[^1].End);
        if (_settling is not null)
        {
            _table!.Settle(_settling, rest);
        }

        _inner = _query.Host.Source.Rows.BatchesAsync(_pass! with { Rows = rest }, _query.Host.Counters).GetAsyncEnumerator(_cancellationToken);
    }

    /// <summary>The end of the rows: every group closes, the null group last, and the plan keeps what the run did.</summary>
    private async ValueTask<bool> DrainAsync()
    {
        AggregationPartition table = _table!;
        (long arrays, long bytes, long copied) = table.Growth;
        AggregationRun.Lane[] lanes = _lanes is null
            ? [new AggregationRun.Lane(Stopwatch.GetTimestamp() - _started, 1, table.GroupCount, table.RowsFolded, arrays, bytes, copied)]
            : [.. _lanes];
        _query.Plan.LastRun = new AggregationRun(lanes, _mergeTicks, _lanes?.Count ?? 0, table.Present);
        _query.Plan.LastKeyBlocks = table.Blocks;
        _drained = true;
        return await CloseAsync(all: true).ConfigureAwait(false);
    }

    /// <summary>
    /// The groups now final leave with their table, chosen by the operators, and the open ones go on in a new one; every group
    /// at the end. False when the memory let the table go, or has no room to choose among them.
    /// </summary>
    private async ValueTask<bool> CloseAsync(bool all)
    {
        AggregationPartition table = _table!;
        await table.PinAsync(_cancellationToken).ConfigureAwait(false);
        if (table.IsLost)
        {
            return false;
        }

        _query.Plan.Held(table.GroupCount);
        long? floor = all ? long.MaxValue : _zones?.Floor(_nextRow);
        Close(table, all, floor);
        if (_closedCount == 0)
        {
            table.Unpin();
            return true;
        }

        if (!all)
        {
            AggregationPartition next = _next = NextTable();
            next.GoOn(table);
            await next.TakeInAsync(table, new BlockSlice<int>(_open, 0, _openCount), isEarlier: false, _cancellationToken).ConfigureAwait(false);
            _mark.Read(table, _zones is null ? null : floor);
        }

        table.Close(_closed.AsSpan(0, _closedCount));
        _table = _next;
        _next = null;
        TableRows rows = _rows = _reader ??= new TableRows(table, _lane!);
        rows.Again(table);
        if (!await rows.TryChooseAsync(_cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        _query.Plan.LastGroups += _closedCount;
        if (!all)
        {
            _mark.Set(_query.Plan.LastGroups, _windows);
        }

        return true;
    }

    /// <summary>The table for the rows to come: the one whose groups were given, unless the memory let it go meanwhile.</summary>
    private AggregationPartition NextTable()
    {
        AggregationPartition? spare = _spare;
        _spare = null;
        if (spare is { IsLost: false })
        {
            return spare;
        }

        spare?.Dispose();
        return _newTable!();
    }

    /// <summary>
    /// The groups of <paramref name="table"/> now final, in key order (<see cref="_closed"/>), and the open ones: the group of
    /// the last key met and the null group, or none at the end, the null group then going out last. On a key its zones prove
    /// final, those below <paramref name="floor"/>, the smallest key a row to come can hold.
    /// </summary>
    private void Close(AggregationPartition table, bool all, long? floor)
    {
        GroupKeys keys = table.Keys!;
        int count = keys.Count;
        int nullComponent = table.ComponentNull;
        int last = all ? -1 : table.LastValueGroup;
        Scratch.Grow(ref _closed, count);
        Scratch.Grow(ref _open, count);
        _closedCount = 0;
        _openCount = 0;
        for (int g = 0; g < count; g++)
        {
            int component = table.ComponentOf(g);
            if (_zones is null ? component == nullComponent || component == last : !keys.Below(g, floor!.Value))
            {
                // Open, and at the end the groups of the null component, which go out last.
                _open[_openCount++] = g;
                continue;
            }

            _closed[_closedCount++] = g;
        }

        if (table.Front is >= 0 and int front && _closed.AsSpan(0, _closedCount).IndexOf(front) is > 0 and int place)
        {
            // The value open before a range that did not meet it, numbered after the range's: it goes out first.
            _closed.AsSpan(0, place).CopyTo(_closed.AsSpan(1));
            _closed[0] = front;
        }

        if (_zones is not null && _closedCount > 1)
        {
            // Final together, they go out in the order of their keys, which the stream is in.
            keys.SortByKey(_closed.AsSpan(0, _closedCount));
        }

        if (all)
        {
            _open.AsSpan(0, _openCount).CopyTo(_closed.AsSpan(_closedCount));
            _closedCount += _openCount;
            _openCount = 0;
        }
    }

    /// <summary>
    /// Gives the rest of the result over to the pass that lays its groups out in pages: everything the stream holds goes
    /// back, and the pass takes the rows of the groups not delivered, whose windows count on from where they stood. It puts
    /// them in the stream's order when the query asks for none.
    /// </summary>
    private async ValueTask GiveOverAsync()
    {
        AggregationPlan plan = _query.Plan;
        _window = _query.Host.Counters.Window;
        AggregationQuery rest = _mark.Rest(_query, _spec!, Descends(_query));
        await StopAsync().ConfigureAwait(false);
        (_peakGroups, _peakBytes) = (plan.PeakGroups, plan.LastPeakBytes);
        _rest = new GroupBatches(rest, _cancellationToken, _position);
    }

    /// <summary>The next batch of the rest given over; what the stream did before counted in the plan's metrics at its end.</summary>
    private async ValueTask<bool> RestAsync()
    {
        AggregationPlan plan = _query.Plan;
        bool any = await _rest!.BuildAsync().ConfigureAwait(false);
        _query.Host.Counters.Window = _window;
        if (!any && !_done)
        {
            plan.LastGroups += _mark.Groups;
            plan.Held(_peakGroups);
            plan.LastPeakBytes = Math.Max(plan.LastPeakBytes, _peakBytes);
            Close();
        }

        return any;
    }

    /// <summary>The end of the stream, however far it was read.</summary>
    private async ValueTask EndAsync()
    {
        if (!_done)
        {
            Close();
            await StopAsync().ConfigureAwait(false);
        }
    }

    /// <summary>The scan's claim given back.</summary>
    private void Close()
    {
        _done = true;
        if (_begun)
        {
            _query.Host.End();
        }
    }

    /// <summary>The reads stopped and awaited, then everything the stream holds given back.</summary>
    private async ValueTask StopAsync()
    {
        GiveBack();
        if (_ranges is not null)
        {
            await _ranges.DisposeAsync().ConfigureAwait(false);
            _ranges = null;
        }

        if (_inner is not null)
        {
            await _inner.DisposeAsync().ConfigureAwait(false);
            _inner = null;
        }

        if (_rows is not null)
        {
            await _rows.DisposeAsync().ConfigureAwait(false);
            _rows = null;
        }

        _table?.Dispose();
        _next?.Dispose();
        _range?.Dispose();
        _spare?.Dispose();
        (_table, _next, _range, _spare) = (null, null, null, null);
        _lane?.Dispose();
        _lane = null;
        _mark.Release();
        Scratch.Return(ref _closed);
        Scratch.Return(ref _open);
        if (_owner is not null)
        {
            _query.Plan.Ended(_owner.Work);
            _owner.Dispose();
            _owner = null;
        }
    }

    private async ValueTask StartAsync()
    {
        AggregationHost host = _query.Host;
        host.Begin();
        _begun = true;
        Work work = (_owner = new WorkOwner(QueryMemoryBudget.Start(host.Source.Session))).Work;
        _started = Stopwatch.GetTimestamp();
        AggregationPlan plan = _query.Plan;
        plan.HoldsNoGroup();
        plan.LastGroups = 0;
        (ColumnShape[] columns, int[] inputs) = AggregationEngine.Columns(plan, new AggregateSlot?[plan.Aggregates.Length]);
        ScanSpec spec = await host.AlignedSpecAsync(plan, _query.RowFilter, _cancellationToken, _query.Operators).ConfigureAwait(false);
        _spec = spec;
        _lane = new PartLane(new PartBuilder(_query, _batchRows), work, whole: true, _windows);
        ScanSpec pass = AggregationEngine.PassSpec(spec, columns, plan, host.Source.Schema);
        int streaming = _mark.Component;

        // A source that brings the rows in the component's order when asked is asked, backwards
        // when descending: a dataset's key-ordered read. A sorted column read descending has its
        // splits come last one first, each in file order, which is all a group by needs: the group
        // a batch leaves open is that of its first row, and its other groups are final.
        FieldExpr ordered = plan.Keys[streaming].Column.Field;
        bool descending = Descends(_query);
        bool sorted = AggregationEngine.IsSorted(host.Source, plan.Keys[streaming]);
        if (!sorted && host.Source.Rows.OrdersOnAsking(ordered, StopsEarly(_query)))
        {
            pass = pass with { OrderPath = ordered.Path, Descending = descending };
        }
        else if (descending)
        {
            pass = pass with { Backward = true };
        }

        // The streaming component is sorted, which its part of a composite key reads as runs; a key
        // its zones prove final is not, and is grouped as any other.
        KeyFacts facts = await AggregationEngine.FactsAsync(host.Source, plan.Keys, _cancellationToken).ConfigureAwait(false);
        bool runs = _zones is null && plan.Keys.Length == 1;
        if (_zones is null)
        {
            facts.Sorted[streaming] = true;
        }

        bool backward = pass.Backward;
        _newTable = () => new AggregationPartition(
            plan, new AggregateSlot?[plan.Aggregates.Length], columns, inputs, sorted: runs, streaming, host.Source, facts, work: work)
        {
            Backward = backward,
        };
        _table = _newTable();

        // The blocks the zone maps settle are folded in the order of the rows, which the groups
        // close in: forward only, as the ranges grouped side by side are, and on a sorted key.
        ZoneSettling? settling = descending || _zones is not null
            ? null
            : await ZoneSettling.PlanAsync(host.Source, pass, plan, host.Counters, _cancellationToken).ConfigureAwait(false);
        if (settling is not null)
        {
            pass = settling.Pass(pass);
        }

        int degree = host.Source.Session.DegreeOf(pass.Options.DegreeOfParallelism);
        RowRange[]? ranges = descending ? null : AggregationEngine.StreamingRanges(host.Source, pass, degree);

        // On the one lane a memory may have room for, the rows stream through one table, which lets each group
        // go as it closes, where a range holds every group of its rows until it goes out.
        int lanes = ranges is null ? 1 : work.Lanes(degree, AggregationEngine.LanePages);
        pass = AggregationEngine.Batched(pass, work, lanes);
        if (ranges is null || lanes == 1)
        {
            if (settling is not null)
            {
                _table.Settle(settling, pass.Rows ?? new RowRange(0, long.MaxValue));
            }

            _pass = pass;
            _inner = host.Source.Rows.BatchesAsync(pass, host.Counters).GetAsyncEnumerator(_cancellationToken);
            return;
        }

        // On several lanes, each range of rows is grouped on its own, and the ranges follow one
        // another here in the order of the rows: the structures are read once for all of them.
        if (settling is null && pass.Filter is { } filter && pass.Options.UseStatistics && host.Source is FileScanSource file)
        {
            BlockMask? live = await ZonePruningPlan
                .RefineAsync(file.File, file.File.LayoutTree, FunctionFieldExpr.Ranges(filter), _cancellationToken, steps: null, host.Counters, pass.Options.UseIndexes)
                .ConfigureAwait(false);
            pass = pass with { Analysis = new ScanAnalysis(live) };
        }

        _pass = pass;
        _absorbs = _zones is null && plan.Keys.Length == 1 && !Array.Exists(
            plan.Aggregates, static aggregate => aggregate.Kind is AggregateKind.Custom or AggregateKind.Quantile or AggregateKind.Distribution);
        _rangeRows = ranges;
        _settling = settling;
        ScanSpec lane = pass with { Options = pass.Options with { DegreeOfParallelism = 1, Prefetch = 0 } };

        // The ranges' segments, read ahead for all their lanes together over a store whose read is a round trip; not for a
        // stream that may end at its first groups.
        PassReads? reads = StopsEarly(_query) ? null : PassReads.Begin(host.Source, pass, ranges, lanes, work, _cancellationToken);
        if (reads is not null)
        {
            lane = lane with { ReadAhead = reads.Splits };
        }

        _ranges = new StreamingRanges<AggregationPartition>(
            ranges,
            lanes,
            host.Source.Session.Lanes,
            async (rows, token) =>
            {
                AggregationPartition range = _newTable();
                if (settling is not null)
                {
                    range.Settle(settling, rows);
                }

                try
                {
                    await AggregationEngine.RunPartitionAsync(host.Source, lane with { Rows = rows }, host.Counters, range, token).ConfigureAwait(false);
                }
                catch
                {
                    // A range that fails gives back what it held: the stream may go on without it.
                    range.Dispose();
                    throw;
                }

                return range;
            },
            static range => range.Dispose(),
            reads,
            _cancellationToken);
    }
}

/// <summary>
/// Where the groups a stream has delivered end: the least value its open groups hold of the component it streams on, every
/// value before it delivered, and what the windows had left to pass over and to take. The rest of the result is the query's
/// over the rows from that value on, the null ones with them.
/// </summary>
internal sealed class StreamMark
{
    private readonly ColumnShape _key;
    private readonly VortexExtensionRegistry _extensions;
    private readonly WindowsLeft _windows;

    // The least value left at the mark, and the one after the groups closed since, until they are chosen among: each a column
    // of one value, where every type of key is written alike; or a floor, on a key its zones prove final.
    private StructStore? _least;
    private StructStore? _coming;
    private long _floor;
    private long _comingFloor;
    private bool _isFloor;

    internal StreamMark(AggregationQuery query, int component)
    {
        Component = component;
        _key = query.Plan.Keys[component];
        _extensions = query.Session.Options.Extensions;
        _windows = new WindowsLeft(query);
    }

    /// <summary>The component of the key the groups stream on.</summary>
    internal int Component { get; }

    /// <summary>The groups that closed before the mark.</summary>
    internal long Groups { get; private set; }

    /// <summary>
    /// Reads the least value of the component a group left can hold, once those closed in <paramref name="table"/> are
    /// delivered (<see cref="Set"/>): the one its open groups have, or <paramref name="floor"/> on a key its zones prove final.
    /// </summary>
    internal void Read(AggregationPartition table, long? floor)
    {
        if (floor is { } known)
        {
            (_comingFloor, _isFloor) = (known, true);
            return;
        }

        _coming ??= (StructStore)ColumnStores.Create(
            VortexTypes.ToDType(VortexSchema.Create([new VortexField("value", _key.Type)]), new DTypeArena()), MemoryAccount.Kept, _extensions);
        _coming.Truncate(0);
        table.AppendOpen(_coming.Children[0]);
    }

    /// <summary>
    /// Every group closed is as good as delivered, <paramref name="groups"/> of them: those left hold the value last read
    /// (<see cref="Read"/>) or one after it, and count in <paramref name="windows"/> as they stand.
    /// </summary>
    internal void Set(long groups, WindowsLeft windows)
    {
        (_least, _coming) = (_coming, _least);
        _floor = _comingFloor;
        Groups = groups;
        _windows.Set(windows);
    }

    /// <summary>Lets go of the values it holds: no rest is asked for any more.</summary>
    internal void Release()
    {
        _least?.Release();
        _coming?.Release();
        (_least, _coming) = (null, null);
    }

    /// <summary>The least value a group left can hold, as a filter compares it.</summary>
    private FilterLiteral Least()
    {
        if (_isFloor)
        {
            return FilterLiteral.From(_floor);
        }

        CanonicalArena arena = new CanonicalArena(4, MemoryAccount.Kept);
        try
        {
            int column = arena.GetNode(_least!.Build(arena, 1)).GetFieldIndex(0);
            if (_key.Kind == StorageKind.Uuid)
            {
                int list = EncodedForms.Canonical(arena, ComparisonKernels.Unwrap(arena, column));
                return FilterLiteral.From(ColumnData.Values(arena, arena.GetNode(list).ElementsIndex)[..16]);
            }

            return LiteralReader.TryRead(arena, column, 0, out FilterLiteral value) || LiteralReader.TryReadDecimal(arena, column, 0, out value)
                ? value
                : throw new InvalidOperationException($"No filter compares a value of '{_key.Path}', which is {_key.Type}.");
        }
        finally
        {
            arena.Reset();
        }
    }

    /// <summary>
    /// The rest of <paramref name="query"/>'s result over the rows <paramref name="spec"/> reads: those of the groups left, in
    /// the stream's order, each window taking up its count where the mark has it.
    /// </summary>
    internal AggregationQuery Rest(AggregationQuery query, ScanSpec spec, bool descending)
    {
        List<GroupOperator> operators = [];
        bool ordered = query.Exports;
        for (int o = 0; o < query.Operators.Length; o++)
        {
            GroupOperator op = query.Operators[o];
            ordered |= op is GroupOrder;
            if (op is GroupWindow)
            {
                Order(before: operators.Count);
                op = new GroupWindow(_windows.SkipAt(o), _windows.TakeAt(o));
            }

            operators.Add(op);
        }

        Order(before: operators.Count);
        if (Groups > 0)
        {
            // A row belongs to a group left when its value lies at the open ones' or past it, or is null.
            LiteralExpr bound = Expr.Literal(Least());
            VortexExpr left = descending ? Expr.Le(_key.Field, bound) : Expr.Ge(_key.Field, bound);
            left = _key.Type.IsNullable ? Expr.Or(left, Expr.IsNull(_key.Field)) : left;
            spec = spec with { Filter = spec.Filter is { } filter ? Expr.Logical(true, filter, left) : left };
        }

        // Its filter is the one the source applies already, and the question it answers no one else's.
        spec = spec with { Query = null, Options = spec.Options with { AlignWindow = false } };
        return query.Rest(new RestHost(query.Host, spec), [.. operators], _windows.SkipAt(query.Operators.Length), _windows.TakeAt(query.Operators.Length));

        // The order the groups stream in, put before the first window that counts on it, or after every operator.
        void Order(int before)
        {
            if (!ordered)
            {
                ordered = true;
                operators.Insert(before, new GroupOrder([new OrderKey(ResultFieldExpr.OfKey(Component), descending)]));
            }
        }
    }

    /// <summary>The query's scan over the rows of the groups left, which the stream claimed.</summary>
    private sealed class RestHost(AggregationHost question, ScanSpec spec) : AggregationHost
    {
        internal override ScanSource Source => question.Source;

        internal override ScanCounters Counters => question.Counters;

        internal override ScanSpec Spec() => spec;

        internal override void Begin()
        {
        }

        internal override void End()
        {
        }
    }
}

/// <summary>
/// The ranges of a streaming group by's rows, or of a <c>Distinct</c>'s, each worked on a lane of its own and handed back
/// whole, as what the work made of it, in the order of the rows: as many ranges in flight as the degree, so that the memory
/// is theirs and a range's groups go out once it and those before it are done. Every range started is a task
/// awaited, here or when the stream is disposed, and cancelled when what is left is not wanted.
/// </summary>
/// <remarks>
/// A range done waits for its turn with its table at rest, which the memory may let go of meanwhile: it holds up nobody.
/// </remarks>
internal sealed class StreamingRanges<T> : IAsyncDisposable
    where T : class
{
    private readonly RowRange[] _ranges;

    // What the ranges read, read ahead of them; ends with them.
    private readonly IAsyncDisposable? _reads;
    private readonly Func<RowRange, CancellationToken, Task<T>> _group;

    // Each range's work, once it has its lane.
    private readonly Task<Task<T>>?[] _flight;
    private readonly Action<T> _letGo;
    private readonly CancellationTokenSource _stop;
    private readonly LaneBudget _lanes;
    private int _next;
    private int _started;

    internal StreamingRanges(
        RowRange[] ranges, int degree, LaneBudget lanes, Func<RowRange, CancellationToken, Task<T>> group,
        Action<T> letGo, IAsyncDisposable? reads, CancellationToken cancellationToken)
    {
        _reads = reads;
        _ranges = ranges;
        _lanes = lanes;
        _group = group;
        _letGo = letGo;
        _flight = new Task<Task<T>>?[Math.Max(1, Math.Min(degree, ranges.Length))];
        _stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    }

    /// <summary>What the next range gave once it is worked, or null after the last.</summary>
    internal async ValueTask<T?> NextAsync()
    {
        Start();
        if (_next == _ranges.Length)
        {
            return null;
        }

        int at = _next % _flight.Length;
        Task<T> working;
        T worked;
        using (HeldLane.While(_flight[at]!))
        {
            // Its lane may be the one the reader's flow gave back.
            working = await _flight[at]!.ConfigureAwait(false);
        }

        using (HeldLane.While(working))
        {
            worked = await working.ConfigureAwait(false);
        }

        _flight[at] = null;
        _next++;
        Start();
        return worked;
    }

    /// <summary>Stops the ranges in flight: what is left of the rows is not wanted.</summary>
    internal void Stop() => _stop.Cancel();

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);

        // Their outcome is no one's now, a failure included: awaited, so that nothing is left running.
        List<Task> running = [];
        foreach (Task<Task<T>>? grouping in _flight)
        {
            if (grouping is not null)
            {
                running.Add(grouping.Unwrap());
            }
        }

        Task left = Task.WhenAll(running);
        using (HeldLane.While(left))
        {
            await left.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        // A range done and never gone out gives back what it held, the stream going on without it or
        // ending; one that failed gave it back as it failed.
        foreach (Task<T> grouping in running)
        {
            if (grouping.IsCompletedSuccessfully)
            {
                _letGo(await grouping.ConfigureAwait(false));
            }
        }

        _stop.Dispose();
        if (_reads is not null)
        {
            await _reads.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Range <paramref name="rows"/> grouped on a lane of the session's, asked for at once: its work, given once it has the lane.</summary>
    private async Task<Task<T>> GroupedAsync(RowRange rows, CancellationToken token)
    {
        long entered = await _lanes.EnterAsync(token).ConfigureAwait(false);
        return Lanes.RunOnAsync(_lanes, entered, () => new ValueTask<T>(_group(rows, token)));
    }

    /// <summary>
    /// Starts the ranges the window has room for, on the pool, in the order of the rows: each asks for its lane here, in
    /// that order, so the range waited for is never behind the others. The first is a block, which answers as the first
    /// batch of one stream would.
    /// </summary>
    private void Start()
    {
        while (_started < _ranges.Length && _started - _next < _flight.Length)
        {
            RowRange rows = _ranges[_started];
            CancellationToken token = _stop.Token;

            // Grouped on a lane of the session's it holds, waited for holding none: the reader awaits it in order.
            _flight[_started % _flight.Length] = GroupedAsync(rows, token);
            _started++;
        }
    }
}
