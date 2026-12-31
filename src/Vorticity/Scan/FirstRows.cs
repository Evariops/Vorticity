using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Aggregating;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Compute;
using Vorticity.Execution;
using Vorticity.Expressions;
using Vorticity.Layouts;
using Vorticity.Paging;
using Vorticity.Scanning;
using Vorticity.Types;
using Vorticity.Writing;

namespace Vorticity;

/// <summary>How many rows of each value of a key a scan delivers (<see cref="Scan{TRecord}.TakeBy{TKey}"/>): those that come first in its order.</summary>
/// <param name="Count">The rows of a value at most.</param>
/// <param name="Keys">The columns of the key.</param>
internal sealed record RowsBy(int Count, ColumnSym[] Keys);

/// <summary>
/// The first rows of each value of a key: the key, the order and the place of every row are sorted, each lane its own part, cut
/// down to the first of each value as they come, and the rows kept are read at their places.
/// </summary>
/// <remarks>
/// <para>
/// A key of few values is cut down to a few rows whatever the source holds, and nothing leaves the memory; one of many is sorted
/// through pages, as any sort (<see cref="ExternalSort"/>).
/// </para>
/// <para>
/// A source that reads no rows by their places, a query's result, is read once: its rows go through the sort whole.
/// </para>
/// </remarks>
internal sealed class FirstRows
{
    /// <summary>The rows a sort gathers past those it was last cut down to, before it is again.</summary>
    private const int LeastSlack = 65_536;

    /// <summary>The rows read at their places at once.</summary>
    private const int PlacesAtOnce = 32_768;

    private readonly ScanSource _source;
    private readonly ScanSpec _spec;
    private readonly IProjectionElement[] _elements;
    private readonly ProjectedColumn[] _columns;
    private readonly RowsBy _by;
    private readonly ScanCounters _metrics;
    private readonly Work _work;

    // The sorted rows' columns: the key's, the order's when there is one, the place, then the rows' own when they are carried.
    private readonly VortexSchema _schema;
    private readonly DType _dtype;
    private readonly DType _placeType;
    private readonly SortKey[] _order;
    private readonly FieldExpr? _orderColumn;
    private readonly int _place;

    // Whether the source tells no row's place: they are numbered as they come, on one lane.
    private readonly bool _isNumbered;

    // Whether the rows go through the sort whole, rather than being read at their places after it.
    private readonly bool _isWhole;

    private FirstRows(ScanSource source, ScanSpec spec, ProjectionQuery query, RowsBy by, Work work)
    {
        ProjectedColumn[] columns = query.Columns;
        _source = source;
        _elements = query.Elements;
        _spec = spec;
        _columns = columns;
        _by = by;
        _metrics = query.Counters;
        _work = work;
        _isNumbered = source.Tasks is null || spec.Take is not null;
        _orderColumn = spec.OrderPath is { } path ? new ColumnFieldExpr(path) : null;
        _isWhole = _isNumbered || Array.TrueForAll(columns, column => column is ReadColumn read && IsSorted(read.Field));

        // Names no column of the rows has.
        string mark = "_";
        foreach (ProjectedColumn column in columns)
        {
            mark = mark.Length > column.Name.Length ? mark : column.Name + "_";
        }

        List<VortexField> fields = [];
        List<SortKey> order = [];
        foreach (ColumnSym key in by.Keys)
        {
            order.Add(new SortKey(new ColumnFieldExpr($"{mark}{fields.Count}"), key.Type, Descending: false));
            fields.Add(new VortexField($"{mark}{fields.Count}", key.Type));
        }

        if (_orderColumn is not null)
        {
            VortexType type = TopRows.TypeOf(source, spec.OrderPath!);
            order.Add(new SortKey(new ColumnFieldExpr($"{mark}{fields.Count}"), type, spec.Descending));
            fields.Add(new VortexField($"{mark}{fields.Count}", type));
        }

        _place = fields.Count;
        order.Add(new SortKey(new ColumnFieldExpr($"{mark}{fields.Count}"), VortexType.Int64, Descending: false));
        fields.Add(new VortexField($"{mark}{fields.Count}", VortexType.Int64));
        foreach (ProjectedColumn column in _isWhole ? columns : [])
        {
            fields.Add(new VortexField(column.Name, column.Type));
        }

        DTypeArena types = new DTypeArena();
        _schema = VortexSchema.Create([.. fields]);
        _dtype = VortexTypes.ToDType(_schema, types);
        _placeType = VortexTypes.ToDType(VortexType.Int64, types);
        _order = [.. order];

        bool IsSorted(FieldExpr field) =>
            string.Equals(field.Path, spec.OrderPath, StringComparison.Ordinal)
            || Array.Exists(by.Keys, key => string.Equals(key.Field.Key, field.Key, StringComparison.Ordinal));
    }

    /// <summary>
    /// The rows <paramref name="spec"/> keeps of <paramref name="source"/> that are among the first of their value of
    /// <paramref name="by"/>'s key, in the order it asks, the source's own without one: each the columns of <paramref name="query"/>.
    /// </summary>
    internal static async IAsyncEnumerable<RecordBatch> BatchesAsync(
        ScanSource source, ScanSpec spec, ProjectionQuery query, RowsBy by, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using WorkLease lease = new WorkLease(spec.Work, source.Session);
        FirstRows rows = new FirstRows(source, spec.Under(lease.Work), query, by, lease.Work);
        ExternalSort first = rows.NewSort();
        await using (first.ConfigureAwait(false))
        {
            await rows.GatherAsync(first, cancellationToken).ConfigureAwait(false);
            await foreach (RecordBatch batch in (rows._isWhole ? rows.CarriedAsync(first, cancellationToken) : rows.ReadAsync(first, cancellationToken)).ConfigureAwait(false))
            {
                using Work.Visit away = spec.Work is null ? lease.Work.AtCaller() : default;
                yield return batch;
            }
        }
    }

    private ExternalSort NewSort() => new ExternalSort(_source.Session, _schema, _order, Numbers.Upto(_schema.Count).ToArray(), _work, GroupBatches.Rows);

    /// <summary>Puts into <paramref name="into"/> the first rows of each value, with some others, from every lane.</summary>
    private async ValueTask GatherAsync(ExternalSort into, CancellationToken cancellationToken)
    {
        FieldMaskBuilder mask = new FieldMaskBuilder();
        Array.ForEach(_by.Keys, key => mask.Include(key.FieldPath));
        if (_orderColumn is not null)
        {
            mask.Include(ToolPaths.Resolve(_source.Schema, _spec.OrderPath!));
        }

        if (_isWhole)
        {
            Array.ForEach(_elements, element => mask.Include(element.Source.FieldPath));
        }

        ScanSpec pass = _spec with
        {
            Projection = mask.Build(),
            OrderPath = null,
            Descending = false,
            VariantKeys = null,
            PositionsUnread = false,
            KeepEncodings = false,
            SinkDecodes = false,
            Answering = null,
            Options = _spec.Options with { Compact = _isNumbered },
        };
        int degree = _isNumbered ? 1 : _source.Session.DegreeOf(pass.Options.DegreeOfParallelism);
        RowRange[] parts = degree == 1 ? [] : await AggregationPartials.RowPartsAsync(_source, pass, degree, cancellationToken).ConfigureAwait(false);
        if (parts.Length <= 1)
        {
            await GatherAsync(into, pass, cancellationToken).ConfigureAwait(false);
            return;
        }

        using SemaphoreSlim gate = new SemaphoreSlim(1, 1);
        await Lanes.ForAsync(
            _source.Session.Lanes, parts.Length, degree,
            async (part, token) =>
            {
                ExternalSort own = NewSort();
                await using (own.ConfigureAwait(false))
                {
                    await GatherAsync(own, pass with { Rows = parts[part] }, token).ConfigureAwait(false);
                    await foreach (RecordBatch batch in FirstsAsync(own, token).ConfigureAwait(false))
                    {
                        await HeldLane.AwaitAsync(new ValueTask(gate.WaitAsync(token))).ConfigureAwait(false);
                        try
                        {
                            await into.AddAsync(batch, token).ConfigureAwait(false);
                        }
                        finally
                        {
                            gate.Release();
                        }
                    }
                }
            },
            cancellationToken,
            _work).ConfigureAwait(false);
    }

    /// <summary>Puts into <paramref name="into"/> the rows <paramref name="pass"/> keeps, cut down to the first of each value as often as they double.</summary>
    private async ValueTask GatherAsync(ExternalSort into, ScanSpec pass, CancellationToken cancellationToken)
    {
        ScratchBlock<int> chosen = default;
        int[] nodes = new int[_schema.Count];
        long numbered = 0;
        int most = LeastSlack;
        try
        {
            await foreach (RecordBatch batch in _source.Rows.BatchesAsync(pass, _metrics).WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                int rows = batch.SelectedRows;
                if (rows == 0)
                {
                    continue;
                }

                await into.AddAsync(batch.Arena, Sorted(batch, _isNumbered ? numbered : batch.StartRow, nodes, ref chosen), cancellationToken).ConfigureAwait(false);
                numbered += rows;
                if (into.Gathered >= most)
                {
                    await into.TrimByAsync(_by.Count, _by.Keys.Length, cancellationToken).ConfigureAwait(false);
                    most = (int)Math.Min(int.MaxValue / 2, LeastSlack + (2L * into.Gathered));
                }
            }
        }
        finally
        {
            Scratch.Return(ref chosen);
        }
    }

    /// <summary>The rows <paramref name="batch"/> keeps, the first of all of its own at <paramref name="start"/>, as the sort takes them: a node of its arena.</summary>
    private int Sorted(RecordBatch batch, long start, int[] nodes, ref ScratchBlock<int> chosen)
    {
        CanonicalArena arena = batch.Arena;
        int root = batch.RootIndex;
        int all = batch.RowCount;
        int rows = batch.SelectedRows;
        Scratch.Grow(ref chosen, rows);
        Span<int> kept = chosen.AsSpan(0, rows);
        bool isAll = batch.SelectionWords.IsEmpty;
        int count = 0;
        foreach (int row in isAll ? default : new Selection(batch.SelectionWords, all, rows))
        {
            kept[count++] = row;
        }

        for (int k = 0; k < _by.Keys.Length; k++)
        {
            nodes[k] = Kept(arena, FilterEvaluator.Resolve(arena, root, _by.Keys[k].Field, all), kept, isAll);
        }

        if (_orderColumn is not null)
        {
            nodes[_place - 1] = Kept(arena, FilterEvaluator.Resolve(arena, root, _orderColumn, all), kept, isAll);
        }

        VortexBuffer buffer = arena.AllocateUninitialized(rows * sizeof(long), sizeof(long), out Span<byte> bytes);
        Span<long> places = MemoryMarshal.Cast<byte, long>(bytes);
        for (int i = 0; i < places.Length; i++)
        {
            places[i] = start + (isAll ? i : kept[i]);
        }

        nodes[_place] = arena.AddPrimitive(_placeType, rows, Validity.NonNullable, PType.I64, buffer);
        for (int c = 0; _isWhole && c < _columns.Length; c++)
        {
            nodes[_place + 1 + c] = Kept(arena, _columns[c].Node(arena, root, all, _source.Session), kept, isAll);
        }

        return arena.AddStruct(_dtype, rows, Validity.NonNullable, nodes);

        static int Kept(CanonicalArena arena, int node, ReadOnlySpan<int> rows, bool isAll) => isAll ? node : CanonicalFilter.Apply(arena, node, rows);
    }

    /// <summary>The rows of <paramref name="sort"/> that are among the first of their value, value after value.</summary>
    private async IAsyncEnumerable<RecordBatch> FirstsAsync(ExternalSort sort, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using FirstsOfRuns firsts = new FirstsOfRuns(_source.Session, _dtype, _order[.._by.Keys.Length], _by.Count);
        IAsyncEnumerator<RecordBatch> sorted = sort.SortedAsync(cancellationToken);
        await using (sorted.ConfigureAwait(false))
        {
            while (await sorted.MoveNextAsync().ConfigureAwait(false))
            {
                if (firsts.Of(sorted.Current) is { } kept)
                {
                    yield return kept;
                }
            }
        }
    }

    /// <summary>The rows kept of <paramref name="firsts"/>, which it holds whole, in the scan's order.</summary>
    private async IAsyncEnumerable<RecordBatch> CarriedAsync(ExternalSort firsts, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // The order's column and the place, or the place alone.
        ExternalSort ordered = new ExternalSort(
            _source.Session, _schema, _order[_by.Keys.Length..], Numbers.Upto(_schema.Count)[(_place + 1)..].ToArray(), _work, GroupBatches.Rows);
        await using (ordered.ConfigureAwait(false))
        {
            await foreach (RecordBatch batch in FirstsAsync(firsts, cancellationToken).ConfigureAwait(false))
            {
                await ordered.AddAsync(batch, cancellationToken).ConfigureAwait(false);
            }

            IAsyncEnumerator<RecordBatch> sorted = ordered.SortedAsync(cancellationToken);
            await using (sorted.ConfigureAwait(false))
            {
                while (await sorted.MoveNextAsync().ConfigureAwait(false))
                {
                    yield return sorted.Current;
                }
            }
        }
    }

    /// <summary>The rows kept of <paramref name="firsts"/>, read at their places, in the scan's order.</summary>
    private async IAsyncEnumerable<RecordBatch> ReadAsync(ExternalSort firsts, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ExternalSort places = new ExternalSort(_source.Session, _schema, [_order[^1]], delivered: [_place], _work, GroupBatches.Rows);
        await using (places.ConfigureAwait(false))
        {
            await foreach (RecordBatch batch in FirstsAsync(firsts, cancellationToken).ConfigureAwait(false))
            {
                await places.AddAsync(batch, cancellationToken).ConfigureAwait(false);
            }

            await foreach (RecordBatch batch in TopRows.SortedAsync(_source, _spec, _columns, AtPlacesAsync(places, cancellationToken), _metrics, cancellationToken).ConfigureAwait(false))
            {
                yield return batch;
            }
        }
    }

    /// <summary>The places <paramref name="places"/> sorted, some at a time.</summary>
    private static async IAsyncEnumerable<ReadOnlyMemory<long>> AtPlacesAsync(ExternalSort places, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        long[] some = new long[PlacesAtOnce];
        int count = 0;
        IAsyncEnumerator<RecordBatch> sorted = places.SortedAsync(cancellationToken);
        await using (sorted.ConfigureAwait(false))
        {
            while (await sorted.MoveNextAsync().ConfigureAwait(false))
            {
                for (int from = 0; from < sorted.Current.RowCount;)
                {
                    int taken = Math.Min(some.Length - count, sorted.Current.RowCount - from);
                    Places(sorted.Current).Slice(from, taken).CopyTo(some.AsSpan(count));
                    from += taken;
                    count += taken;
                    if (count == some.Length)
                    {
                        yield return some;
                        count = 0;
                    }
                }
            }
        }

        if (count > 0)
        {
            yield return some.AsMemory(0, count);
        }

        static ReadOnlySpan<long> Places(RecordBatch batch) => batch.Arena.GetNode(batch.Arena.GetNode(batch.RootIndex).GetFieldIndex(0)).Values.Cast<long>();
    }

    /// <summary>Cuts sorted batches down to the first rows of each run of a key, one that goes on from a batch to the next among them.</summary>
    private sealed class FirstsOfRuns(VortexSession session, DType dtype, SortKey[] keys, int most) : IDisposable
    {
        private readonly ColumnOrder[] _chain = new ColumnOrder[keys.Length];
        private readonly ColumnOrder?[] _last = new ColumnOrder?[keys.Length];
        private readonly CanonicalArena _lastArena = new CanonicalArena(8, MemoryAccount.Kept);
        private StructStore? _lastRow;
        private RecordBatch? _current;
        private ScratchBlock<int> _rows;

        // The rows met of the run the last batch ended in.
        private long _met;

        /// <summary>The rows kept of <paramref name="batch"/>, in its arena; null for none.</summary>
        internal RecordBatch? Of(RecordBatch batch)
        {
            CanonicalArena arena = batch.Arena;
            int rows = batch.RowCount;
            Scratch.Grow(ref _rows, rows);
            for (int k = 0; k < keys.Length; k++)
            {
                _chain[k] = ColumnOrder.For(arena, FilterEvaluator.Resolve(arena, batch.RootIndex, keys[k].Field, rows), keys[k].Type, keys[k].Descending);
            }

            int kept = 0;
            for (int row = 0; row < rows; row++)
            {
                _met = IsSame(row) ? _met + 1 : 1;
                _rows[kept] = row;
                kept += _met <= most ? 1 : 0;
            }

            Remember(arena, batch.RootIndex, rows - 1);
            Array.ForEach(_chain, static order => order.Release());
            if (kept == 0)
            {
                return null;
            }

            _current?.Dispose();
            _current = RecordBatch.Over(arena, kept == rows ? batch.RootIndex : CanonicalFilter.Apply(arena, batch.RootIndex, _rows.AsSpan(0, kept)), 0, _current);
            return _current;
        }

        /// <summary>Whether <paramref name="row"/> has the key of the row before it.</summary>
        private bool IsSame(int row)
        {
            for (int k = 0; k < _chain.Length; k++)
            {
                if (row > 0 ? _chain[k].Compare(row - 1, row) != 0 : _last[k] is not { } last || _chain[k].CompareAcross(row, last, 0) != 0)
                {
                    return false;
                }
            }

            return true;
        }

        private void Remember(CanonicalArena arena, int root, int row)
        {
            Forget();
            _lastRow ??= (StructStore)ColumnStores.Create(dtype, MemoryAccount.Kept, session.Options.Extensions);
            _lastRow.Truncate(0);
            StoreRows.Append(_lastRow, arena, CanonicalFilter.Apply(arena, root, [row]), validated: true);
            int last = _lastRow.Build(_lastArena, 1);
            for (int k = 0; k < keys.Length; k++)
            {
                _last[k] = ColumnOrder.For(_lastArena, FilterEvaluator.Resolve(_lastArena, last, keys[k].Field, 1), keys[k].Type, keys[k].Descending);
            }
        }

        private void Forget()
        {
            Array.ForEach(_last, static order => order?.Release());
            Array.Clear(_last);
            _lastArena.ResetKeepingBlocks();
        }

        public void Dispose()
        {
            _current?.Dispose();
            Forget();
            _lastArena.Reset();
            _lastRow?.Release();
            Scratch.Return(ref _rows);
        }
    }
}
