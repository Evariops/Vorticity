using System;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Vorticity.Arrays;
using Vorticity.Arrays.Decoders.Canonical;
using Vorticity.Buffers;
using Vorticity.Types;
using Vorticity.Types.Numerics;

namespace Vorticity.Writing;

/// <summary>
/// A column's distinct values over one chunk, with a code per row in order of first appearance,
/// built as rows arrive. The table owns its keys and never references a row of the batch, because a
/// chunk straddles batches and the previous batch's arena is recycled as soon as the next one is
/// decoded; a chunk's tail carried into the next chunk is re-probed into a fresh table.
/// </summary>
internal sealed class DistinctTable
{
    private const int InitialCapacity = 64;

    /// <summary>The slots a table of few values gives each, up to <see cref="SparseCapacity"/>.</summary>
    private const int SparseSpread = 64;

    /// <summary>The most slots a table of few values is spread over; past it, the load alone sizes the table.</summary>
    private const int SparseCapacity = 4096;

    /// <summary>The most values a table of four- or eight-byte values holds for its rows to be compared with each of them at once.</summary>
    private const int FewValues = 32;

    /// <summary>
    /// Entries beyond which the chunk refuses its dictionary candidate rather than keep growing.
    /// This is a bound on memory, not a pricing rule; pricing is the chooser's.
    /// </summary>
    private const int MaxEntries = 1 << 20;

    /// <summary>A view is sixteen bytes: length, then twelve of value inline or a buffer and an offset.</summary>
    private const int ViewSize = 16;

    private enum Shape : byte
    {
        Bits,

        /// <summary>One, two, four or eight bytes: the key is the value's bits, zero-extended.</summary>
        Fixed,

        /// <summary>A key that does not fit a slot, whatever its dtype: it lives in the heap.</summary>
        Bytes,
    }

    private readonly Shape _shape;
    private readonly CanonicalKind _kind;

    /// <summary>Bytes per value for a fixed-width column, 0 for a view column.</summary>
    private readonly int _width;

    // `_slotCode` holds code + 1 so that zero means empty. The capacity is `_mask + 1`. The slots'
    // offsets and lengths, the codes' offsets and lengths and the heap are a byte kind's only.
    private Block<int> _slotCode;
    private Block<ulong> _slotKey;
    private Block<int> _slotOffset;
    private Block<int> _slotLength;
    private int _mask;

    private Block<byte> _heap;
    private int _heapUsed;

    // Per code, in code order: the row of first occurrence and the key itself -- the word for a
    // fixed-width kind, the heap span for a byte kind.
    private Block<int> _firstRows;
    private Block<ulong> _codeKey;
    private Block<int> _codeOffset;
    private Block<int> _codeLength;

    private Block<int> _codes;
    private int _rows;
    private int _distinct;
    private int _nullCode = -1;
    private bool _abandoned;
    private long _namedData;

    /// <summary>What the previous chunk needed, so the next one is rented at that size in one go.</summary>
    private int _lastDistinct;
    private int _lastRows;
    private int _lastHeap;

    private DistinctTable(Shape shape, CanonicalKind kind, int width)
    {
        _shape = shape;
        _kind = kind;
        _width = width;
        _mask = -1;
    }

    /// <summary>Rows probed since the last <see cref="Reset"/>, i.e. the chunk so far.</summary>
    internal int Rows => _rows;

    /// <summary>Distinct values seen, the null counting as one.</summary>
    internal int Distinct => _distinct;

    /// <summary>For a view column, the bytes of the distinct non-null values.</summary>
    internal long HeapBytes => _heapUsed;

    /// <summary>
    /// For a view column, the bytes the rows probed name past an inline value's, each row's, as
    /// <c>CanonicalArena.NamedDataBytes</c> reads them from the views: summed as the probe reads each view, so that the
    /// writer need not read them again to tell what a reader's batch of the rows weighs.
    /// </summary>
    internal long NamedDataBytes => _namedData;

    /// <summary>
    /// Whether the chunk exceeded <see cref="MaxEntries"/>, after which nothing here is a summary.
    /// </summary>
    internal bool Abandoned => _abandoned;

    /// <summary>One code per probed row, in row order.</summary>
    internal ReadOnlySpan<int> Codes => _codes.AsSpan(0, _rows);

    /// <summary>Per code, the chunk-relative row where it first occurred.</summary>
    internal ReadOnlySpan<int> FirstRows => _firstRows.AsSpan(0, _distinct);

    /// <summary>The code the null took, or -1 while no null was probed: a format that gives a null no code leaves it out.</summary>
    internal int NullCode => _nullCode;

    /// <summary>
    /// A table for the column <paramref name="node"/> is an instance of, or <see langword="null"/>
    /// for a kind that has no row equality and is offered no dictionary.
    /// </summary>
    internal static DistinctTable? For(CanonicalNode node) => node.Kind switch
    {
        // No table below three bytes of width, by arithmetic rather than policy: a column of `w`
        // bytes has at most 2^(8w) distinct values, so its codes are `w` bytes wide too and the
        // entries and framing come on top. Such a dictionary can never be smaller than the column.
        CanonicalKind.Bool => null,
        CanonicalKind.Primitive => node.PType.ByteWidth() <= 2
            ? null
            : new DistinctTable(Shape.Fixed, node.Kind, node.PType.ByteWidth()),

        // The next batch of the same column may be an ordinary primitive, or views, so a constant batch
        // feeds the primitive table, or the views', rather than getting a table of its own.
        CanonicalKind.Constant when node.DType.Kind is DTypeKind.Utf8 or DTypeKind.Binary =>
            new DistinctTable(Shape.Bytes, CanonicalKind.VarBinView, 0),
        CanonicalKind.Constant when node.DType.Kind != DTypeKind.Primitive => null,
        CanonicalKind.Constant => node.DType.PType.ByteWidth() <= 2
            ? null
            : new DistinctTable(Shape.Fixed, CanonicalKind.Primitive, node.DType.PType.ByteWidth()),
        CanonicalKind.Decimal => DecimalStorage.ByteWidth(node.Storage) is int w && w <= 8
            ? (w <= 2 ? null : new DistinctTable(Shape.Fixed, node.Kind, w))
            : new DistinctTable(Shape.Bytes, node.Kind, w),
        CanonicalKind.VarBinView => new DistinctTable(Shape.Bytes, node.Kind, 0),
        _ => null,
    };

    /// <summary>
    /// Whether a column of this kind gets a table at all, so that the writer can count a chunk the
    /// table failed to serve.
    /// </summary>
    internal static bool Serves(CanonicalKind kind) => kind is CanonicalKind.Bool
        or CanonicalKind.Primitive or CanonicalKind.Constant or CanonicalKind.Decimal
        or CanonicalKind.VarBinView;

    /// <summary>
    /// Rents the chunk's buffers on its first probe, sized by the previous chunk's needs. Buffers
    /// are rented per chunk and returned at reset rather than held per column, so that a thousand
    /// columns share one pool.
    /// </summary>
    private void Open(int rows)
    {
        int entries = Math.Max(
            InitialCapacity, (int)BitOperations.RoundUpToPowerOf2((uint)((_lastDistinct * 2) + 1)));
        int capacity = Math.Max(entries, Sparse(_lastDistinct));
        _slotCode = Blocks.RentCleared<int>(capacity);
        _slotKey = Blocks.Rent<ulong>(capacity);
        _mask = capacity - 1;
        if (_shape == Shape.Bytes)
        {
            _slotOffset = Blocks.Rent<int>(capacity);
            _slotLength = Blocks.Rent<int>(capacity);
            _codeOffset = Blocks.Rent<int>(entries);
            _codeLength = Blocks.Rent<int>(entries);
            _heap = Blocks.Rent<byte>(Math.Max(1024, _lastHeap));
        }

        _firstRows = Blocks.Rent<int>(entries);
        _codeKey = Blocks.Rent<ulong>(entries);
        _codes = Blocks.Rent<int>(Math.Max(Math.Max(256, rows), _lastRows));
    }

    /// <summary>Forgets the chunk: every block back to the pool, its size kept for the next one.</summary>
    internal void Reset()
    {
        _lastDistinct = _distinct;
        _lastRows = _rows;
        _lastHeap = _heapUsed;

        Blocks.Return(_slotCode);
        Blocks.Return(_slotKey);
        Blocks.Return(_firstRows);
        Blocks.Return(_codeKey);
        Blocks.Return(_codes);
        Blocks.Return(_slotOffset);
        Blocks.Return(_slotLength);
        Blocks.Return(_codeOffset);
        Blocks.Return(_codeLength);
        Blocks.Return(_heap);
        _slotCode = default;
        _slotKey = default;
        _slotOffset = default;
        _slotLength = default;
        _codeOffset = default;
        _codeLength = default;
        _heap = default;
        _firstRows = default;
        _codeKey = default;
        _codes = default;
        _mask = -1;
        _rows = 0;
        _distinct = 0;
        _nullCode = -1;
        _heapUsed = 0;
        _abandoned = false;
        _namedData = 0;
    }

    /// <summary>
    /// Probes rows <c>[start, start + count)</c> of <paramref name="node"/>, in order, as the next
    /// rows of the chunk.
    /// </summary>
    internal void Probe(CanonicalArena arena, CanonicalNode node, int start, int count)
    {
        if (_abandoned || count <= 0)
        {
            return;
        }

        bool constant = node.Kind == CanonicalKind.Constant;
        bool text = constant && node.DType.Kind is DTypeKind.Utf8 or DTypeKind.Binary;
        if ((!constant ? node.Kind : text ? CanonicalKind.VarBinView : CanonicalKind.Primitive) != _kind)
        {
            // The schema is the file's and does not change between batches, so a node of another
            // kind is not a state this can be in; abandoning costs a pass rather than a wrong plan.
            _abandoned = true;
            return;
        }

        if (_mask < 0)
        {
            Open(count);
        }
        else if (_mask + 1 < Sparse(_distinct))
        {
            Resize(Sparse(_distinct));
        }

        EnsureCodes((long)_rows + count);
        if (_abandoned)
        {
            return;
        }

        ValidityMask mask = ValidityMask.From(arena, node.Validity);
        if (constant)
        {
            if (text)
            {
                ProbeConstantBytes(node, in mask, start, count);
            }
            else
            {
                ProbeConstant(node, in mask, start, count);
            }

            return;
        }

        switch (_shape)
        {
            case Shape.Bits:
                ProbeBits(node, in mask, start, count);
                return;

            case Shape.Fixed:
                switch (_width)
                {
                    case 1: ProbeFixed<byte>(node, in mask, start, count); return;
                    case 2: ProbeFixed<ushort>(node, in mask, start, count); return;
                    case 4: ProbeFixed<uint>(node, in mask, start, count); return;
                    default: ProbeFixed<ulong>(node, in mask, start, count); return;
                }

            default:
                if (_width == 0)
                {
                    ProbeViews(node, in mask, start, count);
                }
                else
                {
                    ProbeWide(node, in mask, start, count);
                }

                return;
        }
    }

    /// <summary>
    /// The dictionary's values child, laid out in code order straight from what the table owns:
    /// the entries <c>[0, entries)</c> as a canonical column of <paramref name="column"/>'s kind,
    /// with the null entry null. <paramref name="entries"/> is the code count at the chunk's last
    /// block close; codes above it belong to the carried tail. The child's validity has to be
    /// chosen exactly as a filter over the first row of each code would choose it, since the wire
    /// form of the child depends on which of the three forms it takes.
    /// </summary>
    internal int BuildValues(CanonicalArena arena, in CanonicalNode column, int entries)
    {
        Validity validity = ValuesValidity(arena, column.Validity, entries);
        switch (_shape)
        {
            case Shape.Bits:
            {
                int bytes = CanonicalSupport.BitmapByteCount(entries);
                VortexBuffer bits = arena.Allocate(Math.Max(bytes, 1), 1, out Span<byte> destination);
                for (int code = 0; code < entries; code++)
                {
                    if (_codeKey[code] != 0)
                    {
                        CanonicalSupport.SetBit(destination, code);
                    }
                }

                return arena.AddBool(column.DType, entries, validity, bits, 0);
            }

            case Shape.Fixed:
            {
                // Uninitialized because the loop below writes every byte. Only the bitmaps, where a
                // clear bit is a value, are still zeroed.
                VortexBuffer values = arena.AllocateUninitialized(
                    entries * _width, _width, out Span<byte> destination);
                for (int code = 0; code < entries; code++)
                {
                    Span<byte> slot = destination.Slice(code * _width, _width);
                    switch (_width)
                    {
                        case 1: slot[0] = (byte)_codeKey[code]; break;
                        case 2: BinaryPrimitives.WriteUInt16LittleEndian(slot, (ushort)_codeKey[code]); break;
                        case 4: BinaryPrimitives.WriteUInt32LittleEndian(slot, (uint)_codeKey[code]); break;
                        default: BinaryPrimitives.WriteUInt64LittleEndian(slot, _codeKey[code]); break;
                    }
                }

                return column.Kind == CanonicalKind.Decimal
                    ? arena.AddDecimal(
                        column.DType, entries, validity, column.Storage, column.Precision,
                        column.Scale, values)
                    : arena.AddPrimitive(column.DType, entries, validity, column.PType, values);
            }

            default:
            {
                ReadOnlySpan<int> offsets = _codeOffset;
                ReadOnlySpan<int> lengths = _codeLength;
                if (_width > 0)
                {
                    // A wide decimal: the key heap holds each value at its full width. Every slot is
                    // written, copied or cleared for the null entry, so nothing is zeroed up front.
                    VortexBuffer values = arena.AllocateUninitialized(
                        entries * _width, _width, out Span<byte> wide);
                    for (int code = 0; code < entries; code++)
                    {
                        Span<byte> slot = wide.Slice(code * _width, _width);
                        if (lengths[code] == _width)
                        {
                            _heap.AsSpan(offsets[code], _width).CopyTo(slot);
                        }
                        else
                        {
                            slot.Clear();
                        }
                    }

                    return arena.AddDecimal(
                        column.DType, entries, validity, column.Storage, column.Precision,
                        column.Scale, values);
                }

                // Strings: the heap is the data buffer and the views point into it. It is copied
                // into the arena because the key heap is rented and goes back to the pool at reset,
                // which the child has to outlive.
                int heapBytes = 0;
                for (int code = 0; code < entries; code++)
                {
                    heapBytes += lengths[code] > 12 ? lengths[code] : 0;
                }

                // Both buffers uninitialized: the copies write the heap end to end, and every one
                // of a view's bytes is written below, the inline padding explicitly included.
                VortexBuffer heap = VortexBuffer.Empty;
                Span<byte> data = default;
                if (heapBytes > 0)
                {
                    heap = arena.AllocateUninitialized(heapBytes, 1, out data);
                }

                VortexBuffer views = arena.AllocateUninitialized(
                    entries * ViewSize, ViewSize, out Span<byte> viewBytes);
                int written = 0;
                for (int code = 0; code < entries; code++)
                {
                    Span<byte> view = viewBytes.Slice(code * ViewSize, ViewSize);
                    int length = lengths[code];
                    BinaryPrimitives.WriteInt32LittleEndian(view, length);
                    ReadOnlySpan<byte> value = _heap.AsSpan(offsets[code], length);
                    if (length <= 12)
                    {
                        value.CopyTo(view.Slice(4, length));
                        view[(4 + length)..].Clear();
                        continue;
                    }

                    value[..4].CopyTo(view.Slice(4, 4));
                    BinaryPrimitives.WriteInt32LittleEndian(view[8..12], 0);
                    BinaryPrimitives.WriteInt32LittleEndian(view[12..16], written);
                    value.CopyTo(data.Slice(written, length));
                    written += length;
                }

                return heapBytes > 0
                    ? arena.AddVarBinView(column.DType, entries, validity, views, [heap])
                    : arena.AddVarBinView(column.DType, entries, validity, views, default);
            }
        }
    }

    /// <summary>The values child's validity, chosen as a filter over the entries would choose it.</summary>
    private Validity ValuesValidity(CanonicalArena arena, Validity validity, int entries)
    {
        if (validity.Kind != ValidityKind.Bitmap)
        {
            return validity;
        }

        // A null whose first occurrence is in the carried tail has a code at or above `entries`
        // and is not among the chunk's entries at all.
        if (_nullCode < 0 || _nullCode >= entries)
        {
            return Validity.AllValid;
        }

        if (entries == 1)
        {
            return Validity.AllInvalid;
        }

        int bytes = CanonicalSupport.BitmapByteCount(entries);
        VortexBuffer bits = arena.Allocate(Math.Max(bytes, 1), 1, out Span<byte> destination);
        for (int code = 0; code < entries; code++)
        {
            if (code != _nullCode)
            {
                CanonicalSupport.SetBit(destination, code);
            }
        }

        int node = arena.AddBool(
            arena.GetNode(validity.CanonicalNodeIndex).DType, entries, Validity.NonNullable, bits, 0);
        return Validity.Bitmap(node);
    }

    /// <summary>
    /// A constant range: the element is probed once and its code repeated, so the column is never
    /// materialized to be read row by row.
    /// </summary>
    private void ProbeConstant(CanonicalNode node, in ValidityMask mask, int start, int count)
    {
        ReadOnlySpan<byte> element = node.ConstantElement;
        ulong key = _width switch
        {
            1 => element[0],
            2 => BinaryPrimitives.ReadUInt16LittleEndian(element),
            4 => BinaryPrimitives.ReadUInt32LittleEndian(element),
            _ => BinaryPrimitives.ReadUInt64LittleEndian(element),
        };

        if (mask.AllValid)
        {
            InsertFixed(key);
            if (_abandoned)
            {
                return;
            }

            int code = _codes[_rows - 1];
            _codes.AsSpan(_rows, count - 1).Fill(code);
            _rows += count - 1;
            return;
        }

        for (int i = 0; i < count && !_abandoned; i++)
        {
            if (!mask.IsValid(start + i))
            {
                NullRow();
                continue;
            }

            InsertFixed(key);
        }
    }

    /// <summary>
    /// <see cref="ProbeConstant"/> for a text's: one probe, its code for every row that holds it. Hashed as a view of its
    /// length is, inline to twelve bytes and out of line past them, for the rows of the chunk that come as views.
    /// </summary>
    private void ProbeConstantBytes(CanonicalNode node, in ValidityMask mask, int start, int count)
    {
        ReadOnlySpan<byte> element = node.ConstantElement;
        if (element.Length > 12)
        {
            _namedData += (long)element.Length * count;
        }

        int code = -1;
        for (int i = 0; i < count && !_abandoned; i++)
        {
            if (!mask.IsValid(start + i))
            {
                NullRow();
            }
            else if (code >= 0)
            {
                _codes[_rows++] = code;
            }
            else
            {
                InsertElement(element);
                code = _abandoned ? -1 : _codes[_rows - 1];
                if (code >= 0 && mask.AllValid)
                {
                    _codes.AsSpan(_rows, count - i - 1).Fill(code);
                    _rows += count - i - 1;
                    return;
                }
            }
        }
    }

    private void InsertElement(ReadOnlySpan<byte> element)
    {
        if (element.Length > 12)
        {
            InsertBytes(element);
            return;
        }

        Span<byte> view = stackalloc byte[ViewSize];
        view.Clear();
        BinaryPrimitives.WriteInt32LittleEndian(view, element.Length);
        element.CopyTo(view[4..]);
        InsertInline(BinaryPrimitives.ReadUInt64LittleEndian(view), BinaryPrimitives.ReadUInt64LittleEndian(view[8..]), element.Length, element);
    }

    private void ProbeBits(CanonicalNode node, in ValidityMask mask, int start, int count)
    {
        ReadOnlySpan<byte> bits = node.Bits.Span;
        int offset = node.BitOffset + start;
        for (int i = 0; i < count && !_abandoned; i++)
        {
            if (!mask.IsValid(start + i))
            {
                NullRow();
                continue;
            }

            InsertFixed(CanonicalSupport.BitAt(bits, offset + i) ? 1UL : 0UL);
        }
    }

    /// <summary>
    /// The physical width resolved once; the loop reads the bits, whatever they mean. A float
    /// column is keyed by its raw bits, so <c>-0.0</c> and <c>+0.0</c> are two values and every NaN
    /// payload is its own.
    /// </summary>
    private void ProbeFixed<T>(CanonicalNode node, in ValidityMask mask, int start, int count)
        where T : unmanaged, IBinaryInteger<T>, IUnsignedNumber<T>
    {
        ReadOnlySpan<T> values = MemoryMarshal.Cast<byte, T>(node.Values.Span).Slice(start, count);
        if (mask.AllValid)
        {
            ProbeValid(values);
            return;
        }

        if (mask.AllInvalid)
        {
            for (int i = 0; i < count && !_abandoned; i++)
            {
                NullRow();
            }

            return;
        }

        // The valid rows gathered and coded together through the paths of a column without nulls, which skip runs and
        // compare few values at once, their codes then spread back to their rows and the null code to the others: every
        // row of a nullable column went one at a time. Codes are numbered as their values first come, so the rows up to the
        // first null, which numbers the null code, go as before.
        ReadOnlySpan<byte> bits = mask.Bits;
        int offset = mask.BitOffset + start;
        int row = 0;
        if (_nullCode < 0)
        {
            for (; row < count && !_abandoned && CanonicalSupport.BitAt(bits, offset + row); row++)
            {
                InsertFixed(ulong.CreateTruncating(values[row]));
            }

            if (row < count && !_abandoned)
            {
                NullRow();
                row++;
            }
        }

        if (row < count && !_abandoned)
        {
            ProbeGathered(values[row..], bits, offset + row);
        }
    }

    /// <summary>Where the <paramref name="n"/>th set bit of <paramref name="word"/> lies, counted from 0.</summary>
    private static int NthSet(ulong word, int n)
    {
        if (Vorticity.Arrays.Kernels.FastBitDeposits.IsSupported)
        {
            return BitOperations.TrailingZeroCount(System.Runtime.Intrinsics.X86.Bmi2.X64.ParallelBitDeposit(1UL << n, word));
        }

        for (int k = 0; k < n; k++)
        {
            word &= word - 1;
        }

        return BitOperations.TrailingZeroCount(word);
    }

    /// <summary>
    /// Codes <paramref name="values"/>, whose validity starts at bit <paramref name="bit"/> of <paramref name="bits"/>, once the
    /// table has a null code: the valid values gathered and coded at once, their codes spread back to their rows from the
    /// last, the null code to the others.
    /// </summary>
    private void ProbeGathered<T>(ReadOnlySpan<T> values, ReadOnlySpan<byte> bits, int bit)
        where T : unmanaged, IBinaryInteger<T>, IUnsignedNumber<T>
    {
        int rows = values.Length;
        Block<T> gathered = Blocks.Rent<T>(rows);
        try
        {
            // A word of validity at a time, each row written and kept when valid, with no branch.
            Span<T> into = gathered.AsSpan(0, rows);
            int valid = 0;
            for (int r = 0; r < rows; r += 64)
            {
                ulong word = BitWords.Load(bits, bit + r);
                int stop = Math.Min(64, rows - r);
                for (int j = 0; j < stop; j++)
                {
                    into[valid] = values[r + j];
                    valid += (int)((word >> j) & 1);
                }
            }

            int first = _rows;
            int created = _distinct;
            ProbeValid<T>(into[..valid]);
            if (_abandoned)
            {
                return;
            }

            // Spread from the last row back, so that no code is overwritten before it moves: a word of validity at a time.
            Span<int> codes = _codes.AsSpan(first, rows);
            int nullCode = _nullCode;
            int from = valid - 1;
            for (int r = (rows - 1) & ~63; r >= 0; r -= 64)
            {
                ulong word = BitWords.Load(bits, bit + r);
                for (int j = Math.Min(64, rows - r) - 1; j >= 0; j--)
                {
                    bool held = ((word >> j) & 1) != 0;
                    codes[r + j] = held ? codes[Math.Max(from, 0)] : nullCode;
                    from -= held ? 1 : 0;
                }
            }

            // A code this pass made noted its first row as its value's place among the gathered ones; the codes come in the
            // order of those places, so one walk of the validity turns each into its row.
            Span<int> firstRows = _firstRows.AsSpan(0, _distinct);
            int code = created;
            int before = 0;
            for (int r = 0; r < rows && code < firstRows.Length; r += 64)
            {
                ulong word = BitWords.Load(bits, bit + r) & BitWords.Mask(Math.Min(64, rows - r));
                int held = BitOperations.PopCount(word);
                for (; code < firstRows.Length && firstRows[code] - first < before + held; code++)
                {
                    firstRows[code] = first + r + NthSet(word, firstRows[code] - first - before);
                }

                before += held;
            }

            _rows = first + rows;
        }
        finally
        {
            Blocks.Return(gathered);
        }
    }

    /// <summary>The rows of <paramref name="values"/>, all valid: through the compare with few values, then the hash.</summary>
    private void ProbeValid<T>(ReadOnlySpan<T> values)
        where T : unmanaged, IBinaryInteger<T>, IUnsignedNumber<T>
    {
        int i = 0;
        if (Vector256.IsHardwareAccelerated && (typeof(T) == typeof(ulong) || typeof(T) == typeof(uint)))
        {
            // While the table holds few values, every row is compared with each of them at once,
            // a vector of rows at a time; the rows of a vector one of which the table does not
            // hold go through it, which takes the new value.
            int lanes = Vector256<uint>.Count;
            while (i < values.Length && _distinct <= FewValues && !_abandoned)
            {
                i = typeof(T) == typeof(ulong)
                    ? ProbeFew(MemoryMarshal.Cast<T, ulong>(values), i)
                    : ProbeFew(MemoryMarshal.Cast<T, uint>(values), i);
                for (int stop = Math.Min(values.Length, i + lanes); i < stop && !_abandoned; i++)
                {
                    InsertFixed(ulong.CreateTruncating(values[i]));
                }
            }
        }

        if (i < values.Length && !_abandoned)
        {
            ProbeHashed(values, i);
        }
    }

    /// <summary>
    /// Codes the rows of <paramref name="values"/> from <paramref name="i"/> through the hash: a row
    /// whose value is on its slot without leaving the loop, the others through
    /// <see cref="InsertFixed(ulong, ulong)"/>, which finds a value past others or takes a new one.
    /// </summary>
    /// <remarks>
    /// A row equal to the one before takes its code without the hash or the probe, and so does the
    /// run it starts, measured a vector at a time: a sorted column or one of runs is mostly such
    /// rows. The one compare that decides it is all a column without runs pays. The run is measured
    /// before the row that starts it is looked up, so that the hash of the row after the run is taken
    /// first: a probe whose branch was guessed wrong throws away what came after it, never the hash
    /// waiting for it. The slots and the row count stay in locals, which only a row that leaves the
    /// loop changes. A method of its own, which the JIT compiles again from the rows it coded: inside
    /// the probe, a profile taken while the compare with few values coded every row left the loop
    /// compiled as cold code, 3.3 ns a row over 64 values in no order against 2.0.
    /// </remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ProbeHashed<T>(ReadOnlySpan<T> values, int i)
        where T : unmanaged, IBinaryInteger<T>, IUnsignedNumber<T>
    {
        ref int into = ref _codes.GetReference();
        int rows = _rows;
        Block<int> slotCodes = _slotCode;
        Block<ulong> slotKeys = _slotKey;
        int mask = _mask;
        ulong hash = KeyHash.Mix(ulong.CreateTruncating(values[i]));
        while (i < values.Length)
        {
            T value = values[i];
            int run = i + 1 < values.Length && values[i + 1] == value ? RunLength(values[(i + 1)..], value) : 0;
            int next = i + 1 + run;
            ulong nextHash = next < values.Length ? KeyHash.Mix(ulong.CreateTruncating(values[next])) : 0;
            ulong key = ulong.CreateTruncating(value);
            int slot = (int)hash & mask;
            int occupant = Unsafe.Add(ref slotCodes.GetReference(), slot);
            int code;
            if (occupant != 0 && Unsafe.Add(ref slotKeys.GetReference(), slot) == key)
            {
                code = occupant - 1;
                Unsafe.Add(ref into, rows++) = code;
            }
            else
            {
                _rows = rows;
                InsertFixed(key, hash);
                if (_abandoned)
                {
                    return;
                }

                rows = _rows;
                code = Unsafe.Add(ref into, rows - 1);
                slotCodes = _slotCode;
                slotKeys = _slotKey;
                mask = _mask;
            }

            if (run > 0)
            {
                MemoryMarshal.CreateSpan(ref Unsafe.Add(ref into, rows), run).Fill(code);
                rows += run;
            }

            i = next;
            hash = nextHash;
        }

        _rows = rows;
    }

    /// <summary>
    /// Codes the rows of <paramref name="values"/> from <paramref name="i"/> by comparing each with every
    /// value the table holds, at most <see cref="FewValues"/>, eight rows at a time; where it stops: at
    /// the first eight of which the table does not hold one, or before the last rows, fewer than eight.
    /// </summary>
    /// <remarks>
    /// A row starts at all bits set, which no code is, and takes the code of the value it equals:
    /// eight rows cost two compares and two blends a value, where the table's probe is a hash, a
    /// load and a compare a row, and a branch the processor cannot guess when the rows draw few
    /// values in no order.
    /// </remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private int ProbeFew(ReadOnlySpan<ulong> values, int i)
    {
        Span<Vector256<ulong>> keys = stackalloc Vector256<ulong>[FewValues];
        Span<Vector256<ulong>> codes = stackalloc Vector256<ulong>[FewValues];
        int held = 0;
        for (int code = 0; code < _distinct; code++)
        {
            if (code != _nullCode)
            {
                keys[held] = Vector256.Create(_codeKey[code]);
                codes[held++] = Vector256.Create((ulong)code);
            }
        }

        ref ulong first = ref MemoryMarshal.GetReference(values);
        ref int into = ref _codes.GetReference();
        for (; i <= values.Length - 8; i += 8)
        {
            Vector256<ulong> low = Vector256.LoadUnsafe(ref first, (nuint)i);
            Vector256<ulong> high = Vector256.LoadUnsafe(ref first, (nuint)(i + 4));
            Vector256<ulong> lowCodes = Vector256<ulong>.AllBitsSet;
            Vector256<ulong> highCodes = Vector256<ulong>.AllBitsSet;
            for (int k = 0; k < held; k++)
            {
                lowCodes = Vector256.ConditionalSelect(Vector256.Equals(low, keys[k]), codes[k], lowCodes);
                highCodes = Vector256.ConditionalSelect(Vector256.Equals(high, keys[k]), codes[k], highCodes);
            }

            Vector256<int> found = Vector256.Narrow(lowCodes, highCodes).AsInt32();
            if (Vector256.EqualsAny(found, Vector256<int>.AllBitsSet))
            {
                break;
            }

            found.StoreUnsafe(ref into, (nuint)_rows);
            _rows += 8;
        }

        return i;
    }

    /// <summary><see cref="ProbeFew(ReadOnlySpan{ulong}, int)"/> over values of four bytes, a vector of eight a step.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private int ProbeFew(ReadOnlySpan<uint> values, int i)
    {
        Span<Vector256<uint>> keys = stackalloc Vector256<uint>[FewValues];
        Span<Vector256<uint>> codes = stackalloc Vector256<uint>[FewValues];
        int held = 0;
        for (int code = 0; code < _distinct; code++)
        {
            if (code != _nullCode)
            {
                keys[held] = Vector256.Create((uint)_codeKey[code]);
                codes[held++] = Vector256.Create((uint)code);
            }
        }

        ref uint first = ref MemoryMarshal.GetReference(values);
        ref int into = ref _codes.GetReference();
        for (; i <= values.Length - 8; i += 8)
        {
            Vector256<uint> rows = Vector256.LoadUnsafe(ref first, (nuint)i);
            Vector256<uint> found = Vector256<uint>.AllBitsSet;
            for (int k = 0; k < held; k++)
            {
                found = Vector256.ConditionalSelect(Vector256.Equals(rows, keys[k]), codes[k], found);
            }

            if (Vector256.EqualsAny(found, Vector256<uint>.AllBitsSet))
            {
                break;
            }

            found.AsInt32().StoreUnsafe(ref into, (nuint)_rows);
            _rows += 8;
        }

        return i;
    }

    /// <summary>How many of <paramref name="values"/>, from the first, equal <paramref name="value"/>.</summary>
    /// <remarks>A vector of them at a time, the first that differs found by a count of trailing ones.</remarks>
    private static int RunLength<T>(ReadOnlySpan<T> values, T value)
        where T : unmanaged, IBinaryInteger<T>
    {
        ref T first = ref MemoryMarshal.GetReference(values);
        int k = 0;
        if (Vector256.IsHardwareAccelerated && Vector256<T>.IsSupported)
        {
            Vector256<T> repeated = Vector256.Create(value);
            int lanes = Vector256<T>.Count;
            for (; k <= values.Length - lanes; k += lanes)
            {
                uint same = Vector256.Equals(Vector256.LoadUnsafe(ref first, (nuint)k), repeated).ExtractMostSignificantBits();
                if (same != (lanes == 32 ? uint.MaxValue : (1u << lanes) - 1))
                {
                    return k + BitOperations.TrailingZeroCount(~same);
                }
            }
        }
        else if (Vector128.IsHardwareAccelerated && Vector128<T>.IsSupported)
        {
            Vector128<T> repeated = Vector128.Create(value);
            int lanes = Vector128<T>.Count;
            for (; k <= values.Length - lanes; k += lanes)
            {
                uint same = Vector128.Equals(Vector128.LoadUnsafe(ref first, (nuint)k), repeated).ExtractMostSignificantBits();
                if (same != (1u << lanes) - 1)
                {
                    return k + BitOperations.TrailingZeroCount(~same);
                }
            }
        }

        while (k < values.Length && Unsafe.Add(ref first, k) == value)
        {
            k++;
        }

        return k;
    }

    /// <summary>A fixed-width value wider than a word, keyed by its bytes.</summary>
    private void ProbeWide(CanonicalNode node, in ValidityMask mask, int start, int count)
    {
        ReadOnlySpan<byte> values = node.Values.Span;
        for (int i = 0; i < count && !_abandoned; i++)
        {
            if (!mask.IsValid(start + i))
            {
                NullRow();
                continue;
            }

            InsertBytes(values.Slice((start + i) * _width, _width));
        }
    }

    /// <summary>The bits of a recent view's slot.</summary>
    /// <remarks>
    /// Two views in one slot take each other's place row after row, so there are enough slots to
    /// keep a few dozen labels apart, and no more, as each costs the rows whose views never come back.
    /// </remarks>
    private const int RecentBits = 8;

    /// <summary>Recent inline views a probe remembers, with their codes.</summary>
    private const int RecentViews = 1 << RecentBits;

    /// <remarks>
    /// <para>
    /// A string of twelve bytes or fewer is its view, so a row whose sixteen bytes are a recent
    /// row's is that row's value and takes its code, without the hash, the probe or the byte
    /// compare: the few short labels a dictionary column is made of come back row after row. The
    /// recent views are a small direct-mapped table on the stack, kept for one call, and a view
    /// that is not in it -- or whose padding differs from an equal value's -- goes to the table as
    /// before, which is still what decides.
    /// </para>
    /// <para>
    /// The rows whose views are recent are coded by <see cref="Recall"/>, a loop that calls
    /// nothing and writes nothing but their codes, so that what it holds stays in registers. Any
    /// other row -- a null, a miss, an out-of-line value -- stops it and is probed here, with the
    /// row count set from the index before the call that reads it and once at the end, never
    /// incremented through the object row after row.
    /// </para>
    /// </remarks>
    private void ProbeViews(CanonicalNode node, in ValidityMask mask, int start, int count)
    {
        ReadOnlySpan<byte> views = node.Views.Span;
        ViewValues values = new ViewValues(node);
        ReadOnlySpan<ulong> pairs = MemoryMarshal.Cast<byte, ulong>(views).Slice(start * 2, count * 2);
        Span<ulong> recent = stackalloc ulong[RecentViews * 2];
        Span<int> recentCode = stackalloc int[RecentViews];
        recentCode.Fill(-1);
        ReadOnlySpan<byte> bits = mask.AllValid ? default : mask.Bits;
        int first = _rows;
        Span<int> codes = _codes.AsSpan(first, count);
        for (int i = 0; i < count; i++)
        {
            if (!mask.AllInvalid)
            {
                i = Recall(pairs, codes, recent, recentCode, bits, mask.BitOffset + start, i);
                if (i == count)
                {
                    break;
                }
            }

            int row = start + i;
            _rows = first + i;
            if (!mask.IsValid(row))
            {
                // Counted as the views count it, whatever row it is.
                int named = (int)(uint)pairs[i * 2];
                _namedData += named > 12 ? named : 0;
                NullRow();
            }
            else
            {
                ulong low = pairs[i * 2];
                ulong high = pairs[(i * 2) + 1];
                int size = (int)(uint)low;
                _namedData += size > 12 ? size : 0;
                if (size <= 12)
                {
                    InsertInline(low, high, size, views.Slice((row * ViewSize) + 4, size));
                    if (!_abandoned)
                    {
                        int slot = RecentSlot(low, high);
                        recent[slot * 2] = low;
                        recent[(slot * 2) + 1] = high;
                        recentCode[slot] = codes[i];
                    }
                }
                else
                {
                    InsertBytes(values.At(row));
                }
            }

            if (_abandoned)
            {
                return;
            }
        }

        _rows = first + count;
    }

    /// <summary>
    /// Codes the rows from <paramref name="i"/> on whose views are recent, and returns the first
    /// that is not -- null, not recent, or out of line -- or the row count.
    /// </summary>
    /// <remarks>
    /// Only inline views are remembered, and a view's first word holds its size, so a row that
    /// matches a recent view is inline without being asked.
    /// </remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Recall(
        ReadOnlySpan<ulong> pairs, Span<int> codes, ReadOnlySpan<ulong> recent,
        ReadOnlySpan<int> recentCode, ReadOnlySpan<byte> bits, int bitOffset, int i)
    {
        for (; i < codes.Length; i++)
        {
            if (!bits.IsEmpty && !CanonicalSupport.BitAt(bits, bitOffset + i))
            {
                return i;
            }

            ulong low = pairs[i * 2];
            ulong high = pairs[(i * 2) + 1];
            int slot = RecentSlot(low, high);
            int known = recentCode[slot];
            if (known < 0 || recent[slot * 2] != low || recent[(slot * 2) + 1] != high)
            {
                return i;
            }

            codes[i] = known;
        }

        return codes.Length;
    }

    /// <summary>Where a view sits among the recent ones.</summary>
    /// <remarks>
    /// A collision here costs a miss and nothing more, so the slot takes no seed: the top bits of
    /// one multiply of the view's two words folded, which a row pays in <see cref="Recall"/>
    /// before anything else.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int RecentSlot(ulong low, ulong high) =>
        (int)(((low ^ (high * 0x9E3779B97F4A7C15UL)) * 0x9E3779B97F4A7C15UL) >> (64 - RecentBits));

    /// <summary>
    /// The null is a value like any other, with a code of its own, so a nullable dictionary has at
    /// most one null entry and every row still has a code.
    /// </summary>
    private void NullRow()
    {
        if (_nullCode < 0)
        {
            _nullCode = NewCode();
            if (_abandoned)
            {
                return;
            }

            _codeKey[_nullCode] = 0;
            if (_shape == Shape.Bytes)
            {
                _codeOffset[_nullCode] = 0;
                _codeLength[_nullCode] = 0;
            }
        }

        _codes[_rows++] = _nullCode;
    }

    private void InsertFixed(ulong key) => InsertFixed(key, KeyHash.Mix(key));

    /// <param name="key">The value's bits.</param>
    /// <param name="hash">The key's <see cref="KeyHash.Mix"/>, which a loop takes a row ahead.</param>
    private void InsertFixed(ulong key, ulong hash)
    {
        int slot = (int)hash & _mask;
        while (true)
        {
            int occupant = _slotCode[slot];
            if (occupant == 0)
            {
                int code = NewCode();
                if (_abandoned)
                {
                    return;
                }

                _slotCode[slot] = code + 1;
                _slotKey[slot] = key;
                _codeKey[code] = key;
                _codes[_rows++] = code;
                GrowIfLoaded();
                return;
            }

            if (_slotKey[slot] == key)
            {
                _codes[_rows++] = occupant - 1;
                return;
            }

            slot = (slot + 1) & _mask;
        }
    }

    private void InsertBytes(ReadOnlySpan<byte> bytes)
    {
        Block<int> offsets = _slotOffset;
        Block<int> lengths = _slotLength;
        ulong hash = KeyHash.Bytes(bytes);
        int slot = (int)hash & _mask;
        while (true)
        {
            int occupant = _slotCode[slot];
            if (occupant == 0)
            {
                int code = NewCode();
                if (_abandoned)
                {
                    return;
                }

                int offset = Append(bytes);
                if (_abandoned)
                {
                    return;
                }

                _slotCode[slot] = code + 1;
                _slotKey[slot] = hash;
                offsets[slot] = offset;
                lengths[slot] = bytes.Length;
                _codeOffset[code] = offset;
                _codeLength[code] = bytes.Length;
                _codes[_rows++] = code;
                GrowIfLoaded();
                return;
            }

            // Equality is on bytes: the stored hash and the length are cheap rejections in front of
            // the compare, never a substitute for it.
            if (_slotKey[slot] == hash && lengths[slot] == bytes.Length
                && Same(ref _heap[offsets[slot]], ref MemoryMarshal.GetReference(bytes), bytes.Length))
            {
                _codes[_rows++] = occupant - 1;
                return;
            }

            slot = (slot + 1) & _mask;
        }
    }

    /// <summary>
    /// <see cref="InsertBytes"/> for a value of twelve bytes or fewer, which a view always holds
    /// inline: hashed from the view's two words and matched against a stored value by two masked
    /// reads of it, with no call.
    /// </summary>
    /// <remarks>
    /// A value this short is never out of line, and a longer one never inline, so no value hashed
    /// here can equal one <see cref="InsertBytes"/> hashed: the length rejects the pair before any
    /// byte. The heap keeps <see cref="HeapSlack"/> bytes past its last value, so a stored value's
    /// twelve bytes can be read as words whatever its own length.
    /// </remarks>
    private void InsertInline(ulong low, ulong high, int size, ReadOnlySpan<byte> bytes)
    {
        // The payload as two words, the padding past the size masked off: bytes 0 to 7 and 8 to 11.
        ulong headMask = size >= 8 ? ulong.MaxValue : (1UL << (8 * size)) - 1;
        ulong tailMask = size <= 8 ? 0 : (1UL << (8 * (size - 8))) - 1;
        ulong head = ((low >> 32) | (high << 32)) & headMask;
        ulong tail = (high >> 32) & tailMask;
        ulong hash = KeyHash.Pair(head, tail, size);

        Block<int> offsets = _slotOffset;
        Block<int> lengths = _slotLength;
        int slot = (int)hash & _mask;
        while (true)
        {
            int occupant = _slotCode[slot];
            if (occupant == 0)
            {
                int code = NewCode();
                if (_abandoned)
                {
                    return;
                }

                int offset = Append(bytes);
                if (_abandoned)
                {
                    return;
                }

                _slotCode[slot] = code + 1;
                _slotKey[slot] = hash;
                offsets[slot] = offset;
                lengths[slot] = size;
                _codeOffset[code] = offset;
                _codeLength[code] = size;
                _codes[_rows++] = code;
                GrowIfLoaded();
                return;
            }

            if (_slotKey[slot] == hash && lengths[slot] == size)
            {
                ref byte stored = ref _heap[offsets[slot]];
                if ((Unsafe.ReadUnaligned<ulong>(ref stored) & headMask) == head
                    && (Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref stored, 8)) & tailMask) == tail)
                {
                    _codes[_rows++] = occupant - 1;
                    return;
                }
            }

            slot = (slot + 1) & _mask;
        }
    }

    /// <summary>Bytes the heap keeps free past its last value, for <see cref="InsertInline"/>'s reads.</summary>
    private const int HeapSlack = 16;

    /// <summary>Whether <paramref name="length"/> bytes at two places are equal, sixteen at a time and no call.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Same(ref byte a, ref byte b, int length)
    {
        int i = 0;
        for (; i <= length - 16; i += 16)
        {
            if (Vector128.LoadUnsafe(ref a, (nuint)i) != Vector128.LoadUnsafe(ref b, (nuint)i))
            {
                return false;
            }
        }

        if (i < length && length >= 16)
        {
            // The last sixteen bytes, overlapping those already compared.
            return Vector128.LoadUnsafe(ref a, (nuint)(length - 16)) == Vector128.LoadUnsafe(ref b, (nuint)(length - 16));
        }

        for (; i < length; i++)
        {
            if (Unsafe.Add(ref a, i) != Unsafe.Add(ref b, i))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Hands out the next code, recording where it first occurred, or abandons at the cap.</summary>
    private int NewCode()
    {
        if (_distinct >= MaxEntries)
        {
            _abandoned = true;
            return -1;
        }

        int code = _distinct++;
        if (code == _firstRows.Length)
        {
            int grown = _firstRows.Length * 2;
            Blocks.Grow(ref _firstRows, grown);
            Blocks.Grow(ref _codeKey, grown);
            if (_shape == Shape.Bytes)
            {
                Blocks.Grow(ref _codeOffset, grown);
                Blocks.Grow(ref _codeLength, grown);
            }
        }

        _firstRows[code] = _rows;
        return code;
    }

    /// <summary>
    /// The bytes' offset in the heap, the heap doubled as it must; -1, the table abandoned, when it would pass what one
    /// buffer holds: doubled in an int, a heap of a gigabyte went negative, then to zero, and the doubling never ended.
    /// </summary>
    private int Append(ReadOnlySpan<byte> bytes)
    {
        long needed = (long)_heapUsed + bytes.Length + HeapSlack;
        if (needed > _heap.Length)
        {
            if (needed > Array.MaxLength)
            {
                _abandoned = true;
                return -1;
            }

            Blocks.Grow(ref _heap, (int)Math.Min(Math.Max(2L * _heap.Length, needed), Array.MaxLength));
        }

        int offset = _heapUsed;
        bytes.CopyTo(_heap.AsSpan(offset));
        _heapUsed += bytes.Length;
        return offset;
    }

    /// <summary>Room for <paramref name="rows"/> codes, doubled in 64 bits; the table abandoned past what one buffer holds.</summary>
    private void EnsureCodes(long rows)
    {
        if (rows <= _codes.Length)
        {
            return;
        }

        if (rows > Array.MaxLength)
        {
            _abandoned = true;
            return;
        }

        Blocks.Grow(ref _codes, (int)Math.Min(Math.Max(2L * _codes.Length, rows), Array.MaxLength));
    }

    /// <summary>Doubles the slots once the load passes one half.</summary>
    private void GrowIfLoaded()
    {
        int capacity = _mask + 1;
        if (_distinct * 2 > capacity)
        {
            Resize(capacity * 2);
        }
    }

    /// <summary>
    /// The fewest slots for <paramref name="distinct"/> values: spread out while they are few, so
    /// that rows drawing them in no order rarely find another value on their slot, which makes the
    /// compare that finds them a branch the processor cannot guess.
    /// </summary>
    private static int Sparse(int distinct) => distinct == 0
        ? 0
        : distinct >= SparseCapacity / SparseSpread
            ? SparseCapacity
            : (int)BitOperations.RoundUpToPowerOf2((uint)(distinct * SparseSpread));

    /// <summary>
    /// Moves the held values to <paramref name="grown"/> slots, re-inserting from the stored key or
    /// hash rather than from the bytes, which is the point of storing the hash.
    /// </summary>
    private void Resize(int grown)
    {
        int capacity = _mask + 1;
        bool bytes = _shape == Shape.Bytes;
        Block<int> codeBlock = Blocks.RentCleared<int>(grown);
        Block<ulong> keyBlock = Blocks.Rent<ulong>(grown);
        Block<int> offsetBlock = bytes ? Blocks.Rent<int>(grown) : default;
        Block<int> lengthBlock = bytes ? Blocks.Rent<int>(grown) : default;
        Span<int> codes = codeBlock;
        Span<ulong> keys = keyBlock;
        Span<int> offsets = offsetBlock;
        Span<int> lengths = lengthBlock;
        ReadOnlySpan<int> oldCodes = _slotCode.AsSpan(0, capacity);
        ReadOnlySpan<ulong> oldKeys = _slotKey;
        ReadOnlySpan<int> oldOffsets = _slotOffset;
        ReadOnlySpan<int> oldLengths = _slotLength;
        int mask = grown - 1;

        for (int old = 0; old < oldCodes.Length; old++)
        {
            int occupant = oldCodes[old];
            if (occupant == 0)
            {
                continue;
            }

            ulong key = oldKeys[old];
            ulong hash = bytes ? key : KeyHash.Mix(key);
            int slot = (int)hash & mask;
            while (codes[slot] != 0)
            {
                slot = (slot + 1) & mask;
            }

            codes[slot] = occupant;
            keys[slot] = key;
            if (bytes)
            {
                offsets[slot] = oldOffsets[old];
                lengths[slot] = oldLengths[old];
            }
        }

        Blocks.Return(_slotCode);
        Blocks.Return(_slotKey);
        Blocks.Return(_slotOffset);
        Blocks.Return(_slotLength);
        _slotCode = codeBlock;
        _slotKey = keyBlock;
        _slotOffset = offsetBlock;
        _slotLength = lengthBlock;
        _mask = mask;
    }
}
