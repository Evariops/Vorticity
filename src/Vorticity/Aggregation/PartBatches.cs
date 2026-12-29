using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Types;
using Vorticity.Writing;

namespace Vorticity.Aggregating;

/// <summary>
/// The batches of the parts of a core's result, each built where its part is applied: the operators on
/// its groups applied, its chosen rows fetched, its
/// groups written into stores of the result's columns while they are in the cache of the core that
/// applied them, then the part let go. The result's reader hands the batches out, in the order the
/// parts come, and gives each store back once its batch is done with.
/// </summary>
/// <remarks>
/// A result's columns keep what they read a batch with: each worker builds with a set of its own,
/// taken from a pool as it starts a part. The stores are pooled too, a batch each: the parts built
/// ahead of the reader hold as many as the bound on them allows.
/// </remarks>
internal sealed class PartBuilder
{
    private readonly AggregationQuery _query;
    private readonly int _batchRows;
    private readonly ScanSpec _spec;

    // The column sets the workers build with, one taken at a time under the gate: a concurrent bag made a
    // queue and a slot for each thread that gave one back, two dozen objects a query.
    private readonly Stack<ResultColumn[]> _columns = [];
    private readonly Lock _gate = new Lock();
    private readonly Stack<PartSlate> _slates = [];
    private DType _dtype;
    private bool _released;

    // A result whose rows are gathered: the operators before its order alone, the groups of that order its windows
    // reach, and the rows' columns, which each part is built into, its chosen rows read by whoever gathers them or not.
    private int? _until;
    private long _reach;
    private Func<ResultColumn[]>? _rowColumns;
    private bool _late;

    internal PartBuilder(AggregationQuery query, int batchRows)
    {
        _query = query;
        _batchRows = batchRows;
        _spec = query.Host.Spec(query.RowFilter);
    }

    /// <summary>
    /// Each part built into <paramref name="rows"/>, after the operators before <paramref name="order"/>, the query's order,
    /// alone, every one when it has none; of a part's groups, the first <paramref name="reach"/> in the order at most, the
    /// ones its windows can keep, when a part ranks them alone. Asked before any part is built.
    /// </summary>
    internal void Gather(PartRows rows, int? order, long reach)
    {
        lock (_gate)
        {
            _until = order;
            _reach = rows.RanksInParts ? reach : 0;
            _rowColumns = rows.PartColumns;
            _late = rows.Late;
            _dtype = VortexTypes.ToDType(rows.PartSchema, new DTypeArena());
            _columns.Clear();
        }
    }

    /// <summary>
    /// The batches of the groups of <paramref name="outcome"/>, a part's, its operators keep, each of
    /// the result's batch at most; the groups the part found, before its operators, counted.
    /// </summary>
    internal async ValueTask<PartResult> BuildAsync(AggregationOutcome outcome, CancellationToken cancellationToken)
    {
        // The result's window is the reader's, over every part: each part's chosen rows are read for
        // every group its operators keep, unless they are read once every part is gathered.
        (Block<int> groups, int count) = await GroupSelection.ApplyAsync(_query, outcome, _spec, cancellationToken, windowed: false, until: _until, late: _late).ConfigureAwait(false);
        PartResult result = new PartResult(outcome.Count);
        bool topped = TryTop(outcome, groups, count, out Block<int> top, out int kept, cancellationToken);
        if (topped)
        {
            (groups, count) = (top, kept);
        }

        ResultColumn[]? columns;
        lock (_gate)
        {
            _columns.TryPop(out columns);
        }

        try
        {
            columns ??= _rowColumns is { } rows ? rows() : _query.NewColumns();
            using QueryMemory.Delivery delivering = outcome.Memory?.Delivers() ?? default;
            for (int from = 0; from < count; from += _batchRows)
            {
                cancellationToken.ThrowIfCancellationRequested();
                PartSlate slate = Take(QueryMemory.AccountOf(outcome.Memory));
                result.Slates.Add(slate);
                slate.Build(columns, outcome, groups.AsSpan(from, Math.Min(_batchRows, count - from)));
            }
        }
        catch
        {
            Give(result);
            throw;
        }
        finally
        {
            if (columns is not null)
            {
                lock (_gate)
                {
                    _columns.Push(columns);
                }
            }

            if (topped)
            {
                GroupSelection.LetGo(outcome.Memory, top, kept);
            }

            outcome.LetChosen();
        }

        return result;
    }

    /// <summary>
    /// The first groups of a part in the order its result is sorted in runs by, as many as the order's
    /// windows reach: no other of the part is among the result's, whatever the other parts hold, its
    /// ties broken by the key here as they are by the sort. The rows of the others are neither built,
    /// nor sorted, nor written to a run. False, every group left to the sort, when the windows reach
    /// more than half of the part's, which ranking them first would hardly spare; when the ranking would
    /// build a column, which the workers building other parts would share; or when the query's memory does
    /// not grant the ranking's scratch, less than the rows of the part it spares.
    /// </summary>
    private bool TryTop(AggregationOutcome outcome, Block<int> groups, int count, out Block<int> top, out int kept, CancellationToken cancellationToken)
    {
        top = default;
        kept = 0;
        if (_until is not { } at || _reach <= 0 || _reach > count / 2)
        {
            return false;
        }

        GroupOrder order = (GroupOrder)_query.Operators[at];
        if (!GroupSelection.RanksApart(_query, outcome, order))
        {
            return false;
        }

        try
        {
            (top, kept) = GroupSelection.Order(_query, outcome, order, groups, count, _reach, cancellationToken);
            return true;
        }
        catch (VortexMemoryException)
        {
            return false;
        }
    }

    /// <summary>The stores of a part's batches back in the pool: delivered, or never to be.</summary>
    internal void Give(PartResult result)
    {
        foreach (PartSlate slate in result.Slates)
        {
            Give(slate);
        }

        result.Slates.Clear();
    }

    /// <summary>A store back in the pool once its batch is done with; let go once the result is.</summary>
    internal void Give(PartSlate slate)
    {
        lock (_gate)
        {
            if (!_released)
            {
                _slates.Push(slate);
                return;
            }
        }

        slate.Release();
    }

    /// <summary>The stores no batch lies in let go, their blocks given back: what the result keeps for its next parts and can do without while it waits for memory.</summary>
    internal void LetIdleGo()
    {
        while (true)
        {
            PartSlate? idle;
            lock (_gate)
            {
                if (_released || !_slates.TryPop(out idle))
                {
                    return;
                }
            }

            idle.Release();
        }
    }

    /// <summary>Every store in the pool let go, their buffers back in the library's pool: the result is done.</summary>
    internal void Release()
    {
        lock (_gate)
        {
            _released = true;
        }

        // Past the flag, no store comes back to the pool: the ones on it are the last. The workers are done
        // building: their columns' scratch goes back to the pool.
        foreach (PartSlate slate in _slates)
        {
            slate.Release();
        }

        _slates.Clear();
        foreach (ResultColumn[] columns in _columns)
        {
            foreach (ResultColumn column in columns)
            {
                column.Release();
            }
        }

        _columns.Clear();
    }

    /// <summary>A store of the pool, or a new one under <paramref name="account"/>: the question's, which its result's batches count in until it is delivered.</summary>
    private PartSlate Take(MemoryAccount account)
    {
        DType dtype;
        lock (_gate)
        {
            if (_slates.TryPop(out PartSlate? slate))
            {
                return slate;
            }

            if (_dtype.IsDefault)
            {
                _dtype = VortexTypes.ToDType(_query.Schema, new DTypeArena());
            }

            dtype = _dtype;
        }

        VortexSessionOptions options = _query.Session.Options;
        return new PartSlate((StructStore)ColumnStores.Create(dtype, account, options.Extensions), new CanonicalArena(64, account));
    }
}

/// <summary>A part's batches, built, and the groups the part found before its operators.</summary>
internal sealed class PartResult(long groups)
{
    /// <summary>The part's batches, in order.</summary>
    internal List<PartSlate> Slates { get; } = [];

    internal long Groups { get; } = groups;

    /// <summary>The bytes of the part's batches, whose rows their stores accept: a store counts no other.</summary>
    internal long Commit()
    {
        long bytes = 0;
        foreach (PartSlate slate in Slates)
        {
            slate.Store.Commit();
            bytes += slate.Store.CommittedBytes;
        }

        return bytes;
    }
}

/// <summary>A store of the result's columns and the arena its batch is built in: a batch of a part, pooled.</summary>
internal sealed class PartSlate(StructStore store, CanonicalArena arena)
{
    internal StructStore Store { get; } = store;

    internal CanonicalArena Arena { get; } = arena;

    /// <summary>The batch's root in <see cref="Arena"/>.</summary>
    internal int Root { get; private set; }

    /// <summary>The batch's groups.</summary>
    internal int Rows { get; private set; }

    /// <summary>What the query's memory holds for the batch while it waits to be read; 0 when nothing.</summary>
    internal long Held { get; set; }

    /// <summary>The values of <paramref name="groups"/> of <paramref name="outcome"/> written in the store, its batch built over them.</summary>
    internal void Build(ResultColumn[] columns, AggregationOutcome outcome, ReadOnlySpan<int> groups)
    {
        Begin();
        Append(columns, outcome, groups);
        Seal();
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
