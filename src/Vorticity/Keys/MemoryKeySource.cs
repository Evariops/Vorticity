using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Aggregating;
using Vorticity.Arrays;
using Vorticity.Arrays.Decoders.Canonical;
using Vorticity.Compute;
using Vorticity.Expressions;
using Vorticity.Types;
using Vorticity.Writing;

namespace Vorticity.Keys;

/// <summary>
/// The entries of a column held in memory: a query's result, which has no zone map nor index to
/// walk. Its non-null values in the cursor's total order, ties by their row -- their place in the
/// result -- so that a positioning is a bisection, a step, or a gallop over a key's entries. They
/// are sorted once, unless the result delivers them in that order already. Those its query's memory
/// does not hold go to the scratch, whence they are walked (<see cref="ScratchKeySource"/>).
/// </summary>
internal abstract class MemoryKeySource : KeySource
{
    private const ulong SignBit = 1UL << 63;

    // What the entries hold of their query's memory budget, given back once the cursor is.
    private readonly QueryMemory _memory;
    private int _at = -1;

    private protected MemoryKeySource(FilterLiteralKind kind, QueryMemory memory)
    {
        KeyKind = kind;
        _memory = memory;
    }

    internal sealed override FilterLiteralKind KeyKind { get; }

    internal sealed override long? EntryCount => Count;

    internal sealed override int Runs => 1;

    internal sealed override bool IsValid => _at >= 0;

    /// <summary>The entries.</summary>
    private protected int Count { get; set; }

    /// <summary>The current entry's position in key order.</summary>
    private protected int At => _at;

    /// <summary>
    /// A source over the values of <paramref name="column"/> in <paramref name="batches"/>, each
    /// entry's row its place among them; the batches are read to their end and disposed.
    /// </summary>
    /// <param name="batches">The result's batches, in the order it delivers them.</param>
    /// <param name="column">The column.</param>
    /// <param name="kind">Its key domain: integers, floats or bytes.</param>
    /// <param name="session">The session whose scratch the entries go to when its memory does not hold them.</param>
    /// <param name="memory">What the entries are reserved under, which the source disposes.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    internal static async ValueTask<KeySource> ReadAsync(
        IAsyncEnumerator<RecordBatch> batches, FieldExpr column, FilterLiteralKind kind, VortexSession session, QueryMemory memory, CancellationToken cancellationToken)
    {
        MemoryKeySource source = kind == FilterLiteralKind.Bytes ? new BytesKeys(memory) : new FixedKeys(kind, memory);
        Aside? aside = null;
        try
        {
            try
            {
                while (await batches.MoveNextAsync().ConfigureAwait(false))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    RecordBatch batch = batches.Current;
                    CanonicalArena arena = batch.Arena;
                    int rows = batch.RowCount;
                    int node = ComparisonKernels.Unwrap(arena, FilterEvaluator.Resolve(arena, batch.RootIndex, column, rows));
                    if (aside is null)
                    {
                        if (await source.TryTakeAsync(source.GrowthFor(arena, node, 0, rows), cancellationToken).ConfigureAwait(false))
                        {
                            source.Add(arena, node, 0, rows, batch.StartRow);
                            continue;
                        }

                        aside = new Aside(session, kind, memory);
                        await aside.TakeAsync(source, cancellationToken).ConfigureAwait(false);
                        source.LetGo();
                    }

                    for (int from = 0, count; from < rows; from += count)
                    {
                        count = source.SliceOf(arena, node, from, rows);
                        memory.HoldOn(source.GrowthFor(arena, node, from, count));
                        source.Add(arena, node, from, count, batch.StartRow);
                        await aside.TakeAsync(source, cancellationToken).ConfigureAwait(false);
                    }
                }
            }
            finally
            {
                await batches.DisposeAsync().ConfigureAwait(false);
            }

            if (aside is null)
            {
                if (source.InOrder())
                {
                    return source;
                }

                if (await source.TryTakeAsync(source.OrderBytes, cancellationToken).ConfigureAwait(false))
                {
                    source.Sort();
                    return source;
                }

                aside = new Aside(session, kind, memory);
                await aside.TakeAsync(source, cancellationToken).ConfigureAwait(false);
            }

            source.LetGo();
            return await aside.WrittenAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (aside is not null)
            {
                await aside.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Reserves <paramref name="bytes"/> more for the entries, which the source holds to its end: in turn when others hold the
    /// memory, and false once nothing else goes on that would give some back.
    /// </summary>
    private async ValueTask<bool> TryTakeAsync(long bytes, CancellationToken cancellationToken)
    {
        if (bytes <= 0)
        {
            return true;
        }

        using MemoryStep step = _memory.Step();
        if (!await step.RoomAsync(bytes, cancellationToken, gives: true).ConfigureAwait(false))
        {
            return false;
        }

        step.Keep();
        _memory.Measure(bytes);
        return true;
    }

    internal sealed override ValueTask<bool> SeekAsync(FilterLiteral key, SeekMode op, CancellationToken cancellationToken)
    {
        if (op == SeekMode.Exact)
        {
            int first = Bound(key, upper: false);
            _at = first < Bound(key, upper: true) ? first : -1;
        }
        else
        {
            _at = op switch
            {
                SeekMode.AtOrAfter => Bound(key, upper: false),
                SeekMode.After => Bound(key, upper: true),
                SeekMode.AtOrBefore => Bound(key, upper: true) - 1,
                _ => Bound(key, upper: false) - 1,
            };
        }

        return PositionedAsync();
    }

    internal sealed override ValueTask<bool> SeekFirstAsync(CancellationToken cancellationToken)
    {
        _at = 0;
        return PositionedAsync();
    }

    internal sealed override ValueTask<bool> SeekLastAsync(CancellationToken cancellationToken)
    {
        _at = Count - 1;
        return PositionedAsync();
    }

    internal sealed override ValueTask<bool> NextAsync(CancellationToken cancellationToken)
    {
        _at++;
        return PositionedAsync();
    }

    internal sealed override ValueTask<bool> PreviousAsync(CancellationToken cancellationToken)
    {
        _at--;
        return PositionedAsync();
    }

    internal sealed override ValueTask<bool> NextKeyAsync(CancellationToken cancellationToken)
    {
        _at = KeyGallop.Past(new Run(this, _at), _at, Count - 1, forward: true);
        return PositionedAsync();
    }

    internal sealed override ValueTask<bool> PreviousKeyAsync(CancellationToken cancellationToken)
    {
        _at = KeyGallop.Past(new Run(this, _at), _at, 0, forward: false);
        return PositionedAsync();
    }

    internal sealed override ValueTask<long> RankAsync(FilterLiteral key, CancellationToken cancellationToken) =>
        new ValueTask<long>(Bound(key, upper: false));

    internal sealed override ValueTask<long> UpperRankAsync(FilterLiteral key, CancellationToken cancellationToken) =>
        new ValueTask<long>(Bound(key, upper: true));

    internal sealed override ValueTask<long> RankOfAsync(KeySource other, bool upper, CancellationToken cancellationToken) =>
        new ValueTask<long>(BoundOf(other, upper));

    internal sealed override ValueTask<bool> SeekRankAsync(long rank, CancellationToken cancellationToken)
    {
        _at = rank >= 0 && rank < Count ? (int)rank : -1;
        return PositionedAsync();
    }

    internal sealed override ValueTask<long> CountAtKeyAsync(CancellationToken cancellationToken)
    {
        int end = KeyGallop.Past(new Run(this, _at), _at, Count - 1, forward: true);
        int before = KeyGallop.Past(new Run(this, _at), _at, 0, forward: false);
        return new ValueTask<long>((end < 0 ? Count : end) - before - 1);
    }

    internal sealed override void Invalidate() => _at = -1;

    public sealed override ValueTask DisposeAsync()
    {
        _memory.Dispose();
        return ValueTask.CompletedTask;
    }

    /// <summary>The bytes of the arrays <see cref="Add"/> replaces to hold <paramref name="count"/> rows of <paramref name="node"/> from <paramref name="from"/> on, reserved before it runs.</summary>
    private protected abstract long GrowthFor(CanonicalArena arena, int node, int from, int count);

    /// <summary>Adds the non-null values of <paramref name="count"/> rows of <paramref name="node"/> from <paramref name="from"/> on, its row 0 being row <paramref name="start"/>.</summary>
    private protected abstract void Add(CanonicalArena arena, int node, int from, int count, long start);

    /// <summary>The rows of <paramref name="node"/> from <paramref name="from"/> on that go to the scratch at a time, one at least: <see cref="SliceRows"/> of them, or <see cref="SliceBytes"/>.</summary>
    private protected abstract int SliceOf(CanonicalArena arena, int node, int from, int rows);

    /// <summary>Writes the entries from position <paramref name="from"/> on, as they arrived, to columns of a key and its row, a slice of them: the first not written.</summary>
    private protected abstract int Write(int from, ColumnStore keys, FixedStore rows);

    /// <summary>Forgets the entries, their arrays kept for others.</summary>
    private protected virtual void Clear() => Count = 0;

    /// <summary>Gives back the arrays of the entries, which are elsewhere.</summary>
    private protected abstract void LetGo();

    /// <summary>Whether the entries arrived in key order.</summary>
    private protected abstract bool InOrder();

    /// <summary>What <see cref="Sort"/> holds beside the entries, reserved before it runs.</summary>
    private protected abstract long OrderBytes { get; }

    /// <summary>Puts the entries in key order, ties by row.</summary>
    private protected abstract void Sort();

    /// <summary>Whether the entries at positions <paramref name="left"/> and <paramref name="right"/> hold one key.</summary>
    private protected abstract bool Same(int left, int right);

    /// <summary>The first position whose key is at or after <paramref name="key"/>, or after it when <paramref name="upper"/>.</summary>
    private protected abstract int Bound(FilterLiteral key, bool upper);

    /// <summary>The same against the key <paramref name="other"/> is on, a byte key read where it lends it.</summary>
    private protected abstract int BoundOf(KeySource other, bool upper);

    /// <summary>
    /// Makes <paramref name="array"/> hold <paramref name="length"/> elements, its content kept: the new
    /// array was reserved (<see cref="GrowthOf"/>), the old one is given back once replaced.
    /// </summary>
    private protected void Grow<T>(ref T[] array, long length)
        where T : unmanaged
    {
        if (array.Length >= length)
        {
            return;
        }

        long old = (long)array.Length * Unsafe.SizeOf<T>();
        Array.Resize(ref array, Grown(array.Length, length));
        _memory.LetGo(old);
    }

    /// <summary>Gives back <paramref name="array"/>, its elements lost.</summary>
    private protected void LetGo<T>(ref T[] array)
        where T : unmanaged
    {
        _memory.LetGo((long)array.Length * Unsafe.SizeOf<T>());
        array = [];
    }

    /// <summary>The bytes of the array that replaces <paramref name="array"/> once it holds <paramref name="length"/> elements; 0 when it holds them already.</summary>
    private protected static long GrowthOf<T>(T[] array, long length)
        where T : unmanaged => array.Length >= length ? 0 : (long)Grown(array.Length, length) * Unsafe.SizeOf<T>();

    private static int Grown(int held, long length) => length > Array.MaxLength
        ? throw new InvalidOperationException("The keys of a result held in memory outgrow the largest array: walk a smaller result.")
        : (int)Math.Min(Math.Max(length, held * 2L), Array.MaxLength);

    private ValueTask<bool> PositionedAsync()
    {
        if ((uint)_at >= (uint)Count)
        {
            _at = -1;
            return new ValueTask<bool>(false);
        }

        return new ValueTask<bool>(true);
    }

    /// <summary>The entries holding the key of one position.</summary>
    private readonly struct Run(MemoryKeySource source, int at) : KeyGallop.IKeyed
    {
        public bool Holds(int index) => source.Same(index, at);
    }

    /// <summary>A key in the order of unsigned integers: an integer's sign bit flipped, a float's bits the way the total order reads them.</summary>
    internal static ulong Encode(FilterLiteral key) => key.Kind switch
    {
        FilterLiteralKind.Signed => (ulong)key.SignedValue ^ SignBit,
        FilterLiteralKind.Unsigned => key.UnsignedValue,
        _ => KeyOrder.Ordered(BitConverter.DoubleToUInt64Bits(key.FloatValue)),
    };

    /// <summary>The key <see cref="Encode"/> gives <paramref name="key"/> for.</summary>
    internal static FilterLiteral Decode(ulong key, FilterLiteralKind kind) => kind switch
    {
        FilterLiteralKind.Signed => FilterLiteral.From((long)(key ^ SignBit)),
        FilterLiteralKind.Unsigned => FilterLiteral.From(key),
        _ => FilterLiteral.From(BitConverter.UInt64BitsToDouble(key ^ ((key >> 63) == 0 ? ulong.MaxValue : SignBit))),
    };

    /// <summary>The rows that go to the scratch at a time at most, and the bytes of their keys past which no other is added to them.</summary>
    private protected const int SliceRows = 1_024;

    /// <inheritdoc cref="SliceRows"/>
    private protected const int SliceBytes = 16 * 1_024;

    /// <summary>The entries on their way to the scratch: a slice at a time to a sort by key, ties in the order they came, then to the pages they are walked in.</summary>
    private sealed class Aside : IAsyncDisposable
    {
        private readonly VortexSession _session;
        private readonly FilterLiteralKind _kind;
        private readonly QueryMemory _memory;
        private readonly ExternalSort _sort;
        private readonly StructStore _store;
        private readonly CanonicalArena _arena;

        internal Aside(VortexSession session, FilterLiteralKind kind, QueryMemory memory)
        {
            _session = session;
            _kind = kind;
            _memory = memory;
            VortexSchema schema = ScratchKeySource.SchemaOf(kind);
            _sort = new ExternalSort(session, schema, [new SortKey(new ColumnFieldExpr(schema[0].Name), schema[0].Type, Descending: false)], [0, 1], memory, SliceRows);
            _store = (StructStore)ColumnStores.Create(VortexTypes.ToDType(schema, new DTypeArena()), memory.Account, session.Options.Extensions);
            _arena = new CanonicalArena(8, memory.Account);
        }

        /// <summary>The entries of <paramref name="source"/>, which forgets them.</summary>
        internal async ValueTask TakeAsync(MemoryKeySource source, CancellationToken cancellationToken)
        {
            for (int from = 0, next; from < source.Count; from = next)
            {
                int root;
                _store.Truncate(0);
                _arena.ResetKeepingBlocks();

                // What gives the memory of the entries back is not refused it.
                using (_memory.Delivers())
                {
                    next = source.Write(from, _store.Children[0].Leaf, (FixedStore)_store.Children[1].Leaf);
                    root = _store.Build(_arena, next - from);
                }

                await _sort.AddAsync(_arena, root, cancellationToken).ConfigureAwait(false);
            }

            source.Clear();
        }

        /// <summary>The entries taken, written in key order to the pages a cursor walks.</summary>
        internal async ValueTask<KeySource> WrittenAsync(CancellationToken cancellationToken)
        {
            LetStoreGo();
            IAsyncEnumerator<RecordBatch> sorted = await _sort.SortedAsync(cancellationToken).ConfigureAwait(false);
            await using (sorted.ConfigureAwait(false))
            {
                return await ScratchKeySource.WriteAsync(sorted, _kind, _session, _memory, cancellationToken).ConfigureAwait(false);
            }
        }

        public ValueTask DisposeAsync()
        {
            LetStoreGo();
            return _sort.DisposeAsync();
        }

        private void LetStoreGo()
        {
            _store.Release();
            _arena.Reset();
        }
    }

    /// <summary>
    /// Integer and float keys: an entry is its key as an unsigned integer in the same order, high,
    /// and its row, low, so that the entries sort as integers, ties by row.
    /// </summary>
    private sealed class FixedKeys(FilterLiteralKind kind, QueryMemory memory) : MemoryKeySource(kind, memory)
    {
        private UInt128[] _entries = [];

        internal override FilterLiteral Key => Decode((ulong)(_entries[At] >> 64), KeyKind);

        internal override ReadOnlySpan<byte> KeyBytes => default;

        internal override long Row => (long)(ulong)_entries[At];

        private protected override long GrowthFor(CanonicalArena arena, int node, int from, int count) => GrowthOf(_entries, (long)Count + count);

        private protected override int SliceOf(CanonicalArena arena, int node, int from, int rows) => Math.Min(SliceRows, rows - from);

        private protected override int Write(int from, ColumnStore keys, FixedStore rows)
        {
            ReadOnlySpan<UInt128> entries = _entries.AsSpan(from, Math.Min(SliceRows, Count - from));
            Span<ulong> values = stackalloc ulong[SliceRows];
            for (int e = 0; e < entries.Length; e++)
            {
                values[e] = (ulong)(entries[e] >> 64);
            }

            ElementWriter.Append(keys, (ReadOnlySpan<ulong>)values[..entries.Length]);
            for (int e = 0; e < entries.Length; e++)
            {
                values[e] = (ulong)entries[e];
            }

            ElementWriter.Append(rows, (ReadOnlySpan<long>)MemoryMarshal.Cast<ulong, long>(values)[..entries.Length]);
            return from + entries.Length;
        }

        private protected override void LetGo() => LetGo(ref _entries);

        private protected override void Add(CanonicalArena arena, int node, int from, int count, long start)
        {
            Grow(ref _entries, (long)Count + count);
            CanonicalNode values = arena.GetNode(node);
            if (values.Kind != CanonicalKind.Primitive)
            {
                for (int row = from; row < from + count; row++)
                {
                    if (LiteralReader.TryRead(arena, node, row, out FilterLiteral key))
                    {
                        _entries[Count++] = Entry(Encode(key), start + row);
                    }
                }

                return;
            }

            ValidityMask valid = ValidityMask.From(arena, values.Validity);
            ReadOnlySpan<byte> bytes = values.Values.Span;
            switch (values.PType)
            {
                case PType.I8:
                    Add<sbyte>(bytes, valid, from, count, start);
                    break;
                case PType.I16:
                    Add<short>(bytes, valid, from, count, start);
                    break;
                case PType.I32:
                    Add<int>(bytes, valid, from, count, start);
                    break;
                case PType.I64:
                    Add<long>(bytes, valid, from, count, start);
                    break;
                case PType.U8:
                    Add<byte>(bytes, valid, from, count, start);
                    break;
                case PType.U16:
                    Add<ushort>(bytes, valid, from, count, start);
                    break;
                case PType.U32:
                    Add<uint>(bytes, valid, from, count, start);
                    break;
                case PType.U64:
                    Add<ulong>(bytes, valid, from, count, start);
                    break;
                case PType.F16:
                    Add<Half>(bytes, valid, from, count, start);
                    break;
                case PType.F32:
                    Add<float>(bytes, valid, from, count, start);
                    break;
                default:
                    Add<double>(bytes, valid, from, count, start);
                    break;
            }
        }

        // Sorted in place.
        private protected override long OrderBytes => 0;

        private protected override bool InOrder()
        {
            ReadOnlySpan<UInt128> entries = _entries.AsSpan(0, Count);
            for (int i = 1; i < entries.Length; i++)
            {
                if (entries[i] < entries[i - 1])
                {
                    return false;
                }
            }

            return true;
        }

        private protected override void Sort() => _entries.AsSpan(0, Count).Sort();

        private protected override bool Same(int left, int right) => (ulong)(_entries[left] >> 64) == (ulong)(_entries[right] >> 64);

        private protected override int Bound(FilterLiteral key, bool upper) => Bound(Encode(key), upper);

        private protected override int BoundOf(KeySource other, bool upper) => Bound(Encode(other.Key), upper);

        private static UInt128 Entry(ulong key, long row) => ((UInt128)key << 64) | (ulong)row;

        /// <summary><see cref="MemoryKeySource.Encode"/> for a value of a primitive column, its type resolved once a batch.</summary>
        private static ulong Encoded<T>(T value)
            where T : INumberBase<T>
        {
            if (typeof(T) == typeof(Half) || typeof(T) == typeof(float) || typeof(T) == typeof(double))
            {
                return KeyOrder.Ordered(BitConverter.DoubleToUInt64Bits(double.CreateTruncating(value)));
            }

            return typeof(T) == typeof(sbyte) || typeof(T) == typeof(short) || typeof(T) == typeof(int) || typeof(T) == typeof(long)
                ? (ulong)long.CreateTruncating(value) ^ SignBit
                : ulong.CreateTruncating(value);
        }

        private void Add<T>(ReadOnlySpan<byte> bytes, ValidityMask valid, int from, int count, long start)
            where T : unmanaged, INumberBase<T>
        {
            ReadOnlySpan<T> values = MemoryMarshal.Cast<byte, T>(bytes);
            for (int row = from; row < from + count; row++)
            {
                if (valid.IsValid(row))
                {
                    _entries[Count++] = Entry(Encoded(values[row]), start + row);
                }
            }
        }

        private int Bound(ulong key, bool upper)
        {
            int low = 0;
            int high = Count;
            while (low < high)
            {
                int middle = (low + high) >>> 1;
                ulong at = (ulong)(_entries[middle] >> 64);
                if (at < key || (upper && at == key))
                {
                    low = middle + 1;
                }
                else
                {
                    high = middle;
                }
            }

            return low;
        }
    }

    /// <summary>
    /// Text and binary keys: their bytes end to end in one buffer, an entry's row by entry, and the
    /// entries' order when they did not arrive in it.
    /// </summary>
    private sealed class BytesKeys(QueryMemory memory) : MemoryKeySource(FilterLiteralKind.Bytes, memory)
    {
        private byte[] _bytes = [];
        private int[] _starts = [0];
        private long[] _rows = [];

        // The entry at each position, ties by entry, which is by row; null when they arrived in key order.
        private int[]? _order;

        internal override FilterLiteral Key => FilterLiteral.From(KeyBytes);

        internal override ReadOnlySpan<byte> KeyBytes => Bytes(Entry(At));

        internal override long Row => _rows[Entry(At)];

        private protected override long GrowthFor(CanonicalArena arena, int node, int from, int count) =>
            GrowthOf(_bytes, _starts[Count] + TextBytes(arena, node, from, count, long.MaxValue, out _))
            + GrowthOf(_starts, Count + count + 1L) + GrowthOf(_rows, (long)Count + count);

        private protected override int SliceOf(CanonicalArena arena, int node, int from, int rows)
        {
            _ = TextBytes(arena, node, from, Math.Min(SliceRows, rows - from), SliceBytes, out int read);
            return read;
        }

        /// <summary>The bytes of <paramref name="count"/> values of <paramref name="node"/> from <paramref name="from"/> on, end to end: of the first <paramref name="read"/>, which pass <paramref name="most"/>.</summary>
        private static long TextBytes(CanonicalArena arena, int node, int from, int count, long most, out int read)
        {
            long bytes = 0;
            CanonicalNode values = arena.GetNode(node);
            bool views = values.Kind == CanonicalKind.VarBinView;
            ValidityMask valid = ValidityMask.From(arena, values.Validity);
            for (read = 0; read < count && bytes < most; read++)
            {
                int row = from + read;
                if (!views)
                {
                    bytes += LiteralReader.TryRead(arena, node, row, out FilterLiteral key) ? key.BytesValue.Length : 0;
                }
                else if (valid.IsValid(row))
                {
                    bytes += LiteralReader.ViewAt(values, row).Length;
                }
            }

            return bytes;
        }

        private protected override int Write(int from, ColumnStore keys, FixedStore rows)
        {
            VarBinStore texts = (VarBinStore)keys;
            int to = from;
            while (to < Count && to - from < SliceRows && _starts[to] - _starts[from] < SliceBytes)
            {
                texts.AppendValidated(Bytes(to++));
            }

            ElementWriter.Append(rows, (ReadOnlySpan<long>)_rows.AsSpan(from, to - from));
            return to;
        }

        private protected override void LetGo()
        {
            LetGo(ref _bytes);
            LetGo(ref _rows);
            LetGo(ref _starts);
            _starts = [0];
        }

        private protected override void Add(CanonicalArena arena, int node, int from, int count, long start)
        {
            Grow(ref _bytes, _starts[Count] + TextBytes(arena, node, from, count, long.MaxValue, out _));
            Grow(ref _starts, Count + count + 1L);
            Grow(ref _rows, (long)Count + count);
            CanonicalNode values = arena.GetNode(node);
            if (values.Kind != CanonicalKind.VarBinView)
            {
                for (int row = from; row < from + count; row++)
                {
                    if (LiteralReader.TryRead(arena, node, row, out FilterLiteral key))
                    {
                        Append(key.BytesValue, start + row);
                    }
                }

                return;
            }

            ValidityMask valid = ValidityMask.From(arena, values.Validity);
            for (int row = from; row < from + count; row++)
            {
                if (valid.IsValid(row))
                {
                    Append(LiteralReader.ViewAt(values, row), start + row);
                }
            }
        }

        // The order is held as long as the keys are.
        private protected override long OrderBytes => (long)Count * sizeof(int);

        private protected override bool InOrder()
        {
            for (int entry = 1; entry < Count; entry++)
            {
                if (Bytes(entry - 1).SequenceCompareTo(Bytes(entry)) > 0)
                {
                    return false;
                }
            }

            return true;
        }

        private protected override void Sort()
        {
            int[] order = new int[Count];
            for (int i = 0; i < order.Length; i++)
            {
                order[i] = i;
            }

            order.AsSpan().Sort(new ByKey(this));
            _order = order;
        }

        private protected override bool Same(int left, int right) => Bytes(Entry(left)).SequenceEqual(Bytes(Entry(right)));

        private protected override int Bound(FilterLiteral key, bool upper) => Bound(key.BytesValue, upper);

        private protected override int BoundOf(KeySource other, bool upper) => Bound(other.KeyBytes, upper);

        private int Entry(int position) => _order is null ? position : _order[position];

        private ReadOnlySpan<byte> Bytes(int entry) => _bytes.AsSpan(_starts[entry], _starts[entry + 1] - _starts[entry]);

        private void Append(ReadOnlySpan<byte> key, long row)
        {
            int used = _starts[Count];
            key.CopyTo(_bytes.AsSpan(used));
            _starts[Count + 1] = used + key.Length;
            _rows[Count] = row;
            Count++;
        }

        private int Bound(ReadOnlySpan<byte> key, bool upper)
        {
            int low = 0;
            int high = Count;
            while (low < high)
            {
                int middle = (low + high) >>> 1;
                int order = Bytes(Entry(middle)).SequenceCompareTo(key);
                if (order < 0 || (upper && order == 0))
                {
                    low = middle + 1;
                }
                else
                {
                    high = middle;
                }
            }

            return low;
        }

        /// <summary>Entries by their bytes, ties by entry.</summary>
        private readonly struct ByKey(BytesKeys keys) : IComparer<int>
        {
            public int Compare(int x, int y)
            {
                int order = keys.Bytes(x).SequenceCompareTo(keys.Bytes(y));
                return order != 0 ? order : x.CompareTo(y);
            }
        }
    }
}
