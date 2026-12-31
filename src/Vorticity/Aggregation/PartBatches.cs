using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Paging;
using Vorticity.Scanning;
using Vorticity.Types;
using Vorticity.Writing;

namespace Vorticity.Aggregating;

/// <summary>
/// How the groups of a result become its batches: the operators that apply to one table alone, and the columns their groups
/// are written in. One for a query, whose lanes each build with one of their own (<see cref="PartLane"/>).
/// </summary>
internal sealed class PartBuilder
{
    private readonly AggregationQuery _query;
    private readonly Lock _gate = new Lock();
    private DType _dtype;
    private PartRows? _rows;
    private bool _formed;

    internal PartBuilder(AggregationQuery query, int batchRows)
    {
        _query = query;
        BatchRows = batchRows;
        Spec = query.Host.Spec(query.RowFilter);
    }

    internal AggregationQuery Query => _query;

    /// <summary>The scan of the query, its row filter with it.</summary>
    internal ScanSpec Spec { get; }

    /// <summary>The rows of a batch at most.</summary>
    internal int BatchRows { get; }

    /// <summary>
    /// The rows of the parts the operators past each part's own read, the columns they read with them; null when the parts
    /// are the result's as they come.
    /// </summary>
    internal PartRows? Rows()
    {
        lock (_gate)
        {
            if (!_formed)
            {
                _rows = _query.GathersParts ? new PartRows(_query, Spec, BatchRows) : null;
                _formed = true;
            }

            return _rows;
        }
    }

    /// <summary>The type of the batches: the result's; with <paramref name="rows"/>, theirs.</summary>
    internal DType TypeOf(PartRows? rows)
    {
        lock (_gate)
        {
            if (_dtype.IsDefault)
            {
                _dtype = VortexTypes.ToDType(rows?.PartSchema ?? _query.Schema, new DTypeArena());
            }

            return _dtype;
        }
    }
}

/// <summary>
/// One lane that turns tables into batches: its room, its columns, which keep what they read a batch with, and the stores its
/// batches lie in, which its reader gives back.
/// </summary>
/// <remarks>
/// A batch the room has no place for is undone, and built again once the lane has waited for it; of fewer rows when the
/// memory has no more to give.
/// </remarks>
internal sealed class PartLane : IDisposable
{
    private readonly PartBuilder _builder;
    private readonly PartRows? _rows;
    private readonly bool _whole;
    private readonly WindowsLeft? _windows;

    // The counts of a stream's windows, for the table being chosen among (Left).
    private WindowsLeft? _left;
    private readonly Room _room;
    private readonly Lock _gate = new Lock();
    private readonly Stack<PartSlate> _slates = [];
    private ResultColumn[]? _columns;

    // Up to where the chosen rows of the groups given now were read.
    private int _fetched;
    private bool _released;

    /// <summary>
    /// A lane of <paramref name="work"/>'s that builds as <paramref name="builder"/> says. With <paramref name="whole"/>, its
    /// one table is the whole result: every operator applies to it. With <paramref name="windows"/>, so are its tables one
    /// after the other, a stream's.
    /// </summary>
    internal PartLane(PartBuilder builder, Work work, bool whole, WindowsLeft? windows = null)
    {
        _windows = windows;
        _builder = builder;
        _whole = whole;
        _rows = whole ? null : builder.Rows();
        _room = work.OpenRoom();
        _room.Yields = true;
        _room.LetAheadGo = () =>
        {
            LetReadyGo?.Invoke();
            LetIdleGo();
        };
    }

    /// <summary>
    /// Lets go of the batch made ready ahead of the reader, for whoever lacks the room, on any flow: with the stores no batch
    /// lies in, all the lane has that can be made again. Null for a lane that makes none ready.
    /// </summary>
    internal Action? LetReadyGo { get; set; }

    /// <summary>What the lane waits for memory by.</summary>
    internal Room Room => _room;

    /// <summary>The groups of <paramref name="table"/>, pinned, for the lane to read.</summary>
    /// <exception cref="VortexMemoryException">The memory will never have room for their order beside the table.</exception>
    internal ValueTask<AggregationOutcome> ReadAsync(AggregationPartition table, CancellationToken cancellationToken) =>
        _room.DoAsync(static on => on.Table.Outcome(on.Room), (Table: table, Room: _room), cancellationToken);

    /// <summary>
    /// The groups of <paramref name="outcome"/> to give, in their order, and the first of them and the one past the last: the
    /// operators applied, unless they were (<paramref name="chosen"/>). The groups are the outcome's.
    /// </summary>
    /// <exception cref="VortexMemoryException">The memory will never have room for what the operators read beside the table.</exception>
    internal async ValueTask<(Block<int> Groups, int From, int To)> ChooseAsync(AggregationOutcome outcome, bool chosen, CancellationToken cancellationToken)
    {
        AggregationQuery query = _builder.Query;
        _fetched = -1;
        outcome.Room ??= _room;
        if (chosen)
        {
            await GroupSelection.SettleAsync(query, outcome, _builder.Spec, new BlockSlice<int>(outcome.Order, 0, outcome.Count), cancellationToken).ConfigureAwait(false);
            return (outcome.Order, 0, outcome.Count);
        }

        if (_whole)
        {
            // Counted once they are chosen: given up midway, they are chosen again, or by another.
            WindowsLeft left = Left(query);
            (Block<int> kept, int all) = await GroupSelection.ApplyAsync(query, outcome, _builder.Spec, left, query.Operators.Length, cancellationToken).ConfigureAwait(false);
            (int first, int last) = left.Cut(query.Operators.Length, all);
            _windows?.Set(left);
            return (kept, first, last);
        }

        (Block<int> groups, int count) = await GroupSelection.ApplyAsync(
            query, outcome, _builder.Spec, windows: null, _rows?.InParts ?? query.Operators.Length, cancellationToken).ConfigureAwait(false);
        if (_rows is { } rows && rows.Reach <= count / 2 && (GroupOrder)query.Operators[rows.InParts] is { } order && GroupSelection.RanksApart(query, outcome, order))
        {
            // The first of an order over every part are among the first of each: the others' rows are never built.
            (groups, count) = await GroupSelection.OrderAsync(query, outcome, order, groups, count, rows.Reach, cancellationToken).ConfigureAwait(false);
        }

        return (groups, 0, count);
    }

    /// <summary>What the windows have left before the table, in counts of the lane's own.</summary>
    private WindowsLeft Left(AggregationQuery query)
    {
        if (_windows is null)
        {
            return new WindowsLeft(query);
        }

        _left ??= _windows.Copy();
        _left.Set(_windows);
        return _left;
    }

    /// <summary>
    /// The next batch of <paramref name="groups"/>, from <paramref name="from"/>, <paramref name="to"/> at most: as many as a
    /// batch takes, or, when it <paramref name="cuts"/>, as there is room for.
    /// </summary>
    /// <exception cref="VortexMemoryException">The memory will never have room for the batch beside the table; for one group when it cuts.</exception>
    internal async ValueTask<PartSlate> BuildAsync(AggregationOutcome outcome, Block<int> groups, int from, int to, bool cuts, CancellationToken cancellationToken)
    {
        // The rows the result reads of the chosen ones, unless they are read once every part is in the order of their places.
        if (_builder.Query.Plan.Chosen.Length > 0 && _rows is not { Late: true } && !outcome.ChosenRead)
        {
            if (from >= _fetched)
            {
                _fetched = from + await FetchAsync(outcome, new BlockSlice<int>(groups, from, to - from), cuts, cancellationToken).ConfigureAwait(false);
            }

            to = _fetched;
        }

        int rows = Math.Min(_builder.BatchRows, to - from);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!await _room.FitAsync(cancellationToken).ConfigureAwait(false))
            {
                rows = Fewer(rows, cuts);
                continue;
            }

            PartSlate? slate = null;
            try
            {
                slate = Take();
                _columns ??= _rows?.PartColumns() ?? _builder.Query.NewColumns();
                slate.Build(_columns, outcome, groups.AsSpan(from, rows), _room.Work.BatchBytes);
                PartSlate built = slate;
                slate = null;
                _room.Settle();
                return built;
            }
            catch (VortexMemoryException) when (_room.IsRefused)
            {
                // Built again, once the lane has waited for the room it lacked.
                continue;
            }
            finally
            {
                slate?.Release();
            }
        }
    }

    /// <summary>Reads the chosen rows of the first of <paramref name="groups"/>, as many as there is room for: how many.</summary>
    private async ValueTask<int> FetchAsync(AggregationOutcome outcome, BlockSlice<int> groups, bool cuts, CancellationToken cancellationToken)
    {
        AggregationHost host = _builder.Query.Host;
        int rows = groups.Length;
        while (true)
        {
            // The rows read before were built into batches.
            outcome.LetChosen();
            if (!await _room.FitAsync(cancellationToken).ConfigureAwait(false))
            {
                rows = Fewer(rows, cuts);
                continue;
            }

            try
            {
                await ChosenFetch.FetchAsync(outcome, host.Source, _builder.Spec, host.Counters, groups[..rows], cancellationToken).ConfigureAwait(false);
                return rows;
            }
            catch (VortexMemoryException) when (_room.IsRefused || (cuts && rows > 1))
            {
                // Read again, once the lane has waited for the room it lacked; fewer, when the read has none beside them.
                rows = _room.IsRefused ? rows : Fewer(rows, cuts);
            }
        }
    }

    /// <summary>Half of the <paramref name="rows"/> the memory will never have room for, when they can be cut.</summary>
    private int Fewer(int rows, bool cuts)
    {
        if (rows == 1 || !cuts)
        {
            throw _room.TooMuch();
        }

        LetIdleGo();
        _room.Smaller();
        return Math.Max(1, rows / 2);
    }

    /// <summary>A batch comes back, read: its store serves the next one, unless others wait for its room.</summary>
    internal void Give(PartSlate slate)
    {
        lock (_gate)
        {
            if (!_released && !_room.Engine.IsShort(_room.Work))
            {
                _slates.Push(slate);
                _room.HoldAhead();
                return;
            }
        }

        slate.Release();
    }

    /// <summary>The lane builds no more: its stores go, and those its reader still holds go as they come back.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            _released = true;
        }

        LetIdleGo();
        foreach (ResultColumn column in _columns ?? [])
        {
            column.Release();
        }

        _columns = null;
        _room.Dispose();
    }

    private void LetIdleGo()
    {
        while (true)
        {
            PartSlate? idle;
            lock (_gate)
            {
                if (!_slates.TryPop(out idle))
                {
                    return;
                }
            }

            idle.Release();
        }
    }

    private PartSlate Take()
    {
        lock (_gate)
        {
            if (_slates.TryPop(out PartSlate? slate))
            {
                return slate;
            }
        }

        MemoryAccount account = _room.Account;
        VortexSessionOptions options = _builder.Query.Session.Options;
        return new PartSlate(this, (StructStore)ColumnStores.Create(_builder.TypeOf(_rows), account, options.Extensions), new CanonicalArena(64, account));
    }
}

/// <summary>A store of the result's columns and the arena its batch is built in: a batch of a part, pooled.</summary>
internal sealed class PartSlate(PartLane lane, StructStore store, CanonicalArena arena)
{
    /// <summary>Gives the batch back, read, to the lane that built it.</summary>
    internal void Give() => lane.Give(this);

    internal StructStore Store { get; } = store;

    internal CanonicalArena Arena { get; } = arena;

    /// <summary>The batch's root in <see cref="Arena"/>.</summary>
    internal int Root { get; private set; }

    /// <summary>The batch's groups.</summary>
    internal int Rows { get; private set; }

    /// <summary>
    /// The values of the first of <paramref name="groups"/> of <paramref name="outcome"/> written in the store, as many as weigh
    /// <paramref name="most"/> bytes, its batch built over them: how many.
    /// </summary>
    internal int Build(ResultColumn[] columns, AggregationOutcome outcome, ReadOnlySpan<int> groups, long most)
    {
        Begin();
        Rows = ResultColumn.AppendWithin(columns, outcome, Store, groups, most);
        Seal();
        return Rows;
    }

    /// <summary>The store emptied for a batch written a few groups at a time (<see cref="Append"/>, then <see cref="Seal"/>).</summary>
    internal void Begin()
    {
        Store.Truncate(0);
        Rows = 0;
    }

    /// <summary>The values of <paramref name="groups"/> of <paramref name="outcome"/> written after those before.</summary>
    internal void Append(ResultColumn[] columns, AggregationOutcome outcome, ReadOnlySpan<int> groups)
    {
        for (int c = 0; c < columns.Length; c++)
        {
            columns[c].Append(outcome, Store.Children[c], groups);
        }

        Rows += groups.Length;
    }

    /// <summary>The batch built over the values written.</summary>
    internal void Seal()
    {
        Arena.ResetKeepingBlocks();
        Root = Store.Build(Arena, Rows);
    }

    internal void Release()
    {
        Store.Release();
        Arena.Reset();
    }
}
