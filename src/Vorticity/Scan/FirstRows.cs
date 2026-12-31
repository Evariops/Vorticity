using System;
using System.Collections.Generic;
using System.IO.Hashing;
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
/// The first rows of each value of a key: the key, the order and the place of every row are sorted, cut down to the first of each
/// value as they come, and the rows kept are read at their places.
/// </summary>
/// <remarks>
/// <para>
/// The rows go to parts by the hash of their key, <see cref="Parts"/> of them where there are many: a part of a few rows is sorted
/// in a core's cache, whichever lanes gathered it, and the lanes end the parts side by side. One of many values is sorted through
/// pages, as any sort (<see cref="ExternalSort"/>). A key of few values is cut down to a few rows whatever the source holds: each
/// lane does so by itself, which its first rows tell, and gives the parts what it has left.
/// </para>
/// <para>
/// The rows are sorted by the hash of their key, 96 bits under a seed drawn once a process, in place of the key: they have to lie
/// together, and in no order of the keys, where ranking a million texts took half the time. Two values of a billion met in one
/// hash would be one chance in a hundred billion.
/// </para>
/// <para>
/// A source that reads no rows by their places, a query's result, is read once: its rows go through the sort whole.
/// </para>
/// </remarks>
internal sealed class FirstRows
{
    /// <summary>The rows the parts gather together past those they were last cut down to, before they are again.</summary>
    private const int LeastSlack = 1 << 19;

    /// <summary>The rows a lane gathers by itself, before it knows whether its key has few values; or past those it was last cut down to.</summary>
    private const int LaneSlack = 65_536;

    /// <summary>The parts the rows of a source of many are cut in, a power of two.</summary>
    private const int Parts = 128;

    /// <summary>The rows from which there are many.</summary>
    private const int ManyRows = 100_000;

    /// <summary>The rows read at their places at once.</summary>
    private const int PlacesAtOnce = 32_768;

    private readonly ScanSource _source;
    private readonly ScanSpec _spec;
    private readonly IProjectionElement[] _elements;
    private readonly ProjectedColumn[] _columns;
    private readonly RowsBy _by;
    private readonly ScanCounters _metrics;
    private readonly Work _work;

    // The columns the rows are sorted by for their key: the two of its hash, or its own when it has a value nothing hashes.
    private readonly bool _isHashed;
    private readonly int _keyed;

    // The rows of each part, and whose turn it is to add to it.
    private readonly ExternalSort[] _parts;
    private readonly SemaphoreSlim[] _turns;
    private readonly int[] _most;

    // The sorted rows' columns: the key's, the order's when there is one, the place, then the rows' own when they are carried.
    private readonly VortexSchema _schema;
    private readonly DType _dtype;
    private readonly DType _placeType;
    private readonly DType _placeOnly;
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
        _isHashed = Array.TrueForAll(by.Keys, static key => IsHashed(key.Type));
        foreach (VortexType key in _isHashed ? [VortexType.UInt64, VortexType.UInt32] : Array.ConvertAll(by.Keys, static key => key.Type))
        {
            order.Add(new SortKey(new ColumnFieldExpr($"{mark}{fields.Count}"), key, Descending: false));
            fields.Add(new VortexField($"{mark}{fields.Count}", key));
        }

        _keyed = fields.Count;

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
        _placeOnly = VortexTypes.ToDType(VortexSchema.Create([_schema[_place]]), types);
        _order = [.. order];
        _parts = new ExternalSort[_isHashed && source.Statistics?.RowBound is not (>= 0 and < ManyRows) ? Parts : 1];
        _turns = new SemaphoreSlim[_parts.Length];
        _most = new int[_parts.Length];
        for (int part = 0; part < _parts.Length; part++)
        {
            _parts[part] = NewSort();
            _turns[part] = new SemaphoreSlim(1, 1);
            _most[part] = LeastSlack / _parts.Length;
        }

        static bool IsHashed(VortexType key)
        {
            DType type = VortexTypes.ToDType(key, new DTypeArena());
            while (type.Kind == DTypeKind.Extension)
            {
                type = type.StorageType;
            }

            return type.Kind is DTypeKind.Utf8 or DTypeKind.Binary or DTypeKind.Primitive or DTypeKind.Bool;
        }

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
        ExternalSort chosen = await rows.ChooseAsync(cancellationToken).ConfigureAwait(false);
        await using (chosen.ConfigureAwait(false))
        {
            IAsyncEnumerable<RecordBatch> batches = rows._isWhole
                ? SortedAsync(chosen, cancellationToken)
                : TopRows.SortedAsync(source, rows._spec, rows._columns, AtPlacesAsync(chosen, cancellationToken), rows._metrics, cancellationToken);
            await foreach (RecordBatch batch in batches.ConfigureAwait(false))
            {
                using Work.Visit away = spec.Work is null ? lease.Work.AtCaller() : default;
                yield return batch;
            }
        }
    }

    /// <summary>The rows kept, the caller's to dispose of: whole, in the order of the scan, or their places ascending.</summary>
    private async ValueTask<ExternalSort> ChooseAsync(CancellationToken cancellationToken)
    {
        ExternalSort chosen = _isWhole
            ? new ExternalSort(_source.Session, _schema, _order[_keyed..], Numbers.Upto(_schema.Count)[(_place + 1)..].ToArray(), _work, GroupBatches.Rows)
            : new ExternalSort(_source.Session, VortexSchema.Create([_schema[_place]]), [_order[^1]], delivered: [0], _work, GroupBatches.Rows);
        bool isDone = false;
        try
        {
            int degree = _isNumbered ? 1 : _source.Session.DegreeOf(_spec.Options.DegreeOfParallelism);
            await GatherAsync(degree, cancellationToken).ConfigureAwait(false);
            using SemaphoreSlim turn = new SemaphoreSlim(1, 1);
            await Lanes.ForAsync(
                _source.Session.Lanes, _parts.Length, degree,
                async (part, token) =>
                {
                    await foreach (RecordBatch batch in FirstsAsync(_parts[part], token).ConfigureAwait(false))
                    {
                        await HeldLane.AwaitAsync(new ValueTask(turn.WaitAsync(token))).ConfigureAwait(false);
                        try
                        {
                            await chosen.AddAsync(batch.Arena, _isWhole ? batch.RootIndex : PlacesOf(batch), token).ConfigureAwait(false);
                        }
                        finally
                        {
                            turn.Release();
                        }
                    }

                    await _parts[part].DisposeAsync().ConfigureAwait(false);
                },
                cancellationToken,
                _work).ConfigureAwait(false);
            isDone = true;
            return chosen;
        }
        finally
        {
            foreach (ExternalSort part in _parts)
            {
                await part.DisposeAsync().ConfigureAwait(false);
            }

            Array.ForEach(_turns, static turn => turn.Dispose());
            if (!isDone)
            {
                await chosen.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>The places of the rows of <paramref name="batch"/>, a struct of that column alone.</summary>
    private int PlacesOf(RecordBatch batch) =>
        batch.Arena.AddStruct(_placeOnly, batch.RowCount, Validity.NonNullable, [batch.Arena.GetNode(batch.RootIndex).GetFieldIndex(_place)]);

    private static async IAsyncEnumerable<RecordBatch> SortedAsync(ExternalSort sort, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        IAsyncEnumerator<RecordBatch> sorted = sort.SortedAsync(cancellationToken);
        await using (sorted.ConfigureAwait(false))
        {
            while (await sorted.MoveNextAsync().ConfigureAwait(false))
            {
                yield return sorted.Current;
            }
        }
    }

    /// <summary>Puts into the parts the first rows of each value, with some others, from <paramref name="degree"/> lanes.</summary>
    private async ValueTask GatherAsync(int degree, CancellationToken cancellationToken)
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
        RowRange[] ranges = degree == 1 ? [] : await AggregationPartials.RowPartsAsync(_source, pass, degree, cancellationToken).ConfigureAwait(false);
        if (ranges.Length <= 1)
        {
            await GatherAsync(pass, lane: 0, cancellationToken).ConfigureAwait(false);
            return;
        }

        await Lanes.ForAsync(
            _source.Session.Lanes, ranges.Length, degree,
            (range, token) => GatherAsync(pass with { Rows = ranges[range] }, range, token),
            cancellationToken,
            _work).ConfigureAwait(false);
    }

    private ExternalSort NewSort() => new ExternalSort(_source.Session, _schema, _order, Numbers.Upto(_schema.Count).ToArray(), _work, GroupBatches.Rows);

    /// <summary>Puts into the parts the rows <paramref name="pass"/> keeps.</summary>
    private async ValueTask GatherAsync(ScanSpec pass, int lane, CancellationToken cancellationToken)
    {
        Lot lot = new Lot(new int[_schema.Count], new int[_parts.Length], lane * _parts.Length / 16 % _parts.Length);
        long numbered = 0;
        ExternalSort? alone = _parts.Length > 1 ? NewSort() : null;
        int most = LaneSlack;
        try
        {
            await foreach (RecordBatch batch in _source.Rows.BatchesAsync(pass, _metrics).WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                int rows = batch.SelectedRows;
                if (rows == 0)
                {
                    continue;
                }

                int sorted = Sorted(batch, _isNumbered ? numbered : batch.StartRow, lot);
                numbered += rows;
                if (alone is null)
                {
                    await SpreadAsync(batch.Arena, sorted, lot, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                await alone.AddAsync(batch.Arena, sorted, cancellationToken).ConfigureAwait(false);
                int gathered = alone.Gathered;
                if (gathered < most)
                {
                    continue;
                }

                await alone.TrimByAsync(_by.Count, _keyed, cancellationToken).ConfigureAwait(false);
                most = LaneSlack + (2 * alone.Gathered);
                if (alone.Gathered > gathered / FewShare)
                {
                    // Too many values for a lane to hold its own rows of each.
                    await GiveAsync(alone, lot, cancellationToken).ConfigureAwait(false);
                    alone = null;
                }
            }

            if (alone is not null)
            {
                await GiveAsync(alone, lot, cancellationToken).ConfigureAwait(false);
                alone = null;
            }
        }
        finally
        {
            lot.Release();
            if (alone is not null)
            {
                await alone.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>The share of its rows, one in this many, a lane goes on by itself for: a key of few values leaves less.</summary>
    private const int FewShare = 8;

    /// <summary>Gives the parts the rows of <paramref name="alone"/>, a lane's own, which is over.</summary>
    private async ValueTask GiveAsync(ExternalSort alone, Lot lot, CancellationToken cancellationToken)
    {
        await using (alone.ConfigureAwait(false))
        {
            await foreach (RecordBatch batch in SortedAsync(alone, cancellationToken).ConfigureAwait(false))
            {
                await SpreadAsync(batch.Arena, batch.RootIndex, lot, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Adds the rows of <paramref name="root"/> to their parts.</summary>
    private async ValueTask SpreadAsync(CanonicalArena arena, int root, Lot lot, CancellationToken cancellationToken)
    {
        int[] ends = lot.Ends;
        if (ends.Length > 1)
        {
            root = Cut(arena, root, ends, ref lot.Rows);
        }
        else
        {
            ends[0] = arena.RecordRef(root).Length;
        }

        // From a part of its own on, so that the lanes that come together do not all want the first.
        for (int at = 0; at < ends.Length; at++)
        {
            int part = (lot.First + at) % ends.Length;
            int from = part == 0 ? 0 : ends[part - 1];
            if (ends[part] > from)
            {
                await AddAsync(part, arena, root, from, ends[part], cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>What a lane makes its sorted rows with, batch after batch: their columns' nodes, where each part of them ends, and the part it begins with.</summary>
    private sealed class Lot(int[] nodes, int[] ends, int first)
    {
        internal readonly int[] Nodes = nodes;
        internal readonly int[] Ends = ends;
        internal readonly int First = first;
        internal ScratchBlock<int> Rows;

        internal void Release() => Scratch.Return(ref Rows);
    }

    /// <summary>Adds rows to a part, which is cut down to the first of each value as often as they double.</summary>
    private async ValueTask AddAsync(int part, CanonicalArena arena, int root, int from, int end, CancellationToken cancellationToken)
    {
        ExternalSort into = _parts[part];
        await HeldLane.AwaitAsync(new ValueTask(_turns[part].WaitAsync(cancellationToken))).ConfigureAwait(false);
        try
        {
            await into.AddAsync(arena, root, from, end, cancellationToken).ConfigureAwait(false);
            int gathered = into.Gathered;
            if (gathered >= _most[part])
            {
                await into.TrimByAsync(_by.Count, _keyed, cancellationToken).ConfigureAwait(false);

                // Of a key of nearly as many values as rows, hardly any goes: less often then.
                long left = into.Gathered;
                _most[part] = (int)Math.Min(int.MaxValue / 2, (LeastSlack / _parts.Length) + (left * (left > gathered / 4 * 3 ? 4 : 2)));
            }
        }
        finally
        {
            _turns[part].Release();
        }
    }

    /// <summary>The rows of <paramref name="root"/> part after part, by the top bits of their hash, the first column, each part's up to its place in <paramref name="ends"/>.</summary>
    private static int Cut(CanonicalArena arena, int root, int[] ends, ref ScratchBlock<int> chosen)
    {
        ReadOnlySpan<ulong> hash = arena.GetNode(arena.GetNode(root).GetFieldIndex(0)).Values.Cast<ulong>()[..arena.RecordRef(root).Length];
        int shift = 64 - System.Numerics.BitOperations.Log2((uint)ends.Length);
        ends.AsSpan().Clear();
        foreach (ulong word in hash)
        {
            ends[(int)(word >> shift)]++;
        }

        int start = 0;
        foreach (ref int end in ends.AsSpan())
        {
            (end, start) = (start, start + end);
        }

        Scratch.Grow(ref chosen, hash.Length);
        Span<int> order = chosen.AsSpan(0, hash.Length);
        for (int row = 0; row < hash.Length; row++)
        {
            order[ends[(int)(hash[row] >> shift)]++] = row;
        }

        return CanonicalFilter.Apply(arena, root, order);
    }

    /// <summary>The rows <paramref name="batch"/> keeps, the first of all of its own at <paramref name="start"/>, as the sort takes them: a node of its arena.</summary>
    private int Sorted(RecordBatch batch, long start, Lot lot)
    {
        int[] nodes = lot.Nodes;
        CanonicalArena arena = batch.Arena;
        int root = batch.RootIndex;
        int all = batch.RowCount;
        int rows = batch.SelectedRows;
        Scratch.Grow(ref lot.Rows, rows);
        Span<int> kept = lot.Rows.AsSpan(0, rows);
        bool isAll = batch.SelectionWords.IsEmpty;
        int count = 0;
        foreach (int row in isAll ? default : new Selection(batch.SelectionWords, all, rows))
        {
            kept[count++] = row;
        }

        if (_isHashed)
        {
            Hash(arena, root, all, kept, isAll, nodes);
        }

        for (int k = 0; !_isHashed && k < _by.Keys.Length; k++)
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

    /// <summary>The hash of the key of each row kept of <paramref name="root"/>, as the first two of <paramref name="nodes"/>.</summary>
    private void Hash(CanonicalArena arena, int root, int all, ReadOnlySpan<int> kept, bool isAll, int[] nodes)
    {
        int rows = isAll ? all : kept.Length;
        VortexBuffer high = arena.AllocateUninitialized(rows * sizeof(ulong), sizeof(ulong), out Span<byte> highs);
        VortexBuffer low = arena.AllocateUninitialized(rows * sizeof(uint), sizeof(uint), out Span<byte> lows);
        Span<ulong> firsts = MemoryMarshal.Cast<byte, ulong>(highs);
        Span<uint> seconds = MemoryMarshal.Cast<byte, uint>(lows);
        ScratchBlock<ulong> words = default;
        try
        {
            Scratch.Grow(ref words, all);
            Span<ulong> pair = stackalloc ulong[4];
            for (int k = 0; k < _by.Keys.Length; k++)
            {
                ColumnSym key = _by.Keys[k];
                ColumnOrder order = ColumnOrder.For(arena, FilterEvaluator.Resolve(arena, root, key.Field, all), key.Type, descending: false);

                // Two values have the same word when they are equal, whatever their type: a text has none, and is hashed.
                bool isWord = order.TryKeys(words.AsSpan(0, all));
                for (int i = 0; i < rows; i++)
                {
                    int row = isAll ? i : kept[i];
                    UInt128 value = !order.Present(row) ? UInt128.One
                        : isWord ? new UInt128(2, words[row])
                        : XxHash128.HashToUInt128(order.Text(row), s_seed);
                    if (_by.Keys.Length > 1 || isWord)
                    {
                        // With the columns before it.
                        (pair[0], pair[1]) = k == 0 ? (0, 0) : (firsts[i], seconds[i]);
                        (pair[2], pair[3]) = ((ulong)(value >> 64), (ulong)value);
                        value = XxHash128.HashToUInt128(MemoryMarshal.AsBytes(pair), s_seed);
                    }

                    (firsts[i], seconds[i]) = ((ulong)(value >> 64), (uint)value);
                }

                order.Release();
            }
        }
        finally
        {
            Scratch.Return(ref words);
        }

        nodes[0] = arena.AddPrimitive(s_first, rows, Validity.NonNullable, PType.U64, high);
        nodes[1] = arena.AddPrimitive(s_second, rows, Validity.NonNullable, PType.U32, low);
    }

    private static readonly DType s_first = VortexTypes.ToDType(VortexType.UInt64, new DTypeArena());
    private static readonly DType s_second = VortexTypes.ToDType(VortexType.UInt32, new DTypeArena());

    // Drawn once a process: nobody makes values of the same hash on purpose, whose rows would be taken for one value's.
    private static readonly long s_seed = Random.Shared.NextInt64();

    /// <summary>The rows of <paramref name="sort"/> that are among the first of their value, value after value.</summary>
    private async IAsyncEnumerable<RecordBatch> FirstsAsync(ExternalSort sort, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using FirstsOfRuns firsts = new FirstsOfRuns(_source.Session, _dtype, _order[.._keyed], _by.Count);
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
