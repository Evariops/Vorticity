using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Types;
using Vorticity.Types.Numerics;

namespace Vorticity.Aggregating;

/// <summary>One key of an order on groups: a result, ascending or descending.</summary>
/// <param name="Field">The result, as the column of the groups' results that holds it.</param>
/// <param name="Descending">Whether the largest comes first.</param>
internal readonly record struct OrderKey(ResultFieldExpr Field, bool Descending);

/// <summary>An <c>OrderBy</c> and its <c>ThenBy</c>s on groups.</summary>
internal sealed class GroupOrder : GroupOperator
{
    internal GroupOrder(OrderKey[] keys) => Keys = keys;

    internal OrderKey[] Keys { get; }
}

/// <summary>
/// The order of one column of a batch, by position: a number by value, NaN after +∞ and −0.0 equal
/// to +0.0, text and binary bytewise, <c>false</c> before <c>true</c>, a decimal by its unscaled
/// value, and a null last whichever the direction.
/// </summary>
internal abstract class ColumnOrder
{
    private readonly bool _descending;

    // The order of a key sets its own once its keys leave the nulls out.
    private ulong[] _validity;

    /// <param name="validity">A bit per position, set where the value is present; empty when every one is.</param>
    /// <param name="descending">Whether the largest comes first.</param>
    protected ColumnOrder(ulong[] validity, bool descending)
    {
        _validity = validity;
        _descending = descending;
    }

    internal int Compare(int a, int b)
    {
        if (_validity.Length > 0)
        {
            bool left = ((_validity[a >> 6] >> (a & 63)) & 1) != 0;
            bool right = ((_validity[b >> 6] >> (b & 63)) & 1) != 0;
            if (!left || !right)
            {
                return left == right ? 0 : left ? -1 : 1;
            }
        }

        int order = CompareValues(a, b);
        return _descending ? -order : order;
    }

    /// <summary>
    /// The order of position <paramref name="a"/> against position <paramref name="b"/> of
    /// <paramref name="other"/>, an order of the same column over another batch of it, as
    /// <see cref="For"/> made both: the merge of sorted runs ranks rows
    /// of two batches as one sort of their rows would.
    /// </summary>
    internal int CompareAcross(int a, ColumnOrder other, int b)
    {
        bool left = Present(a);
        bool right = other.Present(b);
        if (!left || !right)
        {
            return left == right ? 0 : left ? -1 : 1;
        }

        int order = CompareValuesAcross(a, other, b);
        return _descending ? -order : order;
    }

    protected abstract int CompareValues(int a, int b);

    /// <summary>The values of <paramref name="a"/> and of <paramref name="other"/>'s <paramref name="b"/>, both present, compared ascending.</summary>
    protected virtual int CompareValuesAcross(int a, ColumnOrder other, int b) =>
        throw new NotSupportedException($"An order of {GetType().Name} does not compare across batches.");

    /// <summary>Gives back what the order holds of the pool, once the sort is done.</summary>
    internal virtual void Release()
    {
    }

    /// <summary>The key of 64 bits the order ranks <paramref name="position"/> by, the direction folded in; null when it holds none, or the value is null.</summary>
    internal virtual long? KeyAt(int position) => null;

    /// <summary>
    /// Keeps in place, in their order, those of <paramref name="groups"/>, one a position, whose key (<see cref="KeyAt"/>) is
    /// <paramref name="edge"/> at most; how many. All of them where the order holds no key.
    /// </summary>
    internal virtual int Reaching(long edge, Span<int> groups) => groups.Length;

    /// <summary>
    /// Writes into <paramref name="into"/> a key of 64 bits for each position from 0 to its length, whose unsigned order is
    /// this order's, its direction folded in, and its nulls too unless <see cref="KeysLeaveNulls"/>; false, when the order
    /// gives none, which a sort of its positions then compares (<see cref="GroupSort.TrySortByKeys"/>).
    /// </summary>
    internal virtual bool TryKeys(Span<ulong> into) => false;

    /// <summary>
    /// <see cref="TryKeys(Span{ulong})"/>, or, of an order of texts, their ranks (<see cref="TextRanks"/>), sorted in blocks
    /// <paramref name="memory"/> grants; false when it does not.
    /// </summary>
    internal virtual bool TryKeys(Span<ulong> into, QueryMemory? memory, CancellationToken cancellationToken) => TryKeys(into);

    /// <summary>
    /// Writes into <paramref name="into"/> a word for each position from 0 to its length by which a merge ranks the rows of
    /// several batches of the column before it compares them: of two words, of one batch or of two, the lesser is of the
    /// position that comes first, a null's the greatest; equal words say nothing. Nothing at all where the order gives none.
    /// </summary>
    /// <param name="into">Where the words go.</param>
    /// <param name="shared">The bytes every text of the batches starts with, which their words pass over; nothing of another type.</param>
    internal void Leads(Span<ulong> into, int shared)
    {
        if (!TryLeads(into, shared))
        {
            into.Clear();
            return;
        }

        if (_validity.Length == 0)
        {
            return;
        }

        for (int i = 0; i < into.Length; i++)
        {
            if (!Present(i))
            {
                into[i] = ulong.MaxValue;
            }
        }
    }

    /// <summary>The words of <see cref="Leads"/>, a null's any: the order's keys, or the start of a value longer than one.</summary>
    protected virtual bool TryLeads(Span<ulong> into, int shared) => TryKeys(into);

    /// <summary>The text at <paramref name="position"/>, empty for a null and for an order of another type.</summary>
    internal virtual ReadOnlySpan<byte> Text(int position) => default;

    /// <summary>The first eight bytes of a value, those it lacks as zeros: a word whose unsigned order is the bytes'.</summary>
    private static ulong Start(ReadOnlySpan<byte> value)
    {
        if (value.Length >= sizeof(ulong))
        {
            return BinaryPrimitives.ReadUInt64BigEndian(value);
        }

        Span<byte> padded = stackalloc byte[sizeof(ulong)];
        padded.Clear();
        value.CopyTo(padded);
        return BinaryPrimitives.ReadUInt64BigEndian(padded);
    }

    /// <summary>
    /// Whether the keys of <see cref="TryKeys(Span{ulong})"/> leave the nulls out, a null's key whatever its slot holds: the sort then
    /// moves the nulls after the values in a stable pass of their own, once the keys have ranked the values.
    /// </summary>
    internal virtual bool KeysLeaveNulls => false;

    /// <summary>Whether <paramref name="position"/>'s value is present: not a null the validity marks.</summary>
    internal bool Present(int position) => _validity.Length == 0 || ((_validity[position >> 6] >> (position & 63)) & 1) != 0;

    /// <summary>
    /// How many of the positions of <paramref name="keys"/> hold a value, each null's key made the first value's, that the
    /// nulls widen none of the bytes the keys differ in.
    /// </summary>
    internal int KeysOverNulls(Span<ulong> keys)
    {
        int count = keys.Length;
        int words = (count + 63) >> 6;
        int first = -1;
        int present = 0;
        for (int w = 0; w < words; w++)
        {
            ulong held = w < _validity.Length ? _validity[w] : ulong.MaxValue;
            if (w == words - 1 && (count & 63) != 0)
            {
                held &= (1UL << (count & 63)) - 1;
            }

            if (first < 0 && held != 0)
            {
                first = (w << 6) + BitOperations.TrailingZeroCount(held);
            }

            present += BitOperations.PopCount(held);
        }

        if (first < 0 || present == count)
        {
            return present;
        }

        ulong key = keys[first];
        for (int w = 0; w < words; w++)
        {
            ulong nulls = ~(w < _validity.Length ? _validity[w] : ulong.MaxValue);
            if (w == words - 1 && (count & 63) != 0)
            {
                nulls &= (1UL << (count & 63)) - 1;
            }

            while (nulls != 0)
            {
                keys[(w << 6) + BitOperations.TrailingZeroCount(nulls)] = key;
                nulls &= nulls - 1;
            }
        }

        return present;
    }

    /// <summary>
    /// <see cref="GroupSort.TopTied"/> by this order alone: through <see cref="Compare"/>, or in a
    /// loop typed on its values where it holds them.
    /// </summary>
    internal virtual (int Before, int Tied) TopTied(Block<int> positions, int count, int keep, QueryMemory? memory, CancellationToken cancellationToken) =>
        GroupSort.TopTied(positions, count, new ChainOrder([this]), keep, memory, cancellationToken);

    /// <summary>The order of the positions themselves: the last of a chain, which makes a sort stable.</summary>
    internal static ColumnOrder Positions { get; } = new PositionOrder();

    /// <summary>
    /// The order of component <paramref name="component"/> of the keys of <paramref name="groups"/>,
    /// position <c>i</c> being group <c>groups[i]</c>, read from the groups' index rather than from a
    /// column of their keys built for it: ascending, the null group last, as the column would order.
    /// </summary>
    internal static ColumnOrder ForKeys(GroupKeys keys, Block<int> groups, int component) => new KeyOrder(keys, groups, component, descending: false, owns: false, memory: null);

    /// <summary>
    /// <see cref="ForKeys(GroupKeys, Block{int}, int)"/> in either direction, the null group last whichever, over a copy of
    /// <paramref name="groups"/> the order holds until its release: the order of a key whose column has none, a list's.
    /// </summary>
    internal static ColumnOrder ForKeys(GroupKeys keys, ReadOnlySpan<int> groups, int component, bool descending, QueryMemory? memory)
    {
        Block<int> held = Blocks.Rent<int>(memory, Math.Max(1, groups.Length), "order of a group key");
        groups.CopyTo(held.AsSpan(0, groups.Length));
        return new KeyOrder(keys, held, component, descending, owns: true, memory);
    }

    private sealed class KeyOrder(GroupKeys keys, Block<int> groups, int component, bool descending, bool owns, QueryMemory? memory) : ColumnOrder([], descending: false)
    {
        // Descending turns the values round, never the null group, which stays last whichever the direction.
        protected override int CompareValues(int a, int b)
        {
            int order = keys.CompareKeys(groups[a], groups[b], component);
            return descending && !keys.IsNullKey(groups[a], component) && !keys.IsNullKey(groups[b], component) ? -order : order;
        }

        internal override bool TryKeys(Span<ulong> into)
        {
            if (descending || !keys.TryOrderKeys(groups.AsSpan(0, into.Length), component, into, out bool nulls))
            {
                return false;
            }

            if (nulls)
            {
                ulong[] present = new ulong[(into.Length + 63) >> 6];
                for (int i = 0; i < into.Length; i++)
                {
                    present[i >> 6] |= keys.IsNullKey(groups[i], component) ? 0 : 1UL << (i & 63);
                }

                _validity = present;
            }

            return true;
        }

        internal override bool KeysLeaveNulls => Nullable;

        internal override bool TryKeys(Span<ulong> into, QueryMemory? memory, CancellationToken cancellationToken) =>
            TryKeys(into)
            || (keys.Texts(component) && TextRanks.TryRank(new KeyTexts(keys, groups, component), into, descending, memory, cancellationToken));

        internal override void Release()
        {
            if (owns)
            {
                Blocks.Return(memory, groups);
            }
        }
    }

    /// <summary>The order of <paramref name="node"/>, a canonical column of <paramref name="type"/>, held over its buffers while the arena keeps them.</summary>
    /// <exception cref="ArgumentException">The column's type has no order.</exception>
    internal static ColumnOrder For(CanonicalArena arena, int node, VortexType type, bool descending)
    {
        while (arena.RecordRef(node).Kind == CanonicalKind.Extension)
        {
            node = arena.GetNode(node).StorageIndex;
        }

        node = EncodedForms.Canonical(arena, node);
        ulong[] validity = ArenaWords.Validity(arena, node).ToArray();
        ref readonly CanonicalRecord record = ref arena.RecordRef(node);
        switch (record.Kind)
        {
            case CanonicalKind.Primitive:
                return record.PType switch
                {
                    PType.I8 => new IntegerOrder<sbyte>(record.BufferA, validity, descending),
                    PType.I16 => new IntegerOrder<short>(record.BufferA, validity, descending),
                    PType.I32 => new IntegerOrder<int>(record.BufferA, validity, descending),
                    PType.I64 => new IntegerOrder<long>(record.BufferA, validity, descending),
                    PType.U8 => new IntegerOrder<byte>(record.BufferA, validity, descending),
                    PType.U16 => new IntegerOrder<ushort>(record.BufferA, validity, descending),
                    PType.U32 => new IntegerOrder<uint>(record.BufferA, validity, descending),
                    PType.U64 => new IntegerOrder<ulong>(record.BufferA, validity, descending),
                    PType.F16 => new FloatOrder<Half>(record.BufferA, validity, descending),
                    PType.F32 => new FloatOrder<float>(record.BufferA, validity, descending),
                    _ => new FloatOrder<double>(record.BufferA, validity, descending),
                };
            case CanonicalKind.Decimal:
                return new DecimalOrder(record.BufferA, DecimalStorage.ByteWidth(record.Storage), validity, descending);
            case CanonicalKind.Bool:
                return new BoolOrder(record.BufferA, record.BitOffset, validity, descending);
            case CanonicalKind.VarBinView:
                return new BytesOrder(arena, node, validity, descending);
            case CanonicalKind.FixedSizeList:
            {
                int elements = EncodedForms.Canonical(arena, arena.GetNode(node).ElementsIndex);
                return new FixedBytesOrder(arena.RecordRef(elements).BufferA, (int)record.FixedSize, validity, descending);
            }

            default:
                throw new ArgumentException($"A result of {type} has no order: order by a key component or an aggregate that delivers a value.");
        }
    }

    private sealed class PositionOrder() : ColumnOrder([], descending: false)
    {
        protected override int CompareValues(int a, int b) => a.CompareTo(b);

        internal override bool TryKeys(Span<ulong> into)
        {
            for (int i = 0; i < into.Length; i++)
            {
                into[i] = (ulong)i;
            }

            return true;
        }
    }

    /// <summary>Whether a position may hold a null: the validity marks some.</summary>
    protected bool Nullable => _validity.Length > 0;

    /// <summary>
    /// The keys of <see cref="TryKeys(Span{ulong})"/> from the ascending keys of the positions' values, <paramref name="bits"/> wide, that
    /// <paramref name="into"/> holds: the bits turned for a descending order. The nulls' keys are left as they are, the
    /// order's keys leaving them out (<see cref="KeysLeaveNulls"/>).
    /// </summary>
    protected void Fold(Span<ulong> into, int bits)
    {
        if (!_descending)
        {
            return;
        }

        ulong flip = bits == 64 ? ulong.MaxValue : (1UL << bits) - 1;
        for (int i = 0; i < into.Length; i++)
        {
            into[i] ^= flip;
        }
    }

    private sealed class IntegerOrder<T>(Buffers.VortexBuffer values, ulong[] validity, bool descending) : ColumnOrder(validity, descending)
        where T : unmanaged, IComparable<T>, IBinaryInteger<T>, IMinMaxValue<T>
    {
        protected override int CompareValues(int a, int b) => Value(a).CompareTo(Value(b));

        protected override int CompareValuesAcross(int a, ColumnOrder other, int b) => Value(a).CompareTo(((IntegerOrder<T>)other).Value(b));

        private T Value(int position) => MemoryMarshal.Cast<byte, T>(values.Span)[position];

        internal override bool KeysLeaveNulls => Nullable;

        /// <summary>Each value less the type's least, its unsigned order the signed one's: a radix sort's keys.</summary>
        internal override bool TryKeys(Span<ulong> into)
        {
            int bits = Unsafe.SizeOf<T>() * 8;
            ReadOnlySpan<T> all = MemoryMarshal.Cast<byte, T>(values.Span);
            ulong bias = T.IsNegative(T.MinValue) ? 1UL << (bits - 1) : 0;
            ulong mask = bits == 64 ? ulong.MaxValue : (1UL << bits) - 1;
            for (int i = 0; i < into.Length; i++)
            {
                into[i] = (ulong.CreateTruncating(all[i]) & mask) ^ bias;
            }

            Fold(into, bits);
            return true;
        }
    }

    /// <summary>
    /// A float's bits as a key whose unsigned order is a float order's, ascending: both zeros one key, every NaN one key
    /// past every number, a negative value's bits all turned, a positive's sign bit set. As wide as the float; turning its
    /// bits (<see cref="FloatKeyFlip{T}"/>) gives the descending order's key.
    /// </summary>
    internal static ulong FloatKey<T>(T value)
        where T : unmanaged, IFloatingPointIeee754<T>
    {
        int bits = Unsafe.SizeOf<T>() * 8;
        ulong sign = 1UL << (bits - 1);
        ulong mask = bits == 64 ? ulong.MaxValue : (1UL << bits) - 1;
        if (T.IsNaN(value))
        {
            return mask;
        }

        if (value == T.Zero)
        {
            return sign;
        }

        ulong raw = bits switch
        {
            16 => BitConverter.HalfToUInt16Bits((Half)(object)value),
            32 => BitConverter.SingleToUInt32Bits((float)(object)value),
            _ => BitConverter.DoubleToUInt64Bits((double)(object)value),
        };
        return (raw & sign) != 0 ? ~raw & mask : raw | sign;
    }

    /// <summary>What turns a <see cref="FloatKey{T}"/> into the key of a descending order: its bits, or none for an ascending one.</summary>
    internal static ulong FloatKeyFlip<T>(bool descending)
        where T : unmanaged, IFloatingPointIeee754<T> =>
        !descending ? 0 : Unsafe.SizeOf<T>() == 8 ? ulong.MaxValue : (1UL << (Unsafe.SizeOf<T>() * 8)) - 1;

    private sealed class FloatOrder<T>(Buffers.VortexBuffer values, ulong[] validity, bool descending) : ColumnOrder(validity, descending)
        where T : unmanaged, IFloatingPointIeee754<T>
    {
        /// <summary>Each value's <see cref="FloatKey{T}"/>, whose unsigned order is <see cref="Compare"/>'s.</summary>
        internal override bool TryKeys(Span<ulong> into)
        {
            ReadOnlySpan<T> all = MemoryMarshal.Cast<byte, T>(values.Span);
            for (int i = 0; i < into.Length; i++)
            {
                into[i] = FloatKey(all[i]);
            }

            Fold(into, Unsafe.SizeOf<T>() * 8);
            return true;
        }

        internal override bool KeysLeaveNulls => Nullable;

        protected override int CompareValues(int a, int b) => Compare(Value(a), Value(b));

        protected override int CompareValuesAcross(int a, ColumnOrder other, int b) => Compare(Value(a), ((FloatOrder<T>)other).Value(b));

        private T Value(int position) => MemoryMarshal.Cast<byte, T>(values.Span)[position];

        private static int Compare(T left, T right)
        {
            if (left == right)
            {
                // Both zeros, whatever their signs.
                return 0;
            }

            if (T.IsNaN(left))
            {
                return T.IsNaN(right) ? 0 : 1;
            }

            return T.IsNaN(right) || left < right ? -1 : 1;
        }
    }

    private sealed class DecimalOrder(Buffers.VortexBuffer values, int width, ulong[] validity, bool descending) : ColumnOrder(validity, descending)
    {
        protected override int CompareValues(int a, int b)
        {
            ReadOnlySpan<byte> span = values.Span;
            return width <= 16
                ? Narrow(span.Slice(a * width, width)).CompareTo(Narrow(span.Slice(b * width, width)))
                : Int256.FromLittleEndianBytes(span.Slice(a * width, width)).CompareTo(Int256.FromLittleEndianBytes(span.Slice(b * width, width)));
        }

        internal override bool KeysLeaveNulls => Nullable;

        /// <summary>Each value as an integer's key, stored in 64 bits or less or fitting them, as nearly every amount does; false at the first that does not.</summary>
        internal override bool TryKeys(Span<ulong> into)
        {
            ReadOnlySpan<byte> span = values.Span;
            for (int i = 0; i < into.Length; i++)
            {
                ReadOnlySpan<byte> value = span.Slice(i * width, width);
                long low;
                if (width <= sizeof(long))
                {
                    low = width switch
                    {
                        1 => (sbyte)value[0],
                        2 => BinaryPrimitives.ReadInt16LittleEndian(value),
                        4 => BinaryPrimitives.ReadInt32LittleEndian(value),
                        _ => BinaryPrimitives.ReadInt64LittleEndian(value),
                    };
                }
                else
                {
                    // The words above the lowest hold its sign alone when the value fits it.
                    low = BinaryPrimitives.ReadInt64LittleEndian(value);
                    long apart = 0;
                    for (int at = sizeof(long); at < width; at += sizeof(long))
                    {
                        apart |= BinaryPrimitives.ReadInt64LittleEndian(value[at..]) ^ (low >> 63);
                    }

                    if (apart != 0 && Present(i))
                    {
                        return false;
                    }
                }

                into[i] = (ulong)low ^ (1UL << 63);
            }

            Fold(into, 64);
            return true;
        }

        /// <summary>The keys, or the ranks of values of 128 bits some of which do not fit 64.</summary>
        internal override bool TryKeys(Span<ulong> into, QueryMemory? memory, CancellationToken cancellationToken) =>
            TryKeys(into) || (width == 16 && TextRanks.TryRank(new Texts(this, values.Span), into, _descending, memory, cancellationToken));

        /// <summary>Each value of 128 bits as bytes whose order is its own: the highest first, the sign bit flipped.</summary>
        private readonly ref struct Texts(ColumnOrder order, ReadOnlySpan<byte> values) : ITexts
        {
            private readonly ReadOnlySpan<byte> _values = values;

            public bool Present(int position) => order.Present(position);

            public ReadOnlySpan<byte> Text(int position, Span<byte> buffer)
            {
                BinaryPrimitives.WriteUInt128BigEndian(buffer, BinaryPrimitives.ReadUInt128LittleEndian(_values[(position * 16)..]) ^ (UInt128.One << 127));
                return buffer[..16];
            }
        }

        /// <summary>Each value as 64 bits where it fits them, whatever its batch's width; the nearest that does where it does not.</summary>
        protected override bool TryLeads(Span<ulong> into, int shared)
        {
            ReadOnlySpan<byte> span = values.Span;
            Int256 least = new Int256(long.MinValue);
            Int256 most = new Int256(long.MaxValue);
            for (int i = 0; i < into.Length; i++)
            {
                long value;
                if (width <= 16)
                {
                    value = (long)Int128.Clamp(Narrow(span.Slice(i * width, width)), long.MinValue, long.MaxValue);
                }
                else
                {
                    Int256 wide = Int256.FromLittleEndianBytes(span.Slice(i * width, width));
                    value = wide.CompareTo(least) <= 0 ? long.MinValue : wide.CompareTo(most) >= 0 ? long.MaxValue : BinaryPrimitives.ReadInt64LittleEndian(span.Slice(i * width, width));
                }

                into[i] = (ulong)value ^ (1UL << 63);
            }

            Fold(into, 64);
            return true;
        }

        /// <summary>Two batches of one decimal column may store it at two widths: both read in 256 bits.</summary>
        protected override int CompareValuesAcross(int a, ColumnOrder other, int b) => Wide(a).CompareTo(((DecimalOrder)other).Wide(b));

        private Int256 Wide(int position)
        {
            ReadOnlySpan<byte> value = values.Span.Slice(position * width, width);
            return width <= 16 ? new Int256(Narrow(value)) : Int256.FromLittleEndianBytes(value);
        }

        private static Int128 Narrow(ReadOnlySpan<byte> value) => value.Length switch
        {
            1 => (sbyte)value[0],
            2 => BinaryPrimitives.ReadInt16LittleEndian(value),
            4 => BinaryPrimitives.ReadInt32LittleEndian(value),
            8 => BinaryPrimitives.ReadInt64LittleEndian(value),
            _ => BinaryPrimitives.ReadInt128LittleEndian(value),
        };
    }

    private sealed class BoolOrder(Buffers.VortexBuffer bits, int offset, ulong[] validity, bool descending) : ColumnOrder(validity, descending)
    {
        protected override int CompareValues(int a, int b) => Bit(a).CompareTo(Bit(b));

        protected override int CompareValuesAcross(int a, ColumnOrder other, int b) => Bit(a).CompareTo(((BoolOrder)other).Bit(b));

        /// <summary>The bit itself as a key, false before true.</summary>
        internal override bool TryKeys(Span<ulong> into)
        {
            for (int i = 0; i < into.Length; i++)
            {
                into[i] = Bit(i) ? 1UL : 0UL;
            }

            Fold(into, 1);
            return true;
        }

        internal override bool KeysLeaveNulls => Nullable;

        private bool Bit(int row)
        {
            int bit = offset + row;
            return ((bits.Span[bit >> 3] >> (bit & 7)) & 1) != 0;
        }
    }

    private sealed class FixedBytesOrder(Buffers.VortexBuffer values, int size, ulong[] validity, bool descending) : ColumnOrder(validity, descending)
    {
        protected override int CompareValues(int a, int b) => Value(a).SequenceCompareTo(Value(b));

        protected override int CompareValuesAcross(int a, ColumnOrder other, int b) => Value(a).SequenceCompareTo(((FixedBytesOrder)other).Value(b));

        private ReadOnlySpan<byte> Value(int position) => values.Span.Slice(position * size, size);

        protected override bool TryLeads(Span<ulong> into, int shared)
        {
            for (int i = 0; i < into.Length; i++)
            {
                into[i] = Start(Value(i));
            }

            Fold(into, 64);
            return true;
        }

        internal override bool TryKeys(Span<ulong> into, QueryMemory? memory, CancellationToken cancellationToken) =>
            TextRanks.TryRank(new Texts(this, values.Span, size), into, _descending, memory, cancellationToken);

        private readonly ref struct Texts(ColumnOrder order, ReadOnlySpan<byte> values, int size) : ITexts
        {
            private readonly ReadOnlySpan<byte> _values = values;

            public bool Present(int position) => order.Present(position);

            public ReadOnlySpan<byte> Text(int position, Span<byte> buffer) => _values.Slice(position * size, size);
        }
    }

    /// <summary>The texts of component <c>component</c> of the keys of <c>groups</c>, by position.</summary>
    private readonly struct KeyTexts(GroupKeys keys, Block<int> groups, int component) : ITexts
    {
        public bool Present(int position) => !keys.IsNullKey(groups[position], component);

        public ReadOnlySpan<byte> Text(int position, Span<byte> buffer) => keys.TextOf(groups[position], component, buffer);
    }

    /// <summary>Text and binary bytewise, the block resolved once: its views and its data buffers, read at each comparison.</summary>
    private sealed class BytesOrder : ColumnOrder
    {
        private readonly CanonicalArena _arena;
        private readonly Buffers.VortexBuffer _views;
        private readonly int _dataStart;
        private readonly int _dataCount;
        private readonly int _length;

        internal BytesOrder(CanonicalArena arena, int node, ulong[] validity, bool descending)
            : base(validity, descending)
        {
            ref readonly CanonicalRecord record = ref arena.RecordRef(node);
            _arena = arena;
            _views = record.BufferA;
            _dataStart = record.DataBufferStart;
            _dataCount = record.DataBufferCount;
            _length = record.Length;
        }

        protected override int CompareValues(int a, int b)
        {
            BytesBlock block = Block();
            return block[a].SequenceCompareTo(block[b]);
        }

        protected override int CompareValuesAcross(int a, ColumnOrder other, int b) => Block()[a].SequenceCompareTo(((BytesOrder)other).Block()[b]);

        private BytesBlock Block() => BytesBlock.Over(_arena, _views.Span, _dataStart, _dataCount, _length);

        internal override ReadOnlySpan<byte> Text(int position) => Present(position) ? Block()[position] : default;

        protected override bool TryLeads(Span<ulong> into, int shared)
        {
            BytesBlock block = Block();
            for (int i = 0; i < into.Length; i++)
            {
                ReadOnlySpan<byte> text = Present(i) ? block[i] : default;
                into[i] = text.Length > shared ? Start(text[shared..]) : 0;
            }

            Fold(into, 64);
            return true;
        }

        internal override bool TryKeys(Span<ulong> into, QueryMemory? memory, CancellationToken cancellationToken) =>
            TextRanks.TryRank(new Texts(this, Block()), into, _descending, memory, cancellationToken);

        private readonly ref struct Texts(ColumnOrder order, BytesBlock block) : ITexts
        {
            private readonly BytesBlock _block = block;

            public bool Present(int position) => order.Present(position);

            public ReadOnlySpan<byte> Text(int position, Span<byte> buffer) => _block[position];
        }
    }
}

/// <summary>
/// The order of an aggregate's values read into an array of the pool, as a column of them would
/// order them: an integer by value, a float with NaN after +∞ and the zeros together, a null last
/// whichever the direction. Each value becomes, where it lies, a key of 64 bits whose integer order
/// is that one, the direction folded in, which a top-k ranks in a loop typed on it. The array goes
/// back to the pool once the order is released.
/// </summary>
internal static class ValuesOrder
{
    /// <summary>The key of a float that is NaN: after +∞, before a null.</summary>
    private const long NaN = long.MaxValue - 1;

    /// <summary>The key of a null float: after every value, whichever the direction.</summary>
    private const long Null = long.MaxValue;

    /// <summary>Whether values of <typeparamref name="T"/> are ordered here: the counts, sums, means and extremes most orders read.</summary>
    internal static bool Orders<T>() =>
        typeof(T) == typeof(long) || typeof(T) == typeof(long?) || typeof(T) == typeof(double) || typeof(T) == typeof(double?);

    /// <summary>A block of the pool that holds <paramref name="count"/> values of <typeparamref name="T"/>, then their keys, reserved under the query's <paramref name="memory"/>.</summary>
    internal static Block<long> Rent<T>(QueryMemory? memory, int count) =>
        Blocks.Rent<long>(memory, Unsafe.SizeOf<T>() / sizeof(long) * count, "order of a group by");

    /// <summary>The first <paramref name="count"/> values of <typeparamref name="T"/> that <paramref name="keys"/> holds before they become keys.</summary>
    internal static Span<T> Values<T>(Block<long> keys, int count)
    {
        // Numbers over numbers: a reference read from the block would be forged from its bits.
        Debug.Assert(Orders<T>(), $"{typeof(T)} is not a value an order reads into keys.");
        return count == 0 ? default : MemoryMarshal.CreateSpan(ref Unsafe.As<long, T>(ref keys.GetReference()), count);
    }

    /// <summary>
    /// The order of the first <paramref name="count"/> values of <typeparamref name="T"/> that
    /// <paramref name="keys"/> holds (<see cref="Values{T}"/>), each made its key where it lies; the
    /// order takes the array.
    /// </summary>
    internal static ColumnOrder Over<T>(Block<long> keys, int count, bool descending, QueryMemory? memory)
    {
        if (typeof(T) == typeof(long))
        {
            // Its own key, complemented when descending: the complement reverses the order of every long.
            if (descending)
            {
                for (int i = 0; i < count; i++)
                {
                    keys[i] = ~keys[i];
                }
            }

            return new Keys(keys, [], memory);
        }

        if (typeof(T) == typeof(double))
        {
            for (int i = 0; i < count; i++)
            {
                keys[i] = Key(BitConverter.Int64BitsToDouble(keys[i]), descending);
            }

            return new Keys(keys, [], memory);
        }

        // A nullable value is 16 bytes: the key of the i-th, 8 bytes, is written over values read
        // before it. A float's null has a key past every value's; a long's, which has none to spare,
        // is left to the bits of the values present.
        if (typeof(T) == typeof(double?))
        {
            Span<double?> floats = Values<double?>(keys, count);
            for (int i = 0; i < count; i++)
            {
                keys[i] = floats[i] is double value ? Key(value, descending) : Null;
            }

            return new Keys(keys, [], memory);
        }

        Span<long?> integers = Values<long?>(keys, count);
        ulong[] present = new ulong[(count + 63) >> 6];
        bool nulls = false;
        for (int i = 0; i < count; i++)
        {
            long? value = integers[i];
            nulls |= !value.HasValue;
            present[i >> 6] |= value.HasValue ? 1UL << (i & 63) : 0;
            keys[i] = value is long integer ? (descending ? ~integer : integer) : 0;
        }

        return new Keys(keys, nulls ? present : [], memory);
    }

    /// <summary>
    /// A float as a key: its bits when it is positive, all but the sign flipped when it is negative,
    /// which order as it does; the zeros as one, NaN after +∞; complemented when descending.
    /// </summary>
    private static long Key(double value, bool descending)
    {
        long key = NaN;
        if (!double.IsNaN(value))
        {
            long bits = BitConverter.DoubleToInt64Bits(value == 0 ? 0.0 : value);
            key = bits < 0 ? bits ^ long.MaxValue : bits;
        }

        return descending ? ~key : key;
    }

    /// <summary>
    /// Keys ascending: the direction, and a float's NaN, zeros and null, folded into them; a long's
    /// nulls in the bits of the values present, which put them last.
    /// </summary>
    private sealed class Keys(Block<long> keys, ulong[] present, QueryMemory? memory) : ColumnOrder(present, descending: false)
    {
        /// <summary>Whether every value is present: the keys alone order them.</summary>
        private readonly bool _whole = present.Length == 0;

        protected override int CompareValues(int a, int b) => keys[a].CompareTo(keys[b]);

        internal override long? KeyAt(int position) => Present(position) ? keys[position] : null;

        internal override int Reaching(long edge, Span<int> groups)
        {
            ReadOnlySpan<long> held = keys.AsSpan(0, groups.Length);
            int kept = 0;
            for (int i = 0; i < groups.Length; i++)
            {
                if (held[i] <= edge && Present(i))
                {
                    groups[kept++] = groups[i];
                }
            }

            return kept;
        }

        /// <summary>A long has no key past every value for its null.</summary>
        internal override bool KeysLeaveNulls => !_whole;

        /// <summary>The keys, their sign flipped into an unsigned order.</summary>
        internal override bool TryKeys(Span<ulong> into)
        {
            ReadOnlySpan<long> held = keys.AsSpan(0, into.Length);
            for (int i = 0; i < held.Length; i++)
            {
                into[i] = (ulong)held[i] ^ (1UL << 63);
            }

            return true;
        }

        internal override (int Before, int Tied) TopTied(Block<int> positions, int count, int keep, QueryMemory? memory, CancellationToken cancellationToken) =>
            _whole
                ? GroupSort.TopTied(positions, count, new KeysOrder(keys), keep, memory, cancellationToken)
                : base.TopTied(positions, count, keep, memory, cancellationToken);

        internal override void Release() => Blocks.Return(memory, keys);
    }

    private readonly struct KeysOrder(Block<long> keys) : IComparer<int>
    {
        public int Compare(int x, int y) => keys[x].CompareTo(keys[y]);
    }
}

/// <summary>
/// Positions by the keys of their groups, read from the groups' index component after component,
/// position <c>i</c> being group <c>groups[i]</c>: the tie-break of an order, a call per component.
/// </summary>
internal readonly struct IndexOrder(GroupKeys keys, Block<int> groups, int components) : IComparer<int>
{
    public int Compare(int x, int y)
    {
        for (int c = 0; c < components; c++)
        {
            int order = keys.CompareKeys(groups[x], groups[y], c);
            if (order != 0)
            {
                return order;
            }
        }

        return 0;
    }
}

/// <summary>Positions compared by a chain of column orders, the first that tells them apart deciding.</summary>
internal readonly struct ChainOrder(ColumnOrder[] orders) : IComparer<int>
{
    public int Compare(int x, int y)
    {
        foreach (ColumnOrder order in orders)
        {
            int c = order.Compare(x, y);
            if (c != 0)
            {
                return c;
            }
        }

        return 0;
    }
}

/// <summary>
/// Sorts positions by a chain of orders, in parts a cancellation is checked between: runs sorted
/// apart, then merged. The first <c>keep</c> alone, when fewer are wanted, through a heap of them.
/// </summary>
internal static class GroupSort
{
    /// <summary>The positions a part sorts at once, between two checks of the token.</summary>
    private const int Part = 65_536;

    /// <summary>
    /// Orders <paramref name="positions"/>, of which the first <paramref name="keep"/> at most are
    /// wanted; returns how many it holds in order. Its scratch is reserved under the query's
    /// <paramref name="memory"/>, when it has one.
    /// </summary>
    internal static int Sort(Block<int> positions, int count, ChainOrder order, long keep, QueryMemory? memory, CancellationToken cancellationToken)
    {
        if (keep < count)
        {
            return TopK(positions.AsSpan(0, count), order, (int)keep, memory, cancellationToken);
        }

        if (count <= Part)
        {
            positions.AsSpan(0, count).Sort(order);
            return count;
        }

        for (int start = 0; start < count; start += Part)
        {
            cancellationToken.ThrowIfCancellationRequested();
            positions.AsSpan(start, Math.Min(Part, count - start)).Sort(order);
        }

        Block<int> merged = Blocks.Rent<int>(memory, count, "order of a group by");
        try
        {
            Block<int> from = positions;
            Block<int> into = merged;
            for (int width = Part; width < count; width *= 2)
            {
                for (int start = 0; start < count; start += 2 * width)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int middle = Math.Min(start + width, count);
                    int end = Math.Min(start + (2 * width), count);
                    Merge(from, start, middle, end, into, order);
                }

                (from, into) = (into, from);
            }

            if (!from.SameBytes(positions))
            {
                from.AsSpan(0, count).CopyTo(positions);
            }

            return count;
        }
        finally
        {
            Blocks.Return(memory, merged);
        }
    }

    /// <summary>
    /// Orders <paramref name="positions"/>, which hold every position from 0 to <paramref name="count"/>, by the chain
    /// <paramref name="orders"/> when each of them keys its positions
    /// (<see cref="ColumnOrder.TryKeys(Span{ulong}, QueryMemory?, CancellationToken)"/>): a radix sort,
    /// stable, by the last order's keys first and the first's last, a pass for each byte of a key that differs among the
    /// positions. False, the positions in their first order again, when an order gives no keys, or when the query's budget
    /// does not grant the keys and a second array of positions, twelve bytes a group where comparisons take four: the
    /// caller compares.
    /// </summary>
    /// <remarks>
    /// A million groups by their count, their ties by their key, took 226 ms through comparisons, nearly every one a tie
    /// of counts broken by the keys' index through two calls; four passes over them here.
    /// </remarks>
    [SkipLocalsInit]
    internal static bool TrySortByKeys(Block<int> positions, int count, ColumnOrder[] orders, QueryMemory? memory, CancellationToken cancellationToken)
    {
        if (count < 2)
        {
            return true;
        }

        if (!Blocks.TryRent(memory, count, out Block<ulong> keys))
        {
            return false;
        }

        if (!Blocks.TryRent(memory, count, out Block<int> spare))
        {
            Blocks.Return(memory, keys);
            return false;
        }

        Block<int> from = positions;
        Block<int> into = spare;
        Span<int> histograms = stackalloc int[8 * 256];
        Span<int> shifts = stackalloc int[8];
        try
        {
            for (int o = orders.Length - 1; o >= 0; o--)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Span<ulong> keyed = keys.AsSpan(0, count);
                ColumnOrder order = orders[o];
                if (!order.TryKeys(keyed, memory, cancellationToken))
                {
                    // The positions back in their first order, which every order before kept them in.
                    for (int i = 0; i < count; i++)
                    {
                        positions[i] = i;
                    }

                    return false;
                }

                int present = order.KeysLeaveNulls ? order.KeysOverNulls(keyed) : count;
                if (present == 0)
                {
                    // Every position a null: ties all, left in the order they have.
                    continue;
                }

                // The bytes the keys differ in: a pass for each, the others the same for every key. None when the positions are
                // in the order of these keys already, groups numbered by value, which a stable sort leaves as they are.
                ulong first = keyed[0];
                ulong differ = 0;
                if (!Ascend(keyed, from, present < count ? order : null))
                {
                    foreach (ulong key in keyed)
                    {
                        differ |= key ^ first;
                    }
                }

                int digits = 0;
                for (int shift = 0; shift < 64; shift += 8)
                {
                    if (((differ >> shift) & 0xFF) != 0)
                    {
                        shifts[digits++] = shift;
                    }
                }

                // Every byte's counts in one pass over the keys in their own order, which the counts do not depend on.
                Span<int> counts = histograms[..(digits << 8)];
                counts.Clear();
                foreach (ulong key in keyed)
                {
                    for (int d = 0; d < digits; d++)
                    {
                        counts[(d << 8) + (int)((key >> shifts[d]) & 0xFF)]++;
                    }
                }

                for (int d = 0; d < digits; d++)
                {
                    Span<int> histogram = counts.Slice(d << 8, 256);
                    int shift = shifts[d];
                    int start = 0;
                    for (int b = 0; b < 256; b++)
                    {
                        (histogram[b], start) = (start, start + histogram[b]);
                    }

                    for (int i = 0; i < count; i++)
                    {
                        int position = from[i];
                        into[histogram[(int)(keyed[position] >> shift) & 0xFF]++] = position;
                    }

                    (from, into) = (into, from);
                }

                if (present < count)
                {
                    // The nulls after the values, in the order the keys left them: last whichever the direction.
                    int value = 0;
                    int none = present;
                    for (int i = 0; i < count; i++)
                    {
                        int position = from[i];
                        into[order.Present(position) ? value++ : none++] = position;
                    }

                    (from, into) = (into, from);
                }
            }

            if (!from.SameBytes(positions))
            {
                from.AsSpan(0, count).CopyTo(positions);
            }

            return true;
        }
        finally
        {
            Blocks.Return(memory, keys);
            Blocks.Return(memory, spare);
        }
    }

    /// <summary>
    /// Whether the keys of <paramref name="positions"/>, one after the other, never fall, the nulls of
    /// <paramref name="nulls"/>, an order that holds some, left out: told at the first that does.
    /// </summary>
    private static bool Ascend(ReadOnlySpan<ulong> keys, Block<int> positions, ColumnOrder? nulls)
    {
        ulong last = 0;
        for (int i = 0; i < keys.Length; i++)
        {
            int position = positions[i];
            ulong key = keys[position];
            if (nulls is not null && !nulls.Present(position))
            {
                continue;
            }

            if (key < last)
            {
                return false;
            }

            last = key;
        }

        return true;
    }

    private static void Merge(Block<int> from, int start, int middle, int end, Block<int> into, ChainOrder order)
    {
        int left = start;
        int right = middle;
        for (int at = start; at < end; at++)
        {
            into[at] = right >= end || (left < middle && order.Compare(from[left], from[right]) <= 0) ? from[left++] : from[right++];
        }
    }

    /// <summary>The <paramref name="keep"/> first positions in order, in the front of <paramref name="positions"/>: a heap of them, each other position compared with its top.</summary>
    internal static int TopK<TOrder>(Span<int> positions, TOrder order, int keep, QueryMemory? memory, CancellationToken cancellationToken)
        where TOrder : IComparer<int>
    {
        if (keep <= 0)
        {
            return 0;
        }

        // A heap of the kept positions whose top is the last of them in order.
        int size = 0;
        int capacity = Math.Min(keep, positions.Length);
        Block<int> heap = Blocks.Rent<int>(memory, capacity, "top of a group by");
        try
        {
            for (int i = 0; i < positions.Length; i++)
            {
                if ((i & (Part - 1)) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                int candidate = positions[i];
                if (size < capacity)
                {
                    heap[size] = candidate;
                    Up(heap, size++, order);
                }
                else if (order.Compare(candidate, heap[0]) < 0)
                {
                    heap[0] = candidate;
                    Down(heap, size, order);
                }
            }

            heap.AsSpan(0, size).Sort(order);
            heap.AsSpan(0, size).CopyTo(positions);
            return size;
        }
        finally
        {
            Blocks.Return(memory, heap);
        }
    }

    /// <summary>
    /// Splits the positions by <paramref name="order"/>, an order that does not tell every pair apart,
    /// at the <paramref name="keep"/>-th: those strictly before it first, then every one it ties with,
    /// itself included, each part unordered; the size of each. What the order cannot rank is left to
    /// a tie-break, run on the ties alone.
    /// </summary>
    internal static (int Before, int Tied) TopTied<TOrder>(Block<int> positions, int count, TOrder order, int keep, QueryMemory? memory, CancellationToken cancellationToken)
        where TOrder : IComparer<int>
    {
        // A heap of the kept positions whose top is the last of them, and the positions left out
        // that tie with that top, written over the positions already read: when a position enters
        // and the top that leaves still ties with the new one, it joins them; when the new top is
        // before it, they are all out.
        int size = 0;
        Block<int> heap = Blocks.Rent<int>(memory, keep, "top of a group by");
        try
        {
            int ties = 0;
            for (int i = 0; i < count; i++)
            {
                if ((i & (Part - 1)) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                int candidate = positions[i];
                if (size < keep)
                {
                    heap[size] = candidate;
                    Up(heap, size++, order);
                    continue;
                }

                int against = order.Compare(candidate, heap[0]);
                if (against > 0)
                {
                    continue;
                }

                if (against == 0)
                {
                    positions[ties++] = candidate;
                    continue;
                }

                int top = heap[0];
                heap[0] = candidate;
                Down(heap, size, order);
                if (order.Compare(heap[0], top) == 0)
                {
                    positions[ties++] = top;
                }
                else
                {
                    ties = 0;
                }
            }

            // The heap's positions before its top, then those that tie with it, then the others
            // tied, moved past them.
            positions.AsSpan(0, ties).CopyTo(positions.AsSpan(size));
            int before = 0;
            for (int i = 0; i < size; i++)
            {
                if (order.Compare(heap[i], heap[0]) < 0)
                {
                    positions[before++] = heap[i];
                }
            }

            for (int i = 0, tied = before; i < size; i++)
            {
                if (order.Compare(heap[i], heap[0]) == 0)
                {
                    positions[tied++] = heap[i];
                }
            }

            return (before, size - before + ties);
        }
        finally
        {
            Blocks.Return(memory, heap);
        }
    }

    private static void Up<TOrder>(Block<int> heap, int at, TOrder order)
        where TOrder : IComparer<int>
    {
        while (at > 0)
        {
            int parent = (at - 1) >> 1;
            if (order.Compare(heap[at], heap[parent]) <= 0)
            {
                return;
            }

            (heap[at], heap[parent]) = (heap[parent], heap[at]);
            at = parent;
        }
    }

    private static void Down<TOrder>(Block<int> heap, int size, TOrder order)
        where TOrder : IComparer<int>
    {
        int at = 0;
        while (true)
        {
            int left = (2 * at) + 1;
            if (left >= size)
            {
                return;
            }

            int largest = left + 1 < size && order.Compare(heap[left + 1], heap[left]) > 0 ? left + 1 : left;
            if (order.Compare(heap[largest], heap[at]) <= 0)
            {
                return;
            }

            (heap[at], heap[largest]) = (heap[largest], heap[at]);
            at = largest;
        }
    }
}
