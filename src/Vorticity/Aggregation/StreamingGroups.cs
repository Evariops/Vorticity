using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Compute;
using Vorticity.Expressions;
using Vorticity.Scanning;
using Vorticity.Types;
using Vorticity.Writing;

namespace Vorticity.Aggregating;

/// <summary>
/// The batches of a group by whose key the statistics say is sorted: a group is final as soon as a
/// row of a greater key is read, so after each batch every group but the last one met, and the
/// null group, goes out, in key order, and the partition keeps the open ones alone. The first
/// batch waits for the first group closed, not for the file; the memory is the groups still open.
/// </summary>
/// <remarks>
/// The operators on groups run on each closed batch of groups in the order written: a filter on
/// its results, a window by counting, and an order on the key ascending, which the stream already
/// is. Once a window has delivered its last group the scan is asked for nothing more.
/// <para>
/// Open groups the budget does not hold, those of a component's one value past it, go to the pass that writes its groups
/// to the scratch: the stream lets go of everything, and the rest of the result is that pass's, over the rows of the
/// groups not delivered (<see cref="GiveOverAsync"/>).
/// </para>
/// </remarks>
internal sealed class StreamingGroupBatches : ResultBatches
{
    private readonly AggregationQuery _query;
    private readonly CancellationToken _cancellationToken;
    private int _batchRows;

    // The groups whose chosen rows were read for the batch to come (ReadGivenAsync); 0 when none are read a batch at a time.
    private int _givenAtOnce;
    private readonly long[] _skips;
    private readonly long[] _takes;
    private long _resultSkip;
    private long _resultTake;
    private IAsyncEnumerator<RecordBatch>? _inner;
    private ScanSpec? _pass;
    private AggregationPartition? _partition;
    private AggregationOutcome? _outcome;
    private ScratchBlock<int> _closed;
    private int _closedCount;
    private int _closedNext;
    private ScratchBlock<int> _open;
    private int _openCount;
    private bool _keepPending;
    private bool _drained;
    private bool _done;
    private bool _begun;
    private bool _ended;
    private StructStore? _store;
    private CanonicalArena? _arena;
    private RecordBatch? _current;
    private long _position;

    // When the pass began, for the plan's last run.
    private long _started;

    // Each filter on groups and what it reads their results into, by the operator's place.
    private GroupSelection.GroupFilterRun?[]? _filters;

    // On several lanes: the ranges grouped side by side, what each did, the time spent following
    // them, and the numbers of a range's groups past those every thread shares.
    private StreamingRanges<AggregationPartition>? _ranges;
    private List<AggregationRun.Lane>? _lanes;
    private long _mergeTicks;
    private int[]? _numbers;

    // Whether a range takes in the groups open before it, rather than they its own: a sorted key of one column, and states
    // that merge alike whichever comes first.
    private bool _absorbs;

    // The lanes the budget admitted for the ranges, and the blocks the zone maps settle: what the rest of
    // the rows need once a range refused its memory streams them on one lane (NarrowAsync).
    private int _admitted;
    private ZoneSettling? _settling;

    // On a key its zones prove final as the read goes: the floors, the first row not read yet, and
    // the ranges' rows when they go side by side.
    private readonly ZoneFinality? _zones;
    private long _nextRow;
    private RowRange[] _rangeRows = [];
    private int _followed;

    // What the stream's tables hold, reserved in its session's budget as they grow, its lanes' working
    // memory admitted first; given back when the stream ends.
    private QueryMemory? _memory;

    // The scan as the stream reads it, and where the groups delivered end: the least key a group left can hold, and what each
    // window had left of its count then. And the rest of the result, once the stream gave it over.
    private ScanSpec? _spec;
    private readonly StreamMark _mark;
    private GroupBatches? _rest;
    private VortexExpr? _window;
    private long _peakGroups;
    private long _peakBytes;

    internal StreamingGroupBatches(AggregationQuery query, CancellationToken cancellationToken, ZoneFinality? zones = null)
    {
        _query = query;
        _cancellationToken = cancellationToken;
        _zones = zones;
        int asked = query.Host.Spec().Options.BatchRows;
        _batchRows = asked > 0 ? asked : GroupBatches.Rows;
        (_skips, _takes) = StreamMark.Counts(query);
        _resultSkip = query.Skip;
        _resultTake = query.Take;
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

    private protected override QueryMemory? Memory => _rest is { } rest ? rest.Holder : _done ? null : _memory;

    internal override RecordBatch Built => _rest?.Built ?? _current!;

    internal override VortexSession Session => _query.Session;

    internal override VortexSchema Schema => _query.Schema;

    internal override int BatchRows => _batchRows;

    internal override CancellationToken CancellationToken => _cancellationToken;

    internal override IDisposable? Leave()
    {
        if (_rest is { } rest)
        {
            return rest.Leave();
        }

        LeftBatch left = new LeftBatch(_current, _store, _arena);
        _current = null;
        _store = null;
        _arena = null;
        return left;
    }

    [AsyncMethodBuilder(typeof(Vorticity.Execution.KeptAsyncMethodBuilder<>))]
    internal override async ValueTask<bool> BuildAsync()
    {
        if (_rest is not null)
        {
            return await RestAsync().ConfigureAwait(false);
        }

        if (_closedNext == _closedCount)
        {
            try
            {
                if (!await AdvanceAsync().ConfigureAwait(false))
                {
                    Release();
                    return false;
                }

                await ReadGivenAsync().ConfigureAwait(false);
            }
            catch (VortexMemoryException) when (_spec is not null && _mark.Resumes)
            {
                await GiveOverAsync().ConfigureAwait(false);
                return await RestAsync().ConfigureAwait(false);
            }
        }
        else
        {
            await ReadGivenAsync().ConfigureAwait(false);
        }

        Emit();
        if (_closedNext >= _closedCount || _query.ChosenReader == _query.Operators.Length)
        {
            _outcome!.LetBuiltChosen();
        }

        return true;
    }

    /// <summary>Reads until groups close that the operators deliver; false at the end of the result.</summary>
    [AsyncMethodBuilder(typeof(Vorticity.Execution.KeptAsyncMethodBuilder<>))]
    private async ValueTask<bool> AdvanceAsync()
    {
        if (_partition is null)
        {
            await StartAsync().ConfigureAwait(false);
        }

        using QueryMemory.Doing running = _memory!.Runs();
        while (true)
        {
            if (_closedNext < _closedCount)
            {
                return true;
            }

            if (_keepPending)
            {
                // Every group before the open ones is delivered: a refusal from here on goes back to them.
                _mark.Set(_partition!, _zones?.Floor(_nextRow), _query.Plan.LastGroups, _memory, (_skips, _takes), _resultSkip, _resultTake);

                // Every closed group is out: the partition keeps the open ones, numbered again.
                _partition!.Carry(_open.AsSpan(0, _openCount));
                _keepPending = false;
            }

            if (_done || _drained || Served())
            {
                return false;
            }

            _cancellationToken.ThrowIfCancellationRequested();
            if (_ranges is not null)
            {
                // A range grouped on its lane follows the rows before it, as its batches would have.
                AggregationPartition? range;
                try
                {
                    range = await _ranges.NextAsync().ConfigureAwait(false);
                }
                catch (VortexMemoryException)
                {
                    await NarrowAsync().ConfigureAwait(false);
                    continue;
                }

                if (range is null)
                {
                    await DrainAsync().ConfigureAwait(false);
                    continue;
                }

                // A group open across two ranges merges their states, which may grow while the ranges in
                // flight hold the rest of the budget. With no room for what they grow by at most, the range goes
                // with them, and its rows stream on one lane with the rest. Taken past the budget instead, the
                // values of one group brought a stream of four lanes to one and a half times its budget.
                bool absorbs = (_zones is not null || _absorbs) && _partition!.Keys!.Count < range.Keys!.Count;
                long most = absorbs ? range.GrowthFor(_partition!, _partition!.Keys!.Count) : _partition!.GrowthFor(range, range.Keys!.Count);
                if (!_memory.TrySeePastLine(most))
                {
                    range.LetGo();
                    await NarrowAsync().ConfigureAwait(false);
                    continue;
                }

                long merging = Stopwatch.GetTimestamp();
                bool overdrawn;
                try
                {
                    if (absorbs)
                    {
                        // On a key its zones prove final, most of a range's groups are closed by the floor its own
                        // rows raise: the few groups left open go into the range, which becomes the partition,
                        // rather than every group of the range into them. On 4M rows of a key late by 2 500 at
                        // fourteen lanes, following put 31 ranges of 33 000 groups each into the open ones, in
                        // series: 6.3 ms of 15.7. On a sorted key, every group of a range is closed but its last,
                        // and one value is open before it.
                        AggregationPartition open = _partition;
                        overdrawn = _zones is not null ? range.AbsorbPast(open, ref _numbers) : range.AbsorbOpen(open, ref _numbers);
                        _partition = range;
                        _outcome?.LetChosen();
                        _outcome = new AggregationOutcome(_query.Plan, range.Slots, range.Keys, default) { Memory = _memory };
                        open.LetGo();
                    }
                    else
                    {
                        overdrawn = _partition!.FollowPast(range, ref _numbers);

                        // The range's groups live in the partition now: its tables go, and what it held.
                        range.LetGo();
                    }
                }
                finally
                {
                    _memory.Unsee(most);
                }

                _mergeTicks += Stopwatch.GetTimestamp() - merging;
                _partition.Recount();
                _nextRow = _rangeRows[_followed++].End;
                (long arrays, long bytes, long copied) = range.Growth;
                (_lanes ??= []).Add(new AggregationRun.Lane(range.ActiveTicks, range.Ranges, range.GroupsAtEnd, range.RowsFolded, arrays, bytes, copied));
                _query.PeakGroups = Math.Max(_query.PeakGroups, _partition.Keys!.Count);
                if (overdrawn && _followed < _rangeRows.Length)
                {
                    await NarrowAsync().ConfigureAwait(false);
                }

                await CloseAsync(all: false).ConfigureAwait(false);
                continue;
            }

            if (!await _inner!.MoveNextAsync().ConfigureAwait(false))
            {
                // The blocks the zone maps settled after the last batch are folded before the end.
                _partition!.Finish();
                await DrainAsync().ConfigureAwait(false);
                continue;
            }

            RecordBatch batch = _inner.Current;
            _partition!.Process(batch);
            _nextRow = Math.Max(_nextRow, batch.StartRow + batch.RowCount);
            _query.PeakGroups = Math.Max(_query.PeakGroups, _partition.Keys!.Count);
            await CloseAsync(all: false).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The ranges let go once one is refused its memory, or the stream's partition took past the budget
    /// to follow one, each in flight with what it held, and the rows from the next range's first on
    /// streamed through the partition on one lane, which lets each group go as it closes where a range
    /// holds every group of its rows: under 16 to 192 MiB, fourteen lanes of the distinct users of each
    /// day failed where one stream fit. A stream refused too gives the rest over (<see cref="GiveOverAsync"/>).
    /// </summary>
    private async ValueTask NarrowAsync()
    {
        StreamingRanges<AggregationPartition> ranges = _ranges!;
        _ranges = null;
        await ranges.DisposeAsync().ConfigureAwait(false);
        ScanSpec pass = _pass!;
        AggregationEngine.Dismiss(_memory!, _admitted - 1, pass.Options.BatchRows);
        RowRange rest = new RowRange(_rangeRows[_followed].Start, _rangeRows[^1].End);
        if (_settling is not null)
        {
            _partition!.Settle(_settling, rest);
        }

        _inner = _query.Host.Source.Rows.BatchesAsync(pass with { Rows = rest }, _query.Host.Counters).GetAsyncEnumerator(_cancellationToken);
    }

    /// <summary>
    /// Gives the rest of the result over to the pass that writes its groups to the scratch: everything the stream holds goes
    /// back, and the pass takes the rows of the groups not delivered, whose windows count on from where they stood. It puts
    /// them in the stream's order when the query asks for none.
    /// </summary>
    private async ValueTask GiveOverAsync()
    {
        _peakGroups = _query.PeakGroups;
        _peakBytes = _memory?.Peak ?? 0;
        _window = _query.Host.Counters.Window;
        AggregationQuery rest = _mark.Rest(_query, _spec!, Descends(_query));
        LetTables();
        await StopAsync().ConfigureAwait(false);
        _rest = new GroupBatches(rest, _cancellationToken, _position);
    }

    /// <summary>The next batch of the rest given over; what the stream did before counted in the plan's metrics at its end.</summary>
    private async ValueTask<bool> RestAsync()
    {
        AggregationPlan plan = _query.Plan;
        bool any = await _rest!.BuildAsync().ConfigureAwait(false);
        _query.Host.Counters.Window = _window;
        if (!any && !_ended)
        {
            plan.LastGroups += _mark.Groups;
            plan.PeakGroups = Math.Max(plan.PeakGroups, _peakGroups);
            plan.LastPeakBytes = Math.Max(plan.LastPeakBytes, _peakBytes);
            End();
        }

        return any;
    }

    /// <summary>The end of the rows: every group closes, the null group last, and the plan keeps what the run did.</summary>
    private async ValueTask DrainAsync()
    {
        _drained = true;
        (long arrays, long bytes, long copied) = _partition!.Growth;
        _query.Plan.LastRun = _lanes is null
            ? new AggregationRun([new AggregationRun.Lane(Stopwatch.GetTimestamp() - _started, 1, _partition.Keys!.Count, _partition.RowsFolded, arrays, bytes, copied)], 0, 0, _partition.Footprint)
            : new AggregationRun([.. _lanes], _mergeTicks, _lanes.Count, _partition.Footprint);
        _query.Plan.LastKeyBlocks = _partition.Keys!.Blocks;
        _query.Plan.LastPeakBytes = _memory?.Peak ?? 0;
        await CloseAsync(all: true).ConfigureAwait(false);
    }

    private protected override async ValueTask LetGoAsync()
    {
        if (_rest is not null)
        {
            await _rest.DisposeAsync().ConfigureAwait(false);
        }

        Release();
        await StopAsync().ConfigureAwait(false);
    }

    /// <summary>The reads stopped and awaited, then the query's memory given back: nothing reserves any more.</summary>
    private async ValueTask StopAsync()
    {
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

        _memory?.Dispose();
    }

    private async ValueTask StartAsync()
    {
        AggregationHost host = _query.Host;
        host.Begin();
        _begun = true;
        _memory = QueryMemory.Start(host.Source.Session);
        _started = Stopwatch.GetTimestamp();
        _query.PeakGroups = 0;
        _query.Plan.LastGroups = 0;
        AggregationPlan plan = _query.Plan;
        (ColumnShape[] columns, int[] inputs) = AggregationEngine.Columns(plan, new AggregateSlot?[plan.Aggregates.Length]);
        ScanSpec spec = await host.AlignedSpecAsync(plan, _query.RowFilter, _cancellationToken, _query.Operators).ConfigureAwait(false);
        _spec = spec;
        if (plan.Chosen.Length > 0)
        {
            _batchRows = ChosenFetch.Batched(spec, _memory, _batchRows);
        }

        // A batch's groups stay in the partition while their reader has them in hand: a sixteenth of the budget's at most.
        ScanSpec pass = AggregationEngine.Batched(AggregationEngine.PassSpec(spec, columns, plan, host.Source.Schema), _memory, 1, AggregationEngine.LaneRowBytes);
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

        _partition = new AggregationPartition(
            plan, new AggregateSlot?[plan.Aggregates.Length], columns, inputs, sorted: runs, streaming, host.Source, facts, memory: _memory)
        {
            Backward = pass.Backward,
        };

        // The blocks the zone maps settle are folded in the order of the rows, which the groups
        // close in: forward only, as the ranges grouped side by side are, and on a sorted key.
        ZoneSettling? settling = descending || _zones is not null
            ? null
            : await ZoneSettling.PlanAsync(host.Source, pass, plan, host.Counters, _cancellationToken).ConfigureAwait(false);
        if (settling is not null)
        {
            pass = settling.Pass(pass);
        }

        _outcome = new AggregationOutcome(plan, _partition.Slots, _partition.Keys, default) { Memory = _memory };
        int degree = host.Source.Session.DegreeOf(pass.Options.DegreeOfParallelism);
        RowRange[]? ranges = descending ? null : AggregationEngine.StreamingRanges(host.Source, pass, degree);

        // On the one lane a budget may admit, the rows stream through one partition, which lets each group
        // go as it closes, where a range holds every group of its rows until it goes out: under twice what
        // one lane holds, the ranges of a distinct count by day, one after another, failed where one stream fit.
        int lanes = await AggregationEngine.AdmitAsync(_memory, ranges is null ? 1 : degree, pass.Options.BatchRows, _cancellationToken).ConfigureAwait(false);
        if (ranges is null || lanes == 1)
        {
            if (settling is not null)
            {
                _partition.Settle(settling, pass.Rows ?? new RowRange(0, long.MaxValue));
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
        _admitted = lanes;
        _settling = settling;
        ScanSpec lane = pass with { Options = pass.Options with { DegreeOfParallelism = 1, Prefetch = 0 } };
        QueryMemory memory = _memory;

        // The ranges' segments, read ahead for all their lanes together over a store whose read is a round trip; not for a
        // stream that may end at its first groups.
        PassReads? reads = StopsEarly(_query) ? null : PassReads.Begin(host.Source, pass, ranges, lanes, memory, _cancellationToken);
        if (reads is not null)
        {
            lane = lane with { ReadAhead = reads.Splits };
        }

        _ranges = new StreamingRanges<AggregationPartition>(
            ranges,
            lanes,
            host.Source.Session.Lanes,
            memory,
            async (rows, token) =>
            {
                AggregationPartition range = new AggregationPartition(
                    plan, new AggregateSlot?[plan.Aggregates.Length], columns, inputs, sorted: runs, streaming, host.Source, facts, memory: memory);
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
                    range.LetGo();
                    throw;
                }

                return range;
            },
            static range => range.LetGo(),
            reads,
            _cancellationToken);
    }

    /// <summary>
    /// The groups now final, in key order, through the operators: every group but the open ones,
    /// the group of the last key met and the null group, or every group at the end.
    /// </summary>
    private void Close(bool all)
    {
        AggregationPartition partition = _partition!;
        GroupKeys keys = partition.Keys!;
        int count = keys.Count;
        int nullComponent = partition.ComponentNull;
        int last = all ? -1 : partition.LastValueGroup;

        // On a key its zones prove final: the groups below the smallest key a row to come can hold.
        long floor = all ? long.MaxValue : _zones?.Floor(_nextRow) ?? long.MinValue;
        Scratch.Grow(ref _closed, count);
        Scratch.Grow(ref _open, count);
        _closedCount = 0;
        _openCount = 0;
        for (int g = 0; g < count; g++)
        {
            int component = partition.ComponentOf(g);
            if (_zones is null ? component == nullComponent || component == last : !keys.Below(g, floor))
            {
                // Open, and at the end the groups of the null component, which go out last.
                _open[_openCount++] = g;
                continue;
            }

            _closed[_closedCount++] = g;
        }

        if (partition.Front is >= 0 and int front && _closed.AsSpan(0, _closedCount).IndexOf(front) is > 0 and int place)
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

        _closedNext = 0;

        // The groups closed leave the partition, whether the operators deliver them or not.
        _keepPending = !all && _closedCount > 0;
    }

    /// <summary>
    /// Closes the groups now final and passes them through the operators, reading the chosen rows of the groups left before
    /// the first operator that reads one, or else those of each batch as it is given (<see cref="ReadGivenAsync"/>).
    /// </summary>
    private async ValueTask CloseAsync(bool all)
    {
        Close(all);
        _query.Plan.LastGroups += _closedCount;
        if (_closedCount == 0)
        {
            return;
        }

        int operators = _query.Operators.Length;
        int reader = _query.Plan.Chosen.Length > 0 ? _query.ChosenReader : operators;
        int count = Through(0, reader, _closedCount);
        if (reader < operators && count > 0)
        {
            await ReadChosenAsync(new BlockSlice<int>(_closed, 0, count)).ConfigureAwait(false);
        }

        _closedCount = reader < operators ? Through(reader, operators, count) : count;
    }

    /// <summary>
    /// The chosen rows of the next groups given, which no operator reads: read for every group closed at once, those of a
    /// range on four lanes took a quarter of the budget to be read by, before the first was given.
    /// </summary>
    private ValueTask ReadGivenAsync() => _query.Plan.Chosen.Length > 0 && _query.ChosenReader == _query.Operators.Length
        ? ReadChosenAsync(new BlockSlice<int>(_closed, _closedNext, _givenAtOnce = ChosenFetch.AtOnce(_memory, Math.Min(_batchRows, _closedCount - _closedNext))))
        : default;

    private async ValueTask ReadChosenAsync(BlockSlice<int> groups)
    {
        using QueryMemory.Doing running = _memory!.Runs();
        await ChosenFetch.FetchAsync(_outcome!, _query.Host.Source, _pass!, _query.Host.Counters, groups, _cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The first <paramref name="count"/> closed groups through operators <paramref name="start"/> to
    /// <paramref name="end"/>, in the order written, and the result's own window after the last; how
    /// many are left.
    /// </summary>
    private int Through(int start, int end, int count)
    {
        GroupOperator[] operators = _query.Operators;
        for (int o = start; o < end && count > 0; o++)
        {
            switch (operators[o])
            {
                case GroupFilter filter:
                {
                    // The filter's columns, store and evaluator, kept from one closed batch to the next.
                    _filters ??= new GroupSelection.GroupFilterRun?[operators.Length];
                    GroupSelection.GroupFilterRun run = _filters[o] ??= new GroupSelection.GroupFilterRun(_query, filter, _memory);
                    count = run.Keep(_outcome!, _closed, count, _cancellationToken);
                    break;
                }

                case GroupWindow:
                    count = Window(ref _skips[o], ref _takes[o], count);
                    break;
                case GroupOrder order when _query.Plan.Keys.Length > 1 || order.Keys.Length > 1 || order.Keys[0].Descending:
                {
                    // An order that starts with the streaming component: the groups closed together
                    // hold every group of their values of it, so sorting them is sorting the result.
                    // Descending, the batches come greatest first, and the groups of one ascend.
                    (Block<int> sorted, int sortedCount) = GroupSelection.Order(_query, _outcome!, order, _closed, count, long.MaxValue, _cancellationToken);
                    sorted.AsSpan(0, sortedCount).CopyTo(_closed);
                    GroupSelection.LetGo(_memory, sorted, sortedCount);
                    count = sortedCount;
                    break;
                }

                default:
                    // An order on the one key, ascending: the stream is in it already.
                    break;
            }
        }

        return end == operators.Length ? Window(ref _resultSkip, ref _resultTake, count) : count;
    }

    /// <summary>Passes over the groups a window skips and keeps those it takes, its counters carried from one closed batch to the next.</summary>
    private int Window(ref long skip, ref long take, int count)
    {
        int skipped = (int)Math.Min(skip, count);
        skip -= skipped;
        int kept = (int)Math.Min(count - skipped, take);
        if (take != long.MaxValue)
        {
            take -= kept;
        }

        if (skipped > 0)
        {
            _closed.AsSpan(skipped, kept).CopyTo(_closed);
        }

        return kept;
    }

    /// <summary>Whether a window has delivered its last group, so that no other can go out and nothing more is read.</summary>
    private bool Served()
    {
        if (_resultTake == 0)
        {
            return true;
        }

        for (int o = 0; o < _takes.Length; o++)
        {
            if (_query.Operators[o] is GroupWindow && _takes[o] == 0)
            {
                return true;
            }
        }

        return false;
    }

    private void Emit()
    {
        if (_current is null)
        {
            _query.Plan.LastFirstBatchTicks = Stopwatch.GetTimestamp() - _started;
        }

        StructStore store = Store();
        store.Truncate(0);
        ReadOnlySpan<int> groups = _closed.AsSpan(_closedNext, Math.Min(_givenAtOnce > 0 ? _givenAtOnce : _batchRows, _closedCount - _closedNext));
        int count = ResultColumn.AppendWithin(_query.Columns, _outcome!, store, groups, _memory?.BatchBytes ?? long.MaxValue);
        _current?.Dispose();
        CanonicalArena arena = _arena!;
        arena.ResetKeepingBlocks();
        int root = store.Build(arena, count);
        _current = RecordBatch.Over(arena, root, _position, _current);
        _position += count;
        _closedNext += count;
    }

    private StructStore Store()
    {
        if (_store is not null)
        {
            return _store;
        }

        VortexSessionOptions options = _query.Session.Options;
        MemoryAccount account = QueryMemory.AccountOf(_memory);
        _store = (StructStore)ColumnStores.Create(VortexTypes.ToDType(_query.Schema, new DTypeArena()), account, options.Extensions);
        _arena = new CanonicalArena(64, account);
        return _store;
    }

    private void Release()
    {
        LetTables();
        End();
    }

    /// <summary>The scan's claim given back, once.</summary>
    private void End()
    {
        if (_begun && !_ended)
        {
            _ended = true;
            _query.Host.End();
        }
    }

    /// <summary>Everything the stream holds given back; its memory once the ranges in flight are awaited.</summary>
    private void LetTables()
    {
        _done = true;
        _ranges?.Stop();
        _current?.Dispose();
        _store?.Release();
        _arena?.Reset();
        _outcome?.LetChosen();
        if (_filters is not null)
        {
            foreach (GroupSelection.GroupFilterRun? run in _filters)
            {
                run?.Dispose();
            }

            _filters = null;
        }

        Scratch.Return(ref _closed);
        Scratch.Return(ref _open);
        _closedCount = 0;
        _closedNext = 0;
        _openCount = 0;

        // The partition's tables back to the pool once nothing reads its keys, as a blocking group by's are: left to the
        // collector, the next query grew its own again. Its account forgets them, the query's memory going back whole.
        _partition?.Delivered();
        _partition = null;
        _mark.Release();

        // On one lane nothing runs beside the stream; ranges in flight are awaited when it is disposed.
        if (_ranges is null)
        {
            _memory?.Dispose();
        }
    }
}

/// <summary>
/// Where the groups a stream has delivered end: the value of the component it streams on that its open groups hold, every
/// value before it delivered, and what the windows had left to pass over and to take. The rest of the result is the query's
/// over the rows from that value on, the null ones with them.
/// </summary>
internal sealed class StreamMark
{
    private readonly ColumnShape _key;
    private readonly VortexExtensionRegistry _extensions;
    private readonly long[] _skips;
    private readonly long[] _takes;
    private long _resultSkip;
    private long _resultTake;

    // The least value of the component a group left can hold: the one the open groups have, or the floor its zones raised.
    private StructStore? _value;
    private long? _floor;

    internal StreamMark(AggregationQuery query, int component)
    {
        Component = component;
        _key = query.Plan.Keys[component];
        _extensions = query.Session.Options.Extensions;
        _resultSkip = query.Skip;
        _resultTake = query.Take;
        (_skips, _takes) = Counts(query);
    }

    /// <summary>What each window of <paramref name="query"/> has to pass over and to take, by the operator's place.</summary>
    internal static (long[] Skips, long[] Takes) Counts(AggregationQuery query)
    {
        long[] skips = new long[query.Operators.Length];
        long[] takes = new long[query.Operators.Length];
        for (int o = 0; o < query.Operators.Length; o++)
        {
            if (query.Operators[o] is GroupWindow window)
            {
                skips[o] = window.Skip;
                takes[o] = window.Take;
            }
        }

        return (skips, takes);
    }

    /// <summary>The component of the key the groups stream on.</summary>
    internal int Component { get; }

    /// <summary>The groups that closed before the mark.</summary>
    internal long Groups { get; private set; }

    /// <summary>Whether a filter tells the rows of the groups left: every row's, before any group is delivered.</summary>
    internal bool Resumes => Groups == 0 || _key.Kind is not (StorageKind.Uuid or StorageKind.Unsupported);

    /// <summary>
    /// Every group closed is delivered, <paramref name="groups"/> of them: those left are the open ones of
    /// <paramref name="partition"/> and those to come, at or past <paramref name="floor"/> on a key its zones prove final.
    /// </summary>
    internal void Set(AggregationPartition partition, long? floor, long groups, QueryMemory memory, (long[] Skips, long[] Takes) windows, long resultSkip, long resultTake)
    {
        Groups = groups;
        _floor = floor;
        windows.Skips.CopyTo(_skips, 0);
        windows.Takes.CopyTo(_takes, 0);
        _resultSkip = resultSkip;
        _resultTake = resultTake;
        if (floor is not null)
        {
            return;
        }

        // The one value of the open groups, copied: the partition forgets it as soon as the next closes.
        _value ??= (StructStore)ColumnStores.Create(
            VortexTypes.ToDType(VortexSchema.Create([new VortexField("value", _key.Type)]), new DTypeArena()), QueryMemory.AccountOf(memory), _extensions);
        _value.Truncate(0);
        partition.AppendOpen(_value.Children[0]);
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
                Order(before: 0);
                op = new GroupWindow(_skips[o], _takes[o]);
            }

            operators.Add(op);
        }

        Order(before: operators.Count);
        if (Groups > 0)
        {
            // A row belongs to a group left when its value lies at the open ones' or past it, or is null.
            LiteralExpr bound = Expr.Literal(_floor is { } floor ? FilterLiteral.From(floor) : Value());
            VortexExpr left = descending ? Expr.Le(_key.Field, bound) : Expr.Ge(_key.Field, bound);
            left = _key.Type.IsNullable ? Expr.Or(left, Expr.IsNull(_key.Field)) : left;
            spec = spec with { Filter = spec.Filter is { } filter ? Expr.Logical(true, filter, left) : left };
        }

        // Its filter is the one the source applies already, and the question it answers no one else's.
        spec = spec with { Query = null, Options = spec.Options with { AlignWindow = false } };
        return query.Rest(new RestHost(query.Host, spec), [.. operators], _resultSkip, _resultTake);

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

    internal void Release()
    {
        _value?.Release();
        _value = null;
    }

    private FilterLiteral Value()
    {
        CanonicalArena arena = new CanonicalArena(4, MemoryAccount.Caller);
        try
        {
            int column = arena.GetNode(_value!.Build(arena, 1)).GetFieldIndex(0);
            return LiteralReader.TryRead(arena, column, 0, out FilterLiteral value) || LiteralReader.TryReadDecimal(arena, column, 0, out value)
                ? value
                : throw new InvalidOperationException($"No filter compares a value of '{_key.Path}', which is {_key.Type}.");
        }
        finally
        {
            arena.Reset();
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
/// A range counts among the work that goes on (<see cref="QueryMemory.Runs"/>) once it has its lane, and the reader that
/// waits for it no sooner: the lanes may all be held by pieces of other questions that wait for memory, each told to wait on
/// while any work goes on. Four such questions at four lanes held one another up for good.
/// </remarks>
internal sealed class StreamingRanges<T> : IAsyncDisposable
    where T : class
{
    private readonly RowRange[] _ranges;

    // What the ranges read, read ahead of them; ends with them.
    private readonly IAsyncDisposable? _reads;
    private readonly QueryMemory _memory;
    private readonly Func<RowRange, CancellationToken, Task<T>> _group;

    // Each range's work, once it has its lane.
    private readonly Task<Task<T>>?[] _flight;
    private readonly Action<T> _letGo;
    private readonly CancellationTokenSource _stop;
    private readonly Execution.LaneBudget _lanes;
    private int _next;
    private int _started;

    internal StreamingRanges(
        RowRange[] ranges, int degree, Execution.LaneBudget lanes, QueryMemory memory, Func<RowRange, CancellationToken, Task<T>> group,
        Action<T> letGo, IAsyncDisposable? reads, CancellationToken cancellationToken)
    {
        _reads = reads;
        _ranges = ranges;
        _lanes = lanes;
        _memory = memory;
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
        using (_flight[at]!.IsCompleted ? default : _memory.Pauses())
        using (Execution.HeldLane.While(_flight[at]!))
        {
            // Its lane may be the one the reader's flow gave back.
            working = await _flight[at]!.ConfigureAwait(false);
        }

        using (Execution.HeldLane.While(working))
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
        using (Execution.HeldLane.While(left))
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
        return Execution.Lanes.RunOnAsync(
            _lanes,
            entered,
            async () =>
            {
                using QueryMemory.Doing running = _memory.Runs();
                return await _group(rows, token).ConfigureAwait(false);
            });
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
