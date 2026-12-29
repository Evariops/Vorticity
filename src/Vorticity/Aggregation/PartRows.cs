using System;
using System.Collections.Generic;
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
/// The rows of a result delivered in parts that need more than their own part: sorted under the query's order, and given the
/// columns of the rows their groups chose, read from the source once for every part.
/// </summary>
/// <remarks>
/// A part holds a share of the groups by the hash of their keys, whose chosen rows lie anywhere in the source: fetched a part
/// at a time, 256 parts decoded the whole of it 256 times. The parts are built without those columns, a row a group with the
/// position it chose; the rows are sorted by that position, and their columns taken a batch at a time, in the order of the
/// source. As many sorts as the result has choices, a first row and a last one for two, then the query's order when it has
/// one: each under the memory, and on the scratch past it (<see cref="ExternalSort"/>).
/// </remarks>
internal sealed class PartRows : IAsyncDisposable
{
    private readonly AggregationQuery _query;
    private readonly QueryMemory? _memory;
    private readonly ScanSpec _spec;
    private readonly int _batchRows;

    // The rows' columns once every one is read: the order's results, the key's components that break their ties, the
    // result's own; the name of each, its type, and the choice it is a column of, -1 for one its part gives.
    private readonly GroupOrder? _order;
    private readonly ResultColumn[] _columns;
    private readonly string[] _names;
    private readonly int[] _choices;
    private readonly int _delivered;

    // The choices read late, those of the plan when its chosen rows are, none otherwise.
    private readonly int _late;

    // The sort that gathers rows, which writes them when the query waits for memory; and what a stage left to let go.
    private ExternalSort _gathering;
    private readonly List<IAsyncDisposable> _stages = [];

    /// <param name="query">The query the parts are of.</param>
    /// <param name="order">The order of its rows; null for none.</param>
    /// <param name="spec">The pass's scan, whose source the chosen rows are read from.</param>
    /// <param name="memory">What the rows are held under; null for none.</param>
    /// <param name="batchRows">The rows of a batch at most.</param>
    internal PartRows(AggregationQuery query, GroupOrder? order, ScanSpec spec, QueryMemory? memory, int batchRows)
    {
        _query = query;
        _order = order;
        _spec = spec;
        _memory = memory;
        _batchRows = batchRows;
        _late = ReadsLate(query) ? query.Plan.ChosenRows.Length : 0;
        _columns = Columns();
        _names = new string[_columns.Length];
        _choices = new int[_columns.Length];
        int orders = order?.Keys.Length ?? 0;
        int ties = order is null ? 0 : query.Keys.Length;
        _delivered = orders + ties;
        for (int c = 0; c < _columns.Length; c++)
        {
            _names[c] = c < orders ? $"$order{c}" : c < _delivered ? $"$tie{c - orders}" : _columns[c].Name;
            object? result = c < orders ? order!.Keys[c].Field.Result : c < _delivered ? null : query.Nodes[c - _delivered];
            _choices[c] = _late > 0 && result is IChosenColumn chosen ? ChoiceOf(chosen) : -1;
        }

        _gathering = Sort(0);
    }

    /// <summary>Whether the chosen rows of <paramref name="query"/>'s parts are read once the parts are gathered: it has some, and no filter on its groups reads them.</summary>
    internal static bool ReadsLate(AggregationQuery query) =>
        query.Plan.Chosen.Length > 0
        && !Array.Exists(query.Operators, static op => op is GroupFilter filter && Array.Exists(filter.Fields, static field => field.Result is IChosenColumn));

    /// <summary>Whether the parts leave the chosen rows to be read here.</summary>
    internal bool Late => _late > 0;

    /// <summary>Whether the order is known of the groups of a part alone, none of its results read late.</summary>
    internal bool RanksInParts => _order is not null && Array.TrueForAll(_choices[..(_delivered - _query.Keys.Length)], static choice => choice < 0);

    /// <summary>The columns the parts are built in.</summary>
    internal VortexSchema PartSchema => SchemaOf(0);

    /// <summary>The columns of <see cref="PartSchema"/>, made anew for a worker that builds a part.</summary>
    internal ResultColumn[] PartColumns()
    {
        ResultColumn[] all = Columns();
        List<ResultColumn> columns = [];
        for (int c = 0; c < all.Length; c++)
        {
            if (_choices[c] < 0)
            {
                columns.Add(all[c]);
            }
        }

        for (int r = 0; r < _late; r++)
        {
            columns.Add(new PositionColumn($"$row{r}", _query.Plan.ChosenRows[r].Row));
        }

        return [.. columns];
    }

    /// <summary>The rows of <paramref name="batch"/>, of <see cref="PartSchema"/>, gathered.</summary>
    internal ValueTask AddAsync(RecordBatch batch, CancellationToken cancellationToken) => _gathering.AddAsync(batch, cancellationToken);

    /// <summary>The rows gathered so far written to the scratch, for a step of the query about to wait for memory.</summary>
    internal ValueTask GiveWayAsync(CancellationToken cancellationToken) => Volatile.Read(ref _gathering).GiveWayAsync(cancellationToken);

    /// <summary>The rows gathered, every column read, in the query's order when it has one: a batch of the result's columns at a time.</summary>
    internal async ValueTask<IAsyncEnumerator<RecordBatch>> RowsAsync(CancellationToken cancellationToken)
    {
        for (int stage = 0; ; stage++)
        {
            ExternalSort sort = _gathering;
            IAsyncEnumerator<RecordBatch> rows = await sort.SortedAsync(cancellationToken).ConfigureAwait(false);
            _stages.Add(rows);
            if (stage == _late)
            {
                return rows;
            }

            Taken taken = new Taken(this, stage, rows, cancellationToken);
            _stages.Add(taken);
            if (stage + 1 == _late && _order is null)
            {
                return taken;
            }

            // The rows it gives go to the next sort, and what this one held goes once it has given its last.
            Volatile.Write(ref _gathering, Sort(stage + 1));
            _stages.Add(sort);
            while (await taken.MoveNextAsync().ConfigureAwait(false))
            {
                await _gathering.AddAsync(taken.Current, cancellationToken).ConfigureAwait(false);
            }

            await LetStagesGoAsync().ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await LetStagesGoAsync().ConfigureAwait(false);
        await _gathering.DisposeAsync().ConfigureAwait(false);
        foreach (ResultColumn column in _columns)
        {
            column.Release();
        }
    }

    private async ValueTask LetStagesGoAsync()
    {
        // The last made first: what reads a sort's rows before the sort.
        for (int s = _stages.Count - 1; s >= 0; s--)
        {
            await _stages[s].DisposeAsync().ConfigureAwait(false);
        }

        _stages.Clear();
    }

    /// <summary>The rows' columns, made anew.</summary>
    private ResultColumn[] Columns()
    {
        ColumnShape[] keys = _query.Keys;
        List<ResultColumn> columns = [];
        if (_order is { } order)
        {
            foreach (OrderKey key in order.Keys)
            {
                columns.Add(key.Field.Column(keys));
            }

            for (int k = 0; k < keys.Length; k++)
            {
                columns.Add(new KeyResultColumn($"$tie{k}", keys[k].Type, k));
            }
        }

        columns.AddRange(_query.NewColumns());
        return [.. columns];
    }

    /// <summary>The choice <paramref name="column"/> is read from, by its place in the plan.</summary>
    private int ChoiceOf(IChosenColumn column)
    {
        IChosenColumn[] chosen = _query.Plan.Chosen;
        int at = Array.FindIndex(chosen, one => string.Equals(one.Key, column.Key, StringComparison.Ordinal));
        return Array.FindIndex(_query.Plan.ChosenRows, choice => Array.IndexOf(choice.Columns, at) >= 0);
    }

    /// <summary>The sort of stage <paramref name="stage"/>: by the position of the stage's choice, or by the query's order once every choice is read.</summary>
    private ExternalSort Sort(int stage)
    {
        VortexSchema schema = SchemaOf(stage);
        if (stage < _late)
        {
            int[] every = new int[schema.Count];
            for (int c = 0; c < every.Length; c++)
            {
                every[c] = c;
            }

            // As many rows as the budget leaves the take that reads them.
            int rows = _memory is null ? _batchRows : AggregationEngine.Batched(_spec, _memory, lanes: 1).Options.BatchRows;
            SortKey position = new SortKey(new ColumnFieldExpr($"$row{stage}"), VortexType.Int64, Descending: false);
            return new ExternalSort(_query.Session, schema, [position], every, _memory, rows > 0 ? Math.Min(rows, _batchRows) : _batchRows);
        }

        SortKey[] chain = new SortKey[_delivered];
        for (int c = 0; c < chain.Length; c++)
        {
            chain[c] = new SortKey(new ColumnFieldExpr(_names[c]), _columns[c].Type, c < _order!.Keys.Length && _order.Keys[c].Descending);
        }

        int[] delivered = new int[_columns.Length - _delivered];
        for (int c = 0; c < delivered.Length; c++)
        {
            delivered[c] = _delivered + c;
        }

        return new ExternalSort(_query.Session, schema, chain, delivered, _memory, _batchRows);
    }

    /// <summary>The columns of the rows of stage <paramref name="stage"/>: those read by then, and the positions of the choices left.</summary>
    private VortexSchema SchemaOf(int stage)
    {
        List<VortexField> fields = [];
        for (int c = 0; c < _columns.Length; c++)
        {
            if (_choices[c] < stage)
            {
                fields.Add(new VortexField(_names[c], _columns[c].Type));
            }
        }

        for (int r = stage; r < _late; r++)
        {
            fields.Add(new VortexField($"$row{r}", VortexType.Int64));
        }

        return VortexSchema.Create([.. fields]);
    }

    /// <summary>
    /// The rows sorted by the position of a choice, with the columns read from it: each batch's rows taken from the source,
    /// written beside the columns it came with.
    /// </summary>
    private sealed class Taken : IAsyncEnumerator<RecordBatch>
    {
        private readonly PartRows _rows;
        private readonly int _choice;
        private readonly IAsyncEnumerator<RecordBatch> _sorted;
        private readonly CancellationToken _cancellationToken;
        private readonly FieldExpr _position;
        private readonly RowPositions _positions = new RowPositions();
        private readonly AggregationOutcome _outcome;
        private readonly StructStore _store;
        private readonly CanonicalArena _arena;

        // The columns written: the one a choice gives at its place, or null for one its batch holds, read by its name.
        private readonly (ResultColumn? Read, FieldExpr? Held)[] _written;
        private RecordBatch? _current;
        private long _given;

        internal Taken(PartRows rows, int choice, IAsyncEnumerator<RecordBatch> sorted, CancellationToken cancellationToken)
        {
            _rows = rows;
            _choice = choice;
            _sorted = sorted;
            _cancellationToken = cancellationToken;
            _position = new ColumnFieldExpr($"$row{choice}");

            // A result of the plan whose groups are a batch's rows: the choice's slot gives the position each holds.
            AggregationPlan plan = rows._query.Plan;
            AggregateSlot[] slots = new AggregateSlot[plan.Aggregates.Length];
            slots[plan.IndexOf(plan.ChosenRows[choice].Row)] = _positions;
            _outcome = new AggregationOutcome(plan, slots, null, default, count: 0) { Memory = rows._memory };

            VortexSchema schema = rows.SchemaOf(choice + 1);
            _written = new (ResultColumn?, FieldExpr?)[schema.Count];
            int at = 0;
            for (int c = 0; c < rows._columns.Length; c++)
            {
                if (rows._choices[c] <= choice)
                {
                    _written[at++] = rows._choices[c] == choice ? (rows._columns[c], null) : (null, new ColumnFieldExpr(rows._names[c]));
                }
            }

            for (; at < _written.Length; at++)
            {
                _written[at] = (null, new ColumnFieldExpr(schema[at].Name));
            }

            MemoryAccount account = QueryMemory.AccountOf(rows._memory);
            _store = (StructStore)ColumnStores.Create(VortexTypes.ToDType(schema, new DTypeArena()), account, rows._query.Session.Options.Extensions);
            _arena = new CanonicalArena(GroupBatches.ResultNodes(schema.Count), account);
        }

        public RecordBatch Current => _current!;

        public async ValueTask<bool> MoveNextAsync()
        {
            if (!await _sorted.MoveNextAsync().ConfigureAwait(false))
            {
                return false;
            }

            RecordBatch batch = _sorted.Current;
            int count = batch.RowCount;
            _positions.Read(batch.Arena, FilterEvaluator.Resolve(batch.Arena, batch.RootIndex, _position, count), count);
            Block<int> groups = Blocks.Rent<int>(count);
            try
            {
                for (int g = 0; g < count; g++)
                {
                    groups[g] = g;
                }

                await ChosenFetch.FetchAsync(
                    _outcome, _rows._query.Host.Source, _rows._spec, _rows._query.Host.Counters, new BlockSlice<int>(groups, 0, count), _cancellationToken, _choice)
                    .ConfigureAwait(false);
                _current?.Dispose();
                _store.Truncate(0);
                using (_rows._memory?.Delivers() ?? default)
                {
                    for (int c = 0; c < _written.Length; c++)
                    {
                        if (_written[c].Read is { } read)
                        {
                            read.Append(_outcome, _store.Children[c], groups.AsSpan(0, count));
                        }
                        else
                        {
                            StoreRows.Append(_store.Children[c], batch.Arena, FilterEvaluator.Resolve(batch.Arena, batch.RootIndex, _written[c].Held!, count), validated: true);
                        }
                    }
                }
            }
            finally
            {
                Blocks.Return(groups);
            }

            _arena.ResetKeepingBlocks();
            _current = RecordBatch.Over(_arena, _store.Build(_arena, count), _given, _current);
            _given += count;
            return true;
        }

        public ValueTask DisposeAsync()
        {
            _current?.Dispose();
            _current = null;
            _outcome.LetChosen();
            _positions.Release();
            _store.Release();
            _arena.Reset();
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>The position a choice kept for each group, a column of the rows its columns are read into; -1 for a group without a row.</summary>
    private sealed class PositionColumn(string name, IAggregateNode choice) : ResultColumn(name, VortexType.Int64)
    {
        private ValueScratch<long> _positions;

        internal override void Append(AggregationOutcome outcome, ColumnStore store, ReadOnlySpan<int> groups)
        {
            AggregateSlot<long> slot = (AggregateSlot<long>)outcome.SlotOf(choice);
            _positions.Grow(groups.Length);
            Span<long> positions = _positions.Values;
            for (int g = 0; g < groups.Length; g++)
            {
                positions[g] = slot.Result(groups[g]);
            }

            ElementWriter.Append(store.Leaf, (ReadOnlySpan<long>)positions[..groups.Length]);
        }

        internal override void Release() => _positions.Return();
    }

    /// <summary>The slot of a choice whose groups are a batch's rows: the position each came with.</summary>
    private sealed class RowPositions : AggregateSlot<long>
    {
        private ValueScratch<long> _positions;

        internal void Read(CanonicalArena arena, int node, int rows)
        {
            _positions.Grow(rows);
            ResultValues.Copy(arena, node, VortexType.Int64, _positions.Values);
        }

        internal override long Result(int group) => _positions.Values[group];

        internal override void Release() => _positions.Return();

        internal override void EnsureGroups(int groups)
        {
        }

        internal override void StepRange(in BatchInput input, int start, int end, int group) => throw Folded();

        internal override void StepRows(in BatchInput input, ReadOnlySpan<int> groups) => throw Folded();

        internal override void MergeFrom(AggregateSlot other, ReadOnlySpan<int> from, ReadOnlySpan<int> into) => throw Folded();

        internal override void Keep(ReadOnlySpan<int> groups) => throw Folded();

        private static InvalidOperationException Folded() => new InvalidOperationException("Positions read back are not folded again.");
    }
}
