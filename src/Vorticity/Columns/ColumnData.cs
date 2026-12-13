using System;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Text;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Types;
using Vorticity.Types.Numerics;

namespace Vorticity;

/// <summary>Reads the values of one decoded node, for the accessors of <see cref="Column{T}"/>.</summary>
internal static class ColumnData
{
    private const int ViewSize = 16;
    private const int ValuesAlignment = 64;

    /// <summary>The contiguous value bytes of a primitive or decimal node, 64-byte aligned.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ReadOnlySpan<byte> Values(CanonicalArena arena, int node)
    {
        ref readonly CanonicalRecord record = ref arena.RecordRef(node);
        if (record.Kind is not (CanonicalKind.Primitive or CanonicalKind.Decimal))
        {
            node = EncodedForms.Canonical(arena, node);
            record = ref arena.RecordRef(node);
        }

        ReadOnlySpan<byte> values = record.BufferA.Span;
        return IsAligned(values) ? values : Realign(arena, node);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe bool IsAligned(ReadOnlySpan<byte> values) =>
        ((nuint)Unsafe.AsPointer(ref MemoryMarshal.GetReference(values)) & (ValuesAlignment - 1)) == 0;

    /// <summary>Whether a primitive node's value bytes are read as they lie, as <see cref="Values(CanonicalArena, int)"/> reads them.</summary>
    internal static bool IsDirect(ReadOnlySpan<byte> values) => IsAligned(values);

    /// <summary>
    /// The value of row <paramref name="index"/> of <paramref name="column"/>: from its bytes held where they lie, or through
    /// the node where they are not.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static T At<T, TColumn>(scoped in Column<TColumn> column, int index)
        where T : unmanaged =>
        column.Direct.IsEmpty ? Values<T>(column.Arena, column.Node)[index] : MemoryMarshal.Cast<byte, T>(column.Direct)[index];

    /// <summary>
    /// Whether row <paramref name="index"/> of <paramref name="column"/> holds a value, from the validity held with its
    /// bytes where they are, through the node otherwise.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="index"/> is not a row of the column.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsValidAt<TColumn>(scoped in Column<TColumn> column, int index)
    {
        if (column.Direct.IsEmpty)
        {
            return ArenaWords.IsValid(column.Arena, column.Node, index);
        }

        if ((uint)index >= (uint)column.DirectLength)
        {
            throw new ArgumentOutOfRangeException(nameof(index), index, $"The column has {column.DirectLength} rows.");
        }

        ReadOnlySpan<byte> bits = column.DirectBits;
        int bit = column.DirectBitOffset + index;
        return bits.IsEmpty || ((bits[bit >> 3] >> (bit & 7)) & 1) != 0;
    }

    /// <summary>
    /// Copies a node's values into an aligned block of its arena and repoints the node at it, once:
    /// a buffer read in place from a segment is only as aligned as the file laid the segment out.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ReadOnlySpan<byte> Realign(CanonicalArena arena, int node)
    {
        ReadOnlySpan<byte> source = arena.RecordRef(node).BufferA.Span;
        VortexBuffer copy = arena.AllocateUninitialized(source.Length, ValuesAlignment, out Span<byte> destination);
        source.CopyTo(destination);
        arena.RecordRefMutable(node).BufferA = copy;
        return copy.Span;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ReadOnlySpan<T> Values<T>(CanonicalArena arena, int node)
        where T : struct =>
        MemoryMarshal.Cast<byte, T>(Values(arena, node));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void CheckRow(int index, int length)
    {
        if ((uint)index >= (uint)length)
        {
            ThrowRow(index, length);
        }
    }

    [DoesNotReturn]
    internal static void ThrowRow(int index, int length) =>
        throw new ArgumentOutOfRangeException(nameof(index), index, $"The column has {length} rows.");

    /// <summary>The bytes of row <paramref name="index"/> of a text or binary node; empty for a null.</summary>
    internal static ReadOnlySpan<byte> Bytes(CanonicalArena arena, int node, int index)
    {
        int views = EncodedForms.Canonical(arena, node);
        CanonicalNode record = arena.GetNode(views);
        CheckRow(index, record.Length);
        return ArenaWords.IsValid(arena, views, index) ? ViewValues.At(record, index) : default;
    }

    /// <summary>The byte length of row <paramref name="index"/> of a text or binary node; 0 for a null.</summary>
    internal static int ByteLength(CanonicalArena arena, int node, int index)
    {
        int views = EncodedForms.Canonical(arena, node);
        CanonicalNode record = arena.GetNode(views);
        CheckRow(index, record.Length);
        return ArenaWords.IsValid(arena, views, index)
            ? (int)BinaryPrimitives.ReadUInt32LittleEndian(record.Views.Span.Slice(index * ViewSize, 4))
            : 0;
    }

    internal static string? String(CanonicalArena arena, int node, int index) =>
        ArenaWords.IsValid(arena, node, index) ? Encoding.UTF8.GetString(Bytes(arena, node, index)) : null;

    /// <summary>
    /// The elements of row <paramref name="index"/> of a list node, as a range of its elements child: none for a null row,
    /// whose offset and size the format leaves undefined.
    /// </summary>
    /// <exception cref="VortexFormatException">The row's range does not lie within the elements.</exception>
    internal static Range ListRange(CanonicalArena arena, int node, int index)
    {
        CanonicalNode list = arena.GetNode(node);
        CheckRow(index, list.Length);
        if (!ArenaWords.IsValid(arena, node, index))
        {
            return default;
        }

        // Held to the elements in 64 bits: cut to 32 first, an offset past 2^31 named other elements, and nothing compared
        // the range with the elements there are.
        long elements = arena.GetNode(list.ElementsIndex).Length;
        long offset;
        long length;
        if (list.Kind == CanonicalKind.FixedSizeList)
        {
            length = list.FixedSize;
            offset = index * length;
        }
        else
        {
            offset = Integer(list.Offsets.Span, list.OffsetPType, index);
            length = Integer(list.Sizes.Span, list.SizePType, index);
        }

        if (offset < 0 || length < 0 || offset > elements - length)
        {
            Columns.ColumnsThrow.Format($"List row {index} spans [{offset}, {offset + length}) of its {elements} elements.");
        }

        return new Range((int)offset, (int)(offset + length));
    }

    /// <summary>The elements child of a list node.</summary>
    internal static int Elements(CanonicalArena arena, int node) => arena.GetNode(node).ElementsIndex;

    /// <summary>The unscaled value of row <paramref name="index"/> of a decimal node, up to 128 bits.</summary>
    internal static Int128 Unscaled128(CanonicalArena arena, int node, int index)
    {
        int values = EncodedForms.Canonical(arena, node);
        CanonicalNode record = arena.GetNode(values);
        CheckRow(index, record.Length);
        ReadOnlySpan<byte> bytes = record.Values.Span;
        return record.Storage switch
        {
            DecimalStorageType.I8 => (sbyte)bytes[index],
            DecimalStorageType.I16 => BinaryPrimitives.ReadInt16LittleEndian(bytes[(index * 2)..]),
            DecimalStorageType.I32 => BinaryPrimitives.ReadInt32LittleEndian(bytes[(index * 4)..]),
            DecimalStorageType.I64 => BinaryPrimitives.ReadInt64LittleEndian(bytes[(index * 8)..]),
            DecimalStorageType.I128 => BinaryPrimitives.ReadInt128LittleEndian(bytes[(index * 16)..]),
            _ => throw new VortexSchemaException("A 256-bit decimal is read as VortexDecimal."),
        };
    }

    /// <summary>Row <paramref name="index"/> of a decimal node as a <see cref="VortexDecimal"/>.</summary>
    internal static VortexDecimal Wide(CanonicalArena arena, int node, int index)
    {
        int values = EncodedForms.Canonical(arena, node);
        CanonicalNode record = arena.GetNode(values);
        CheckRow(index, record.Length);
        if (record.Storage != DecimalStorageType.I256)
        {
            return VortexDecimal.FromInt128(Unscaled128(arena, values, index), record.Precision, record.Scale);
        }

        return new VortexDecimal(Int256.FromLittleEndianBytes(record.Values.Span.Slice(index * 32, 32)), record.Precision, record.Scale);
    }

    /// <summary>Row <paramref name="index"/> of a decimal node of scale 0 as an <see cref="Int128"/>; a 256-bit value past it is refused.</summary>
    internal static Int128 Integer128(CanonicalArena arena, int node, int index)
    {
        int values = EncodedForms.Canonical(arena, node);
        CanonicalNode record = arena.GetNode(values);
        CheckRow(index, record.Length);
        return Integer128At(in record, index);
    }

    /// <summary>Row <paramref name="index"/> of a decimal node of scale 0 as a <see cref="UInt128"/>; a negative value, or one past it, is refused.</summary>
    internal static UInt128 UInteger128(CanonicalArena arena, int node, int index)
    {
        int values = EncodedForms.Canonical(arena, node);
        CanonicalNode record = arena.GetNode(values);
        CheckRow(index, record.Length);
        return UInteger128At(in record, index);
    }

    /// <summary>Row <paramref name="index"/> of a decimal node of scale 0 as a <see cref="BigInteger"/>.</summary>
    internal static BigInteger Big(CanonicalArena arena, int node, int index)
    {
        int values = EncodedForms.Canonical(arena, node);
        CanonicalNode record = arena.GetNode(values);
        CheckRow(index, record.Length);
        return BigAt(in record, index);
    }

    /// <summary>
    /// The values of a decimal node stored in 128 bits, as the unscaled integers they are: the span an
    /// <see cref="Int128"/> column's <c>Values</c> is, with no copy.
    /// </summary>
    /// <exception cref="InvalidOperationException">The node is stored in another width, which only the indexer and <c>CopyTo</c> convert.</exception>
    internal static ReadOnlySpan<T> Values128<T>(CanonicalArena arena, int node)
        where T : unmanaged
    {
        int values = EncodedForms.Canonical(arena, node);
        ref readonly CanonicalRecord record = ref arena.RecordRef(values);
        if (record.Kind != CanonicalKind.Decimal || record.Storage != DecimalStorageType.I128)
        {
            Columns.ColumnsThrow.WrongKind($"stored {(record.Kind == CanonicalKind.Decimal ? DecimalStorage.ByteWidth(record.Storage) * 8 + " bits wide" : record.Kind.ToString())}",
                "values stored in 128 bits; read the others with the indexer or CopyTo");
        }

        return Values<T>(arena, values);
    }

    /// <summary>Row <paramref name="index"/> of a decimal node of at most 28 digits as a <see cref="decimal"/>.</summary>
    internal static decimal Decimal(CanonicalArena arena, int node, int index)
    {
        Int128 unscaled = Unscaled128(arena, node, index);
        int scale = arena.GetNode(EncodedForms.Canonical(arena, node)).Scale;
        bool negative = unscaled < 0;
        UInt128 magnitude = (UInt128)(negative ? -unscaled : unscaled);
        return new decimal((int)(uint)magnitude, (int)(uint)(magnitude >> 32), (int)(uint)(magnitude >> 64), negative, (byte)scale);
    }

    /// <summary>The storage value of row <paramref name="index"/> of an integer node, widened to 64 bits.</summary>
    internal static long Int64(CanonicalArena arena, int node, int index)
    {
        int values = EncodedForms.Canonical(arena, node);
        CanonicalNode record = arena.GetNode(values);
        CheckRow(index, record.Length);
        return Integer(record.Values.Span, record.PType, index);
    }

    /// <summary>Sixteen bytes of row <paramref name="index"/> of a uuid's fixed-size list.</summary>
    internal static Guid Guid(CanonicalArena arena, int node, int index)
    {
        CanonicalNode list = arena.GetNode(node);
        CheckRow(index, list.Length);
        ReadOnlySpan<byte> bytes = Values(arena, list.ElementsIndex);
        return new Guid(bytes.Slice(index * 16, 16), bigEndian: true);
    }

    // ---- whole-column copies: the node resolved once, then a loop over the rows -------------------
    //
    // The indexers above resolve the node, its canonical twin and its validity on every call, which
    // a loop over a batch pays once per row. A copy resolves them once, so that a record's ReadRows
    // costs a conversion per row and nothing else.

    /// <summary><paramref name="destination"/> cut to <paramref name="length"/> rows, which it must hold.</summary>
    /// <exception cref="ArgumentException">The destination is shorter than the column.</exception>
    internal static Span<T> Destination<T>(Span<T> destination, int length)
    {
        if (destination.Length < length)
        {
            throw new ArgumentException($"The destination holds {destination.Length} rows; the column has {length}.", nameof(destination));
        }

        return destination[..length];
    }

    /// <summary>Whether row <paramref name="index"/> is valid by <paramref name="valid"/>, which is empty when every row is.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsValid(ReadOnlySpan<ulong> valid, int index) =>
        valid.IsEmpty || ((valid[index >> 6] >> (index & 63)) & 1UL) != 0;

    /// <summary>Copies the values of a nullable numeric node, a null for a null row.</summary>
    internal static void CopyNullable<T>(CanonicalArena arena, int node, Span<T?> destination)
        where T : unmanaged
    {
        ReadOnlySpan<T> values = Values<T>(arena, node);
        Span<T?> into = Destination(destination, values.Length);
        ColumnKernels.Nullables(values, ArenaWords.Validity(arena, node), into);
    }

    /// <summary>Copies the values of a bool node.</summary>
    internal static void CopyBits(CanonicalArena arena, int valuesNode, Span<bool> destination)
    {
        int length = arena.GetNode(valuesNode).Length;
        ReadOnlySpan<ulong> bits = ArenaWords.Bits(arena, valuesNode);
        ColumnKernels.Bools(bits, Destination(destination, length));
    }

    /// <summary>Copies the values of a nullable bool node, a null for a null row.</summary>
    internal static void CopyBits(CanonicalArena arena, int node, int valuesNode, Span<bool?> destination)
    {
        int length = arena.GetNode(valuesNode).Length;
        ReadOnlySpan<ulong> bits = ArenaWords.Bits(arena, valuesNode);
        ReadOnlySpan<ulong> valid = ArenaWords.Validity(arena, node);
        ColumnKernels.NullableBools(valid, bits, Destination(destination, length));
    }

    /// <summary>
    /// Copies the rows of a decimal node of at most 28 digits, the storage's width chosen once: each
    /// row switched on it, 4.5 ns a row of a decimal stored in 64 bits.
    /// </summary>
    internal static void CopyDecimals(CanonicalArena arena, int node, Span<decimal> destination)
    {
        int values = EncodedForms.Canonical(arena, node);
        CanonicalNode record = arena.GetNode(values);
        ReadOnlySpan<byte> bytes = record.Values.Span;
        Span<decimal> into = Destination(destination, record.Length);
        byte scale = (byte)record.Scale;
        switch (record.Storage)
        {
            case DecimalStorageType.I64:
                Decimals(MemoryMarshal.Cast<byte, long>(bytes), default, scale, into);
                break;
            case DecimalStorageType.I32:
                Decimals(MemoryMarshal.Cast<byte, int>(bytes), default, scale, into);
                break;
            case DecimalStorageType.I16:
                Decimals(MemoryMarshal.Cast<byte, short>(bytes), default, scale, into);
                break;
            case DecimalStorageType.I8:
                Decimals(MemoryMarshal.Cast<byte, sbyte>(bytes), default, scale, into);
                break;
            default:
                for (int i = 0; i < into.Length; i++)
                {
                    into[i] = ToDecimal(Unscaled(bytes, record.Storage, i), record.Scale);
                }

                break;
        }
    }

    /// <summary>Copies the rows of a nullable decimal node of at most 28 digits, a null for a null row.</summary>
    internal static void CopyDecimals(CanonicalArena arena, int node, Span<decimal?> destination)
    {
        int values = EncodedForms.Canonical(arena, node);
        CanonicalNode record = arena.GetNode(values);
        ReadOnlySpan<byte> bytes = record.Values.Span;
        ReadOnlySpan<ulong> valid = ArenaWords.Validity(arena, node);
        Span<decimal?> into = Destination(destination, record.Length);
        byte scale = (byte)record.Scale;
        switch (record.Storage)
        {
            case DecimalStorageType.I64:
                Decimals(MemoryMarshal.Cast<byte, long>(bytes), valid, scale, into);
                break;
            case DecimalStorageType.I32:
                Decimals(MemoryMarshal.Cast<byte, int>(bytes), valid, scale, into);
                break;
            case DecimalStorageType.I16:
                Decimals(MemoryMarshal.Cast<byte, short>(bytes), valid, scale, into);
                break;
            case DecimalStorageType.I8:
                Decimals(MemoryMarshal.Cast<byte, sbyte>(bytes), valid, scale, into);
                break;
            default:
                for (int i = 0; i < into.Length; i++)
                {
                    into[i] = IsValid(valid, i) ? ToDecimal(Unscaled(bytes, record.Storage, i), record.Scale) : null;
                }

                break;
        }
    }

    /// <summary>Unscaled values of up to 64 bits as decimals of <paramref name="scale"/>; <paramref name="valid"/> unread for a <see cref="decimal"/> destination.</summary>
    private static void Decimals<TStorage, T>(ReadOnlySpan<TStorage> values, ReadOnlySpan<ulong> valid, byte scale, Span<T> into)
        where TStorage : unmanaged, IBinaryInteger<TStorage>
    {
        values = values[..into.Length];
        if (typeof(T) == typeof(decimal) || valid.IsEmpty)
        {
            for (int i = 0; i < into.Length; i++)
            {
                Set(ref into[i], ToDecimal(long.CreateTruncating(values[i]), scale));
            }

            return;
        }

        for (int i = 0; i < into.Length; i++)
        {
            if (((valid[i >> 6] >> (i & 63)) & 1) != 0)
            {
                Set(ref into[i], ToDecimal(long.CreateTruncating(values[i]), scale));
            }
            else
            {
                into[i] = default!;
            }
        }

        static void Set(ref T slot, decimal value)
        {
            if (typeof(T) == typeof(decimal))
            {
                Unsafe.As<T, decimal>(ref slot) = value;
            }
            else
            {
                Unsafe.As<T, decimal?>(ref slot) = value;
            }
        }
    }

    private static decimal ToDecimal(long unscaled, byte scale)
    {
        bool negative = unscaled < 0;
        ulong magnitude = (ulong)(negative ? -unscaled : unscaled);
        return new decimal((int)(uint)magnitude, (int)(uint)(magnitude >> 32), 0, negative, scale);
    }

    /// <summary>Copies the rows of a decimal node as <see cref="VortexDecimal"/>.</summary>
    internal static void CopyWide(CanonicalArena arena, int node, Span<VortexDecimal> destination)
    {
        int values = EncodedForms.Canonical(arena, node);
        CanonicalNode record = arena.GetNode(values);
        Span<VortexDecimal> into = Destination(destination, record.Length);
        for (int i = 0; i < into.Length; i++)
        {
            into[i] = WideAt(in record, i);
        }
    }

    /// <summary>Copies the rows of a nullable decimal node as <see cref="VortexDecimal"/>, a null for a null row.</summary>
    internal static void CopyWide(CanonicalArena arena, int node, Span<VortexDecimal?> destination)
    {
        int values = EncodedForms.Canonical(arena, node);
        CanonicalNode record = arena.GetNode(values);
        ReadOnlySpan<ulong> valid = ArenaWords.Validity(arena, node);
        Span<VortexDecimal?> into = Destination(destination, record.Length);
        for (int i = 0; i < into.Length; i++)
        {
            into[i] = IsValid(valid, i) ? WideAt(in record, i) : null;
        }
    }

    /// <summary>Copies the rows of a decimal node of scale 0 as <see cref="Int128"/>.</summary>
    internal static void CopyIntegers128(CanonicalArena arena, int node, Span<Int128> destination)
    {
        int values = EncodedForms.Canonical(arena, node);
        CanonicalNode record = arena.GetNode(values);
        Span<Int128> into = Destination(destination, record.Length);
        if (record.Storage == DecimalStorageType.I128)
        {
            MemoryMarshal.Cast<byte, Int128>(record.Values.Span)[..into.Length].CopyTo(into);
            return;
        }

        for (int i = 0; i < into.Length; i++)
        {
            into[i] = Integer128At(in record, i);
        }
    }

    /// <summary>Copies the rows of a nullable decimal node of scale 0 as <see cref="Int128"/>, a null for a null row.</summary>
    internal static void CopyIntegers128(CanonicalArena arena, int node, Span<Int128?> destination)
    {
        int values = EncodedForms.Canonical(arena, node);
        CanonicalNode record = arena.GetNode(values);
        ReadOnlySpan<ulong> valid = ArenaWords.Validity(arena, node);
        Span<Int128?> into = Destination(destination, record.Length);
        for (int i = 0; i < into.Length; i++)
        {
            into[i] = IsValid(valid, i) ? Integer128At(in record, i) : null;
        }
    }

    /// <summary>Copies the rows of a decimal node of scale 0 as <see cref="UInt128"/>.</summary>
    internal static void CopyUIntegers128(CanonicalArena arena, int node, Span<UInt128> destination)
    {
        int values = EncodedForms.Canonical(arena, node);
        CanonicalNode record = arena.GetNode(values);
        Span<UInt128> into = Destination(destination, record.Length);
        for (int i = 0; i < into.Length; i++)
        {
            into[i] = UInteger128At(in record, i);
        }
    }

    /// <summary>Copies the rows of a nullable decimal node of scale 0 as <see cref="UInt128"/>, a null for a null row.</summary>
    internal static void CopyUIntegers128(CanonicalArena arena, int node, Span<UInt128?> destination)
    {
        int values = EncodedForms.Canonical(arena, node);
        CanonicalNode record = arena.GetNode(values);
        ReadOnlySpan<ulong> valid = ArenaWords.Validity(arena, node);
        Span<UInt128?> into = Destination(destination, record.Length);
        for (int i = 0; i < into.Length; i++)
        {
            into[i] = IsValid(valid, i) ? UInteger128At(in record, i) : null;
        }
    }

    /// <summary>Copies the rows of a decimal node of scale 0 as <see cref="BigInteger"/>.</summary>
    internal static void CopyBigs(CanonicalArena arena, int node, Span<BigInteger> destination)
    {
        int values = EncodedForms.Canonical(arena, node);
        CanonicalNode record = arena.GetNode(values);
        Span<BigInteger> into = Destination(destination, record.Length);
        for (int i = 0; i < into.Length; i++)
        {
            into[i] = BigAt(in record, i);
        }
    }

    /// <summary>Copies the rows of a nullable decimal node of scale 0 as <see cref="BigInteger"/>, a null for a null row.</summary>
    internal static void CopyBigs(CanonicalArena arena, int node, Span<BigInteger?> destination)
    {
        int values = EncodedForms.Canonical(arena, node);
        CanonicalNode record = arena.GetNode(values);
        ReadOnlySpan<ulong> valid = ArenaWords.Validity(arena, node);
        Span<BigInteger?> into = Destination(destination, record.Length);
        for (int i = 0; i < into.Length; i++)
        {
            into[i] = IsValid(valid, i) ? BigAt(in record, i) : null;
        }
    }

    /// <summary>Copies the rows of an i64 node as <see cref="TimeSpan"/> ticks.</summary>
    internal static void CopySpans(CanonicalArena arena, int node, Span<TimeSpan> destination)
    {
        // A TimeSpan is its ticks and nothing else: the ticks copied as they lie.
        ReadOnlySpan<long> ticks = Values<long>(arena, node);
        Span<TimeSpan> into = Destination(destination, ticks.Length);
        ticks[..into.Length].CopyTo(MemoryMarshal.Cast<TimeSpan, long>(into));
    }

    /// <summary>Copies the rows of a nullable i64 node as <see cref="TimeSpan"/> ticks, a null for a null row.</summary>
    internal static void CopySpans(CanonicalArena arena, int node, Span<TimeSpan?> destination)
    {
        ReadOnlySpan<long> ticks = Values<long>(arena, node);
        ReadOnlySpan<ulong> valid = ArenaWords.Validity(arena, node);
        Span<TimeSpan?> into = Destination(destination, ticks.Length);
        for (int i = 0; i < into.Length; i++)
        {
            into[i] = IsValid(valid, i) ? new TimeSpan(ticks[i]) : null;
        }
    }

    /// <summary>Copies the rows of a uuid node.</summary>
    internal static void CopyGuids(CanonicalArena arena, int node, Span<Guid> destination)
    {
        CanonicalNode list = arena.GetNode(node);
        ReadOnlySpan<byte> bytes = Values(arena, list.ElementsIndex);
        Span<Guid> into = Destination(destination, list.Length);
        if (bytes.Length < (long)into.Length * 16)
        {
            // Checked once for the vectors below, which read without a bound.
            throw new VortexFormatException($"A uuid column of {into.Length} rows holds {bytes.Length} bytes, short of 16 a row.");
        }

        int i = 0;
        if (BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated)
        {
            // A Guid read big-endian turns its first four bytes, then two and two, and keeps the last eight: one byte
            // shuffle a value, stored as the Guid's own bytes, where its constructor read each part.
            Vector128<byte> order = Vector128.Create((byte)3, 2, 1, 0, 5, 4, 7, 6, 8, 9, 10, 11, 12, 13, 14, 15);
            ref byte from = ref MemoryMarshal.GetReference(bytes);
            ref byte to = ref Unsafe.As<Guid, byte>(ref MemoryMarshal.GetReference(into));
            for (; i < into.Length; i++)
            {
                Vector128.Shuffle(Vector128.LoadUnsafe(ref from, (nuint)(i * 16)), order).StoreUnsafe(ref to, (nuint)(i * 16));
            }
        }

        for (; i < into.Length; i++)
        {
            into[i] = new Guid(bytes.Slice(i * 16, 16), bigEndian: true);
        }
    }

    /// <summary>Copies the rows of a nullable uuid node, a null for a null row.</summary>
    internal static void CopyGuids(CanonicalArena arena, int node, Span<Guid?> destination)
    {
        CanonicalNode list = arena.GetNode(node);
        ReadOnlySpan<byte> bytes = Values(arena, list.ElementsIndex);
        ReadOnlySpan<ulong> valid = ArenaWords.Validity(arena, node);
        Span<Guid?> into = Destination(destination, list.Length);
        for (int i = 0; i < into.Length; i++)
        {
            into[i] = IsValid(valid, i) ? new Guid(bytes.Slice(i * 16, 16), bigEndian: true) : null;
        }
    }

    /// <summary>Copies the rows of a text node as strings, a null for a null row.</summary>
    /// <typeparam name="TText"><see cref="string"/>, with or without its nullability: the text column's type argument.</typeparam>
    internal static void CopyStrings<TText>(CanonicalArena arena, int node, Span<TText> destination)
    {
        // A dictionary's or a constant's few values made once each and shared by their rows, where each row made its own:
        // 8,192 rows of 12 texts, 8,192 strings.
        switch (arena.RecordRef(node).Kind)
        {
            case CanonicalKind.Dictionary:
                CopyCodes(arena, node, destination);
                return;
            case CanonicalKind.Constant:
                CopyConstant(arena, node, destination);
                return;
        }

        int views = EncodedForms.Canonical(arena, node);
        CanonicalNode record = arena.GetNode(views);
        ViewValues texts = new ViewValues(record);
        ReadOnlySpan<ulong> valid = ArenaWords.Validity(arena, views);
        Span<TText> into = Destination(destination, record.Length);
        for (int i = 0; i < into.Length; i++)
        {
            string? text = IsValid(valid, i) ? Encoding.UTF8.GetString(texts.At(i)) : null;
            into[i] = Unsafe.As<string?, TText>(ref text);
        }
    }

    /// <summary>The rows of a dictionary's text node as strings, each entry made at its first row and shared by the rest.</summary>
    private static void CopyCodes<TText>(CanonicalArena arena, int node, Span<TText> destination)
    {
        int entries = EncodedForms.Dictionary(arena, node, out ReadOnlySpan<uint> codes);
        int values = EncodedForms.Canonical(arena, entries);
        CanonicalNode record = arena.GetNode(values);
        ViewValues texts = new ViewValues(record);
        ReadOnlySpan<ulong> valid = ArenaWords.Validity(arena, node);
        Span<TText> into = Destination(destination, arena.RecordRef(node).Length);
        // Each entry's string, made at its first row: strings are references no block holds, and the array is allocated
        // as they are, an entry each.
        string?[] made = new string?[record.Length];
        for (int i = 0; i < into.Length; i++)
        {
            // The rows' validity alone, as the dictionary's rows materialized take it: an entry's own is not read.
            string? text = null;
            if (IsValid(valid, i))
            {
                int code = (int)codes[i];
                text = made[code] ??= Encoding.UTF8.GetString(texts.At(code));
            }

            into[i] = Unsafe.As<string?, TText>(ref text);
        }
    }

    /// <summary>The rows of a constant text node as strings: one, shared by every row that holds it.</summary>
    private static void CopyConstant<TText>(CanonicalArena arena, int node, Span<TText> destination)
    {
        ReadOnlySpan<ulong> valid = ArenaWords.Validity(arena, node);
        Span<TText> into = Destination(destination, arena.RecordRef(node).Length);
        string? text = null;
        for (int i = 0; i < into.Length; i++)
        {
            string? row = null;
            if (IsValid(valid, i))
            {
                row = text ??= Encoding.UTF8.GetString(Aggregating.BytesBlock.Constant(arena, node));
            }

            into[i] = Unsafe.As<string?, TText>(ref row);
        }
    }

    /// <summary>The integer storage of a node, resolved once for a loop over its rows.</summary>
    internal readonly ref struct IntegerStorage
    {
        private readonly ReadOnlySpan<byte> _bytes;
        private readonly PType _ptype;

        internal IntegerStorage(ReadOnlySpan<byte> bytes, PType ptype, int length)
        {
            _bytes = bytes;
            _ptype = ptype;
            Length = length;
        }

        internal int Length { get; }

        /// <summary>The width and sign the values are stored in.</summary>
        internal PType PType => _ptype;

        internal long this[int index] => Integer(_bytes, _ptype, index);

        /// <summary>The values as <typeparamref name="T"/>, which is the storage's own type.</summary>
        internal ReadOnlySpan<T> Values<T>()
            where T : unmanaged =>
            MemoryMarshal.Cast<byte, T>(_bytes)[..Length];
    }

    /// <summary>The integer storage of <paramref name="node"/>, made canonical once.</summary>
    internal static IntegerStorage Integers(CanonicalArena arena, int node)
    {
        int values = EncodedForms.Canonical(arena, node);
        CanonicalNode record = arena.GetNode(values);
        return new IntegerStorage(record.Values.Span, record.PType, record.Length);
    }

    /// <summary>The metadata and the value nodes of a variant node, each in its canonical views.</summary>
    private static (int Metadata, int Value) VariantFields(CanonicalArena arena, int node)
    {
        CanonicalNode variant = arena.GetNode(node);
        if (variant.Kind != CanonicalKind.Struct || variant.FieldCount != 2)
        {
            throw new VortexFormatException($"A variant column decoded as {variant.Kind}, not as the struct of its metadata and its value.");
        }

        return (EncodedForms.Canonical(arena, variant.GetFieldIndex(0)), EncodedForms.Canonical(arena, variant.GetFieldIndex(1)));
    }

    /// <summary>The metadata bytes of row <paramref name="index"/> of a variant node, borrowed from the batch.</summary>
    internal static ReadOnlySpan<byte> VariantMetadata(CanonicalArena arena, int node, int index) =>
        Bytes(arena, VariantFields(arena, node).Metadata, index);

    /// <summary>The value bytes of row <paramref name="index"/> of a variant node, borrowed from the batch.</summary>
    internal static ReadOnlySpan<byte> VariantValue(CanonicalArena arena, int node, int index) =>
        Bytes(arena, VariantFields(arena, node).Value, index);

    /// <summary>The variant of row <paramref name="index"/> of a variant node, its bytes copied.</summary>
    internal static Variant Variant(CanonicalArena arena, int node, int index) =>
        new(VariantMetadata(arena, node, index).ToArray(), VariantValue(arena, node, index).ToArray());

    /// <summary>
    /// Copies the rows of a variant node, a null for a null row when <typeparamref name="TVariant"/>
    /// is nullable: each value copied, and one metadata array shared by the rows that follow each
    /// other with the same bytes, which rows of one shape do.
    /// </summary>
    /// <typeparam name="TVariant"><see cref="Vorticity.Variant"/>, with or without its nullability.</typeparam>
    internal static void CopyVariants<TVariant>(CanonicalArena arena, int node, Span<TVariant> destination)
    {
        (int metadataIndex, int valueIndex) = VariantFields(arena, node);
        CanonicalNode metadata = arena.GetNode(metadataIndex);
        ViewValues metadatas = new ViewValues(metadata);
        ViewValues values = new ViewValues(arena.GetNode(valueIndex));
        ReadOnlySpan<ulong> valid = ArenaWords.Validity(arena, node);
        Span<TVariant> into = Destination(destination, metadata.Length);
        byte[]? shared = null;
        for (int i = 0; i < into.Length; i++)
        {
            if (!IsValid(valid, i))
            {
                into[i] = default!;
                continue;
            }

            ReadOnlySpan<byte> bytes = metadatas.At(i);
            if (shared is null || !bytes.SequenceEqual(shared))
            {
                shared = bytes.ToArray();
            }

            Variant row = new(shared, values.At(i).ToArray());
            if (typeof(TVariant) == typeof(Variant))
            {
                into[i] = Unsafe.As<Variant, TVariant>(ref row);
            }
            else
            {
                Variant? present = row;
                into[i] = Unsafe.As<Variant?, TVariant>(ref present);
            }
        }
    }

    /// <summary>The unscaled value at <paramref name="index"/> of a decimal node's storage, up to 128 bits.</summary>
    private static Int128 Unscaled(ReadOnlySpan<byte> bytes, DecimalStorageType storage, int index) => storage switch
    {
        DecimalStorageType.I8 => (sbyte)bytes[index],
        DecimalStorageType.I16 => BinaryPrimitives.ReadInt16LittleEndian(bytes[(index * 2)..]),
        DecimalStorageType.I32 => BinaryPrimitives.ReadInt32LittleEndian(bytes[(index * 4)..]),
        DecimalStorageType.I64 => BinaryPrimitives.ReadInt64LittleEndian(bytes[(index * 8)..]),
        DecimalStorageType.I128 => BinaryPrimitives.ReadInt128LittleEndian(bytes[(index * 16)..]),
        _ => throw new VortexSchemaException("A 256-bit decimal is read as VortexDecimal."),
    };

    private static decimal ToDecimal(Int128 unscaled, int scale)
    {
        bool negative = unscaled < 0;
        UInt128 magnitude = (UInt128)(negative ? -unscaled : unscaled);
        return new decimal((int)(uint)magnitude, (int)(uint)(magnitude >> 32), (int)(uint)(magnitude >> 64), negative, (byte)scale);
    }

    private static Int128 Integer128At(in CanonicalNode record, int index)
    {
        ReadOnlySpan<byte> bytes = record.Values.Span;
        if (record.Storage != DecimalStorageType.I256)
        {
            return Unscaled(bytes, record.Storage, index);
        }

        Int256 wide = Int256.FromLittleEndianBytes(bytes.Slice(index * Int256.ByteCount, Int256.ByteCount));
        return wide.TryToInt128(out Int128 value) ? value : OutOfRange<Int128>(index, wide);
    }

    private static UInt128 UInteger128At(in CanonicalNode record, int index)
    {
        ReadOnlySpan<byte> bytes = record.Values.Span;
        if (record.Storage != DecimalStorageType.I256)
        {
            Int128 narrow = Unscaled(bytes, record.Storage, index);
            return narrow >= 0 ? (UInt128)narrow : OutOfRange<UInt128>(index, new Int256(narrow));
        }

        Int256 wide = Int256.FromLittleEndianBytes(bytes.Slice(index * Int256.ByteCount, Int256.ByteCount));
        wide.GetLimbs(out ulong l0, out ulong l1, out ulong l2, out ulong l3);
        return (l2 | l3) == 0 ? new UInt128(l1, l0) : OutOfRange<UInt128>(index, wide);
    }

    private static BigInteger BigAt(in CanonicalNode record, int index)
    {
        ReadOnlySpan<byte> bytes = record.Values.Span;
        return record.Storage == DecimalStorageType.I256
            ? new BigInteger(bytes.Slice(index * Int256.ByteCount, Int256.ByteCount), isUnsigned: false, isBigEndian: false)
            : Unscaled(bytes, record.Storage, index);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static T OutOfRange<T>(int index, Int256 value) =>
        Columns.ColumnsThrow.Format<T>($"Row {index} stores {value}, which is outside what a {typeof(T).Name} holds.");

    private static VortexDecimal WideAt(in CanonicalNode record, int index)
    {
        ReadOnlySpan<byte> bytes = record.Values.Span;
        return record.Storage == DecimalStorageType.I256
            ? new VortexDecimal(Int256.FromLittleEndianBytes(bytes.Slice(index * 32, 32)), record.Precision, record.Scale)
            : VortexDecimal.FromInt128(Unscaled(bytes, record.Storage, index), record.Precision, record.Scale);
    }

    private static long Integer(ReadOnlySpan<byte> buffer, PType ptype, int index) => ptype switch
    {
        PType.U8 => buffer[index],
        PType.U16 => BinaryPrimitives.ReadUInt16LittleEndian(buffer[(index * 2)..]),
        PType.U32 => BinaryPrimitives.ReadUInt32LittleEndian(buffer[(index * 4)..]),
        PType.U64 => (long)BinaryPrimitives.ReadUInt64LittleEndian(buffer[(index * 8)..]),
        PType.I8 => (sbyte)buffer[index],
        PType.I16 => BinaryPrimitives.ReadInt16LittleEndian(buffer[(index * 2)..]),
        PType.I32 => BinaryPrimitives.ReadInt32LittleEndian(buffer[(index * 4)..]),
        PType.I64 => BinaryPrimitives.ReadInt64LittleEndian(buffer[(index * 8)..]),
        _ => throw new VortexFormatException($"A {ptype.Name()} buffer is not integers."),
    };
}
