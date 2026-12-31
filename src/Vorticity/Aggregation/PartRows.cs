using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Compute;
using Vorticity.Expressions;
using Vorticity.Paging;
using Vorticity.Scanning;
using Vorticity.Types;
using Vorticity.Writing;

namespace Vorticity.Aggregating;

/// <summary>
/// The rows of a result delivered in parts that need more than their own part: through the query's windows and orders and the
/// filters after them (<see cref="GroupSteps"/>), and given the columns of the rows their groups chose, read from the source
/// once for every part.
/// </summary>
/// <remarks>
/// A part holds a share of the groups by the hash of their keys, whose chosen rows lie anywhere in the source: fetched a part
/// at a time, 256 parts decoded the whole of it 256 times. The parts are built without those columns, a row a group with the
/// position it chose; the rows are sorted by that position, and their columns taken a batch at a time, in the order of the
/// source. As many sorts as the result has choices, a first row and a last one for two, then one for each of the query's
/// orders: each in memory while there is room, in pages past it (<see cref="ExternalSort"/>). With neither, the rows go through
/// as their parts come.
/// </remarks>
internal sealed class PartRows : IAsyncDisposable
{
    private readonly AggregationQuery _query;
    private readonly ScanSpec _spec;
    private readonly int _batchRows;

    // The rows' columns once every one is read: those of the operators, the results of each order, the key's components that
    // break their ties and what the filters read, then the result's own; the name of each, its type, and the choice it is a
    // column of, -1 for one its part gives.
    private readonly GroupSteps _steps;
    private readonly ResultFieldExpr[] _filtered;
    private readonly int[] _orders;
    private readonly int _hidden;
    private readonly ResultColumn[] _columns;
    private readonly string[] _names;
    private readonly int[] _choices;

    // The choices read late, those of the plan when its chosen rows are, none otherwise.
    private readonly int _late;

    // The query whose memory the rows are held in, once they are read.
    private Work? _work;

    // The sort that gathers rows, and what the rows given come through.
    private ExternalSort? _gathering;
    private readonly List<IAsyncDisposable> _stages = [];

    /// <param name="query">The query the parts are of.</param>
    /// <param name="spec">The pass's scan, whose source the chosen rows are read from.</param>
    /// <param name="batchRows">The rows of a batch at most.</param>
    internal PartRows(AggregationQuery query, ScanSpec spec, int batchRows)
    {
        GroupSteps steps = new GroupSteps(query);
        _query = query;
        _steps = steps;
        _spec = spec;
        _batchRows = batchRows;
        _late = ReadsLate(query) ? query.Plan.ChosenRows.Length : 0;

        // The fields the filters past the parts read, once each, by the name their predicates know them by.
        Dictionary<string, ResultFieldExpr> filtered = [];
        foreach (GroupOperator[] run in steps.Runs)
        {
            foreach (GroupOperator op in run)
            {
                foreach (ResultFieldExpr field in op is GroupFilter filter ? filter.Fields : [])
                {
                    _ = filtered.TryAdd(field.Path, field);
                }
            }
        }

        _filtered = [.. filtered.Values];
        List<string> names = [];
        List<object?> results = [];
        _orders = new int[steps.Orders.Length];
        for (int o = 0; o < _orders.Length; o++)
        {
            _orders[o] = names.Count;
            foreach (OrderKey key in steps.Orders[o].Keys)
            {
                names.Add($"$order{names.Count}");
                results.Add(key.Field.Result);
            }
        }

        Ties = names.Count;
        for (int k = 0; _orders.Length > 0 && k < query.Keys.Length; k++)
        {
            names.Add($"$tie{k}");
            results.Add(null);
        }

        foreach (ResultFieldExpr field in _filtered)
        {
            names.Add(field.Path);
            results.Add(field.Result);
        }

        _hidden = names.Count;
        _columns = Columns();
        for (int c = _hidden; c < _columns.Length; c++)
        {
            names.Add(_columns[c].Name);
            results.Add(query.Nodes[c - _hidden]);
        }

        _names = [.. names];
        _choices = [.. results.ConvertAll(result => _late > 0 && result is IChosenColumn chosen ? ChoiceOf(chosen) : -1)];
    }

    /// <summary>Where the key's components lie among the columns, after the results of the orders.</summary>
    private int Ties { get; }

    /// <summary>Whether the chosen rows of <paramref name="query"/>'s parts are read once the parts are gathered: it has some, and no filter the parts apply reads them.</summary>
    internal static bool ReadsLate(AggregationQuery query)
    {
        if (query.Plan.Chosen.Length == 0)
        {
            return false;
        }

        foreach (GroupOperator op in query.Operators)
        {
            if (op is not GroupFilter filter)
            {
                break;
            }

            if (Array.Exists(filter.Fields, static field => field.Result is IChosenColumn))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The first operators, filters, that each part applies to its own groups.</summary>
    internal int InParts => _steps.InParts;

    /// <summary>Whether the rows go through an order.</summary>
    internal bool Orders => _orders.Length > 0;

    /// <summary>Whether the parts leave the chosen rows to be read here.</summary>
    internal bool Late => _late > 0;

    /// <summary>The groups of a part that can be among the result's, the first in the first order: every one unless the part ranks its own, none of the order's results read late.</summary>
    internal long Reach => _orders.Length > 0 && Array.TrueForAll(_choices[.._steps.Orders[0].Keys.Length], static choice => choice < 0) ? _steps.Reach : long.MaxValue;

    /// <summary>The rows given to the first order's sort.</summary>
    internal long Sorted { get; private set; }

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

    /// <summary>
    /// The rows of the result, a batch of its columns at a time, from those of its parts, batches of <see cref="PartSchema"/>
    /// this disposes: every column read, through the query's operators. Held in the memory of <paramref name="work"/>.
    /// </summary>
    internal async ValueTask<IAsyncEnumerator<RecordBatch>> RowsAsync(IAsyncEnumerator<RecordBatch> parts, Work work, CancellationToken cancellationToken)
    {
        _work = work;

        // Rows in no order go through the windows that come first before their chosen columns are read.
        _stages.Add(parts);
        int first = _late > 0 ? _steps.FirstWindows : _steps.Runs[0].Length;
        bool drops = _hidden > 0;
        IAsyncEnumerator<RecordBatch> rows = ThroughAsync(parts, _steps.Runs[0].AsSpan(0, first), drops && _late == 0 && _orders.Length == 0, cancellationToken);
        for (int choice = 0; choice < _late; choice++)
        {
            rows = await SortedAsync(PositionSort(choice), rows, cancellationToken).ConfigureAwait(false);
            rows = new Taken(this, choice, rows, cancellationToken);
            _stages.Add(rows);
        }

        if (_late > 0)
        {
            rows = ThroughAsync(rows, _steps.Runs[0].AsSpan(first), drops && _orders.Length == 0, cancellationToken);
        }

        for (int o = 0; o < _orders.Length; o++)
        {
            // The last order delivers the result's columns alone, unless a filter reads others after it.
            bool last = o == _orders.Length - 1;
            bool filters = _steps.FiltersAfter(o);
            rows = await SortedAsync(OrderSort(o, whole: !last || filters), rows, cancellationToken).ConfigureAwait(false);
            rows = ThroughAsync(rows, _steps.Runs[o + 1], last && filters, cancellationToken);
        }

        return rows;
    }

    /// <summary>The rows through a run of filters and windows, the operators' columns left out when <paramref name="drops"/>.</summary>
    private IAsyncEnumerator<RecordBatch> ThroughAsync(IAsyncEnumerator<RecordBatch> rows, ReadOnlySpan<GroupOperator> steps, bool drops, CancellationToken cancellationToken)
    {
        if (steps.IsEmpty && !drops)
        {
            return rows;
        }

        DType? delivered = drops ? VortexTypes.ToDType(_query.Schema, new DTypeArena()) : null;
        SteppedRows stepped = new SteppedRows(rows, steps, _hidden, delivered, _work!, cancellationToken);
        _stages.Add(stepped);
        return stepped;
    }

    /// <summary>The rows sorted: read to their last by <paramref name="sort"/>, then what gave them let go.</summary>
    private async ValueTask<IAsyncEnumerator<RecordBatch>> SortedAsync(ExternalSort sort, IAsyncEnumerator<RecordBatch> rows, CancellationToken cancellationToken)
    {
        _gathering = sort;
        long sorted = 0;
        while (await rows.MoveNextAsync().ConfigureAwait(false))
        {
            sorted += rows.Current.RowCount;
            await sort.AddAsync(rows.Current, cancellationToken).ConfigureAwait(false);
        }

        await LetStagesGoAsync().ConfigureAwait(false);
        Sorted = sorted;
        _stages.Add(sort);
        IAsyncEnumerator<RecordBatch> inOrder = sort.SortedAsync(cancellationToken);
        _stages.Add(inOrder);
        return inOrder;
    }

    public async ValueTask DisposeAsync()
    {
        await LetStagesGoAsync().ConfigureAwait(false);
        if (_gathering is { } gathering)
        {
            await gathering.DisposeAsync().ConfigureAwait(false);
        }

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
        foreach (GroupOrder order in _steps.Orders)
        {
            foreach (OrderKey key in order.Keys)
            {
                columns.Add(key.Field.Column(keys));
            }
        }

        for (int k = 0; _orders.Length > 0 && k < keys.Length; k++)
        {
            columns.Add(new KeyResultColumn($"$tie{k}", keys[k].Type, k));
        }

        foreach (ResultFieldExpr field in _filtered)
        {
            columns.Add(field.Column(keys));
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

    /// <summary>The sort of the rows by the position of choice <paramref name="choice"/>.</summary>
    private ExternalSort PositionSort(int choice)
    {
        VortexSchema schema = SchemaOf(choice);
        SortKey position = new SortKey(new ColumnFieldExpr($"$row{choice}"), VortexType.Int64, Descending: false);
        return new ExternalSort(_query.Session, schema, [position], Numbered(0, schema.Count), _work!, _batchRows);
    }

    /// <summary>The sort of the rows by order <paramref name="order"/>, its ties by the key, which gives every column when <paramref name="whole"/>, the result's alone otherwise.</summary>
    private ExternalSort OrderSort(int order, bool whole)
    {
        OrderKey[] keys = _steps.Orders[order].Keys;
        SortKey[] chain = new SortKey[keys.Length + _query.Keys.Length];
        for (int k = 0; k < chain.Length; k++)
        {
            int column = k < keys.Length ? _orders[order] + k : Ties + k - keys.Length;
            chain[k] = new SortKey(new ColumnFieldExpr(_names[column]), _columns[column].Type, k < keys.Length && keys[k].Descending);
        }

        int[] delivered = whole ? Numbered(0, _columns.Length) : Numbered(_hidden, _columns.Length - _hidden);
        return new ExternalSort(_query.Session, SchemaOf(_late), chain, delivered, _work!, _batchRows);
    }

    private static int[] Numbered(int first, int count)
    {
        int[] numbers = new int[count];
        for (int n = 0; n < count; n++)
        {
            numbers[n] = first + n;
        }

        return numbers;
    }

    /// <summary>The columns of the rows once <paramref name="stage"/> choices are read: those read by then, and the positions of the choices left.</summary>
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
        private readonly Room _room;
        private readonly StructStore _store;
        private readonly CanonicalArena _arena;

        // The columns written: the one a choice gives at its place, or null for one its batch holds, read by its name.
        private readonly (ResultColumn? Read, FieldExpr? Held)[] _written;
        private RecordBatch? _current;
        private long _given;

        // The rows of the sorted batch in hand that are written out already, and how many are read at once.
        private int _done;
        private int _most = int.MaxValue;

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
            _room = rows._work!.OpenRoom();
            _room.Yields = true;
            _outcome = new AggregationOutcome(plan, slots, null, default, count: 0) { Room = _room };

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

            _store = (StructStore)ColumnStores.Create(VortexTypes.ToDType(schema, new DTypeArena()), _room.Account, rows._query.Session.Options.Extensions);
            _arena = new CanonicalArena(GroupBatches.ResultNodes(schema.Count), _room.Account);
        }

        public RecordBatch Current => _current!;

        public async ValueTask<bool> MoveNextAsync()
        {
            if (_done == 0)
            {
                if (!await _sorted.MoveNextAsync().ConfigureAwait(false))
                {
                    return false;
                }

                RecordBatch next = _sorted.Current;
                _positions.Read(next.Arena, FilterEvaluator.Resolve(next.Arena, next.RootIndex, _position, next.RowCount), next.RowCount);
            }

            _current?.Dispose();
            RecordBatch batch = _sorted.Current;
            while (true)
            {
                _cancellationToken.ThrowIfCancellationRequested();
                int count = Math.Min(_most, batch.RowCount - _done);
                if (!await _room.FitAsync(_cancellationToken).ConfigureAwait(false))
                {
                    // The memory will never have room for the rows of so many.
                    _most = count == 1 ? throw _room.TooMuch() : count / 2;
                    _room.Smaller();
                    continue;
                }

                try
                {
                    await TakeAsync(batch, _done, count).ConfigureAwait(false);
                    _done = _done + count < batch.RowCount ? _done + count : 0;
                    _given += count;
                    _room.Settle();
                    return true;
                }
                catch (VortexMemoryException) when (_room.IsRefused || count > 1)
                {
                    // Taken again, once the memory had back what they held and has all they lacked: fewer when it is the read
                    // of them that has no room beside.
                    _most = _room.IsRefused ? _most : count / 2;
                    _store.Release();
                    _arena.Reset();
                }
                finally
                {
                    _outcome.LetChosen();
                }
            }
        }

        /// <summary>
        /// The <paramref name="count"/> rows of <paramref name="batch"/> from <paramref name="first"/>, with the columns read of
        /// the row each chose, as the current batch.
        /// </summary>
        private async ValueTask TakeAsync(RecordBatch batch, int first, int count)
        {
            Block<int> groups = Blocks.Rent<int>(count);
            try
            {
                for (int g = 0; g < count; g++)
                {
                    groups[g] = first + g;
                }

                await ChosenFetch.FetchAsync(
                    _outcome, _rows._query.Host.Source, _rows._spec, _rows._query.Host.Counters, new BlockSlice<int>(groups, 0, count), _cancellationToken, _choice)
                    .ConfigureAwait(false);
                _store.Truncate(0);
                for (int c = 0; c < _written.Length; c++)
                {
                    if (_written[c].Read is { } read)
                    {
                        read.Append(_outcome, _store.Children[c], groups.AsSpan(0, count));
                    }
                    else
                    {
                        int held = FilterEvaluator.Resolve(batch.Arena, batch.RootIndex, _written[c].Held!, batch.RowCount);
                        StoreRows.Append(
                            _store.Children[c], batch.Arena, count == batch.RowCount ? held : CanonicalFilter.Apply(batch.Arena, held, groups.AsSpan(0, count)), validated: true);
                    }
                }
            }
            finally
            {
                Blocks.Return(groups);
            }

            _arena.ResetKeepingBlocks();
            _current = RecordBatch.Over(_arena, _store.Build(_arena, count), _given, _current);
        }

        public ValueTask DisposeAsync()
        {
            _current?.Dispose();
            _current = null;
            _outcome.LetChosen();
            _positions.Release();
            _store.Release();
            _arena.Reset();
            _room.Dispose();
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

        internal override void StepRange(in BatchInput input, int start, int end, int group) => throw NotFolded();

        internal override void StepRows(in BatchInput input, ReadOnlySpan<int> groups) => throw NotFolded();

        internal override void MergeFrom(AggregateSlot other, ReadOnlySpan<int> from, ReadOnlySpan<int> into) => throw NotFolded();

        internal override void Keep(ReadOnlySpan<int> groups) => throw NotFolded();

        private static InvalidOperationException NotFolded() => new InvalidOperationException("Positions read back are not folded again.");
    }
}
