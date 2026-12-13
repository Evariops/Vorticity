using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Vorticity.Arrays.Decoders.Canonical;
using Vorticity.Expressions;
using Vorticity.Types;
using Vorticity.Types.Numerics;

namespace Vorticity.Compute;

/// <summary>
/// The numeric candidates of an <c>IN</c>, as the 64 bits of each. Signedness belongs to the set,
/// because a candidate above <see cref="long.MaxValue"/> shares its bit pattern with a negative
/// value and a set built for an unsigned column would make a signed column match a row it must not.
/// A float set holds each candidate as a double, the zeros as one key and no NaN: the equality it
/// answers is IEEE 754's, which a NaN never satisfies and the two zeros do.
/// </summary>
internal sealed class InSet : CandidateSet
{
    /// <summary>
    /// An eighth full, which is emptier than a hash table is usually built. Almost every row misses,
    /// and an unsuccessful linear probe costs <c>(1 + 1/(1-a)^2)/2</c> slots: 2,5 at a half against
    /// 1,15 at an eighth, so the extra memory buys back most of the probe.
    /// </summary>
    private const int Emptiness = 8;

    /// <summary>
    /// Up to this many distinct keys, where there are vectors, a vector of rows is compared with each key in turn rather
    /// than each row hashed: a compare answers eight to sixty-four rows, where a probe is a multiply, a load and a branch
    /// for one, mispredicted as often as rows in the set are scattered.
    /// </summary>
    private const int FewKeys = 16;

    /// <summary>The most keys a set keeps to compare with vectors, whatever the column's type: 512-bit vectors of bytes.</summary>
    private const int FewKeysWide = 64;

    /// <summary>The most keys a set keeps to compare with vectors on this machine, whatever the column's type.</summary>
    private static int MostFew => Vector512.IsHardwareAccelerated ? FewKeysWide : FewKeys;

    /// <summary>
    /// The most keys compared with vectors on this machine over a column of <paramref name="ptype"/>. Comparing costs about
    /// 0.42 ns a row for each key a vector's rows, and probing the table about 0.9 ns a row for integers and 1.25 for
    /// floats, whose values are widened and folded first (least times over 65,536 rows, a fifth in the set, Zen 4): with
    /// 512-bit vectors, 16 longs, 24 doubles, 32 ints or floats, 64 narrower values; with 256-bit ones, the 16 keys every
    /// integer took before, and 8 doubles.
    /// </summary>
    private static int MostFewOf(PType ptype) => Vector512.IsHardwareAccelerated
        ? ptype switch
        {
            PType.I64 or PType.U64 => 16,
            PType.F64 => 24,
            PType.I32 or PType.U32 or PType.F32 => 32,
            _ => FewKeysWide,
        }
        : ptype == PType.F64 ? 8 : FewKeys;

    private readonly ulong[] _slots;
    private readonly int _mask;
    private readonly bool _hasZero;
    private readonly byte _miss;

    /// <summary>
    /// The distinct keys, zero included, when there are at most <see cref="MostFew"/>; else null. A float set's are folded
    /// (<see cref="FloatKey"/>), and unfolded to the column's type to be compared.
    /// </summary>
    private readonly ulong[]? _keys;

    private InSet(ulong[] slots, int mask, bool hasZero, byte miss, CandidateKind kind, ulong[]? keys)
    {
        _slots = slots;
        _mask = mask;
        _hasZero = hasZero;
        _miss = miss;
        Kind = kind;
        _keys = keys;
    }

    /// <inheritdoc/>
    internal override CandidateKind Kind { get; }

    /// <summary>
    /// Hashes <paramref name="literals"/> for a column of the given kind, or reports that they are
    /// not a set worth building.
    /// </summary>
    /// <param name="literals">The candidates.</param>
    /// <param name="kind">The column's kind: signed, unsigned, float or decimal.</param>
    /// <returns><see langword="null"/> when the caller must keep to an OR of equalities.</returns>
    internal static InSet? TryBuild(ReadOnlySpan<FilterLiteral> literals, CandidateKind kind)
    {
        bool hasNull = false;
        int candidates = 0;
        for (int i = 0; i < literals.Length; i++)
        {
            FilterLiteral literal = literals[i];
            switch (literal.Kind)
            {
                case FilterLiteralKind.Null:
                    hasNull = true;
                    break;

                case FilterLiteralKind.Signed:
                case FilterLiteralKind.Unsigned when kind != CandidateKind.Decimal:
                case FilterLiteralKind.Float when kind == CandidateKind.Float:
                case FilterLiteralKind.Bytes when kind == CandidateKind.Decimal && ComparisonKernels.TryDecimal(literal, out _):
                    candidates++;
                    break;

                default:
                    // What the equality refuses -- a bool, bytes against a number, an unsigned
                    // literal against a decimal -- is left for it to refuse, and a float against an
                    // integer column has a kernel of its own. None belongs in a set.
                    return null;
            }
        }

        if (candidates < LeastCandidates(kind))
        {
            return null;
        }

        int slots = 64;
        while (slots < (long)candidates * Emptiness && slots < (1 << 16))
        {
            slots <<= 1;
        }

        // Past that ceiling the emptiness is a preference, but half empty is a requirement: the
        // insert and the miss both stop at the first empty slot, and a full table gives neither.
        while (slots < (long)candidates * 2)
        {
            slots <<= 1;
        }

        ulong[] table = new ulong[slots];
        int mask = slots - 1;

        // Zero is a legal key and it is also the empty slot, so it is held apart rather than given
        // a sentinel no value could take.
        bool hasZero = false;

        for (int i = 0; i < literals.Length; i++)
        {
            if (!TryKey(literals[i], kind, out ulong key))
            {
                continue;
            }

            if (key == 0)
            {
                hasZero = true;
                continue;
            }

            int at = Slot(key, mask);
            while (table[at] != 0 && table[at] != key)
            {
                at = (at + 1) & mask;
            }

            table[at] = key;
        }

        ulong[]? keys = null;
        int distinct = hasZero ? 1 : 0;
        foreach (ulong slot in table)
        {
            distinct += slot != 0 ? 1 : 0;
        }

        if (distinct <= MostFew)
        {
            keys = new ulong[distinct];
            int k = 0;
            foreach (ulong slot in table)
            {
                if (slot != 0)
                {
                    keys[k++] = slot;
                }
            }

            if (hasZero)
            {
                keys[k] = 0;
            }
        }

        // A null candidate cannot be put in a set -- nothing equals it -- but its whole effect is
        // to turn the no-match answer from false into unknown.
        return new InSet(table, mask, hasZero, hasNull ? Trilean.Unknown : Trilean.False, kind, keys);
    }

    /// <summary>The key a candidate is held under, or false when no value of the column can equal it.</summary>
    internal static bool TryKey(FilterLiteral literal, CandidateKind kind, out ulong key)
    {
        if (kind == CandidateKind.Float)
        {
            // Converted as the equality kernel converts a literal against a float column.
            double value = literal.Kind switch
            {
                FilterLiteralKind.Float => literal.FloatValue,
                FilterLiteralKind.Signed => literal.SignedValue,
                FilterLiteralKind.Unsigned => literal.UnsignedValue,
                _ => double.NaN,
            };

            key = FloatKey(value);
            return !double.IsNaN(value);
        }

        if (literal.Kind == FilterLiteralKind.Bytes)
        {
            // A decimal's wide literal, which counts when it fits the eight bytes every row does.
            ComparisonKernels.TryDecimal(literal, out Int256 wide);
            bool fits = wide.TryToInt64(out long narrow);
            key = unchecked((ulong)narrow);
            return fits;
        }

        bool signed = kind != CandidateKind.Unsigned;
        if (literal.Kind == FilterLiteralKind.Signed)
        {
            long value = literal.SignedValue;
            key = unchecked((ulong)value);
            return signed || value >= 0;
        }

        if (literal.Kind == FilterLiteralKind.Unsigned)
        {
            ulong value = literal.UnsignedValue;
            key = value;
            return !signed || value <= long.MaxValue;
        }

        key = 0;
        return false;
    }

    /// <summary>
    /// A double's key: both zeros as zero, since IEEE 754 holds them equal, and any other value as
    /// its bits with the high half folded onto the low.
    /// </summary>
    /// <remarks>
    /// A double of few significant bits -- a price in quarters, an integer -- has its low forty or so
    /// bits zero, and the slot is read from bits a product only carries up: every such key would
    /// start at one slot. The fold is a bijection, so the keys stay as distinct as the values, and
    /// zero stays the key of zero alone.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong FloatKey(double value)
    {
        ulong bits = BitConverter.DoubleToUInt64Bits(value);
        return value == 0 ? 0 : bits ^ (bits >> 32);
    }

    /// <summary>Writes one state per row of <paramref name="destination"/>.</summary>
    /// <param name="ptype">The column's physical type.</param>
    /// <param name="values">The column's values.</param>
    /// <param name="mask">The column's validity.</param>
    /// <param name="destination">Receives one state per row.</param>
    internal void Apply(
        PType ptype, ReadOnlySpan<byte> values, ValidityMask mask, Span<byte> destination)
    {
        if (_keys is not null && _keys.Length <= MostFewOf(ptype) && (WordBytes.IsAccelerated || WordBytes.IsAccelerated128))
        {
            ApplyFew(ptype, values, mask, destination);
            return;
        }

        switch (ptype)
        {
            case PType.I8:
                Core<sbyte>(values, mask, destination);
                break;
            case PType.I16:
                Core<short>(values, mask, destination);
                break;
            case PType.I32:
                Core<int>(values, mask, destination);
                break;
            case PType.I64:
                Core<long>(values, mask, destination);
                break;
            case PType.U8:
                Core<byte>(values, mask, destination);
                break;
            case PType.U16:
                Core<ushort>(values, mask, destination);
                break;
            case PType.U32:
                Core<uint>(values, mask, destination);
                break;
            case PType.F16:
                FloatCore<Half>(values, mask, destination);
                break;
            case PType.F32:
                FloatCore<float>(values, mask, destination);
                break;
            case PType.F64:
                FloatCore<double>(values, mask, destination);
                break;
            default:
                Core<ulong>(values, mask, destination);
                break;
        }
    }

    /// <summary>
    /// <see cref="Apply"/> for a set of few keys, compared with vectors. Its own method: the calls of the vector paths
    /// beside the probing loops changed how the jit compiled <see cref="Apply"/>, and a set of 64 doubles probed in its
    /// table ran twice as slow for them (80 -> 170-216 us over 65,536 rows).
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ApplyFew(PType ptype, ReadOnlySpan<byte> values, ValidityMask mask, Span<byte> destination)
    {
        switch (ptype)
        {
            case PType.I8:
                Few<sbyte>(values, mask, destination);
                break;
            case PType.I16:
                Few<short>(values, mask, destination);
                break;
            case PType.I32:
                Few<int>(values, mask, destination);
                break;
            case PType.I64:
                Few<long>(values, mask, destination);
                break;
            case PType.U8:
                Few<byte>(values, mask, destination);
                break;
            case PType.U16:
                Few<ushort>(values, mask, destination);
                break;
            case PType.U32:
                Few<uint>(values, mask, destination);
                break;
            case PType.F16:
                // No vector holds halves: probed.
                FloatCore<Half>(values, mask, destination);
                break;
            case PType.F32:
                FewFloat<float>(values, mask, destination);
                break;
            case PType.F64:
                FewFloat<double>(values, mask, destination);
                break;
            default:
                Few<ulong>(values, mask, destination);
                break;
        }
    }

    /// <summary>Where <paramref name="key"/> starts looking.</summary>
    /// <param name="key">The key.</param>
    /// <param name="mask">One below the slot count, which is a power of two.</param>
    /// <remarks>
    /// Multiply-xorshift: consecutive keys are the common shape of an id column and land far apart,
    /// and the fold is what makes the low bits good, which is what the mask reads.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Slot(ulong key, int mask)
    {
        ulong hash = key * 0x9E3779B97F4A7C15UL;
        hash ^= hash >> 29;
        return (int)(hash & (ulong)(uint)mask);
    }

    /// <summary>The rest of a probe that did not land on its first slot.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool AfterCollision(ref ulong table, int mask, ulong key, int at)
    {
        while (true)
        {
            at = (at + 1) & mask;
            ulong slot = Unsafe.Add(ref table, at);
            if (slot == key)
            {
                return true;
            }

            if (slot == 0)
            {
                return false;
            }
        }
    }

    /// <summary>Whether the table holds <paramref name="key"/>.</summary>
    /// <remarks>
    /// One probe, and the walk that follows a collision lives in its own method: a loop is what
    /// stops the jit inlining a body, and this one is called once a row.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool Holds(ref ulong table, ulong key)
    {
        if (key == 0)
        {
            return _hasZero;
        }

        int at = Slot(key, _mask);
        ulong slot = Unsafe.Add(ref table, at);
        return slot == key || (slot != 0 && AfterCollision(ref table, _mask, key, at));
    }

    /// <summary>The membership loop, with the width and the validity resolved.</summary>
    /// <remarks>
    /// Compiled fully optimized at once, without the tiers and their profile: tiered, beside the calls of the vector
    /// dispatch, the probe of 64 doubles or longs ran 2 to 3 times slower in some processes.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void Core<TValue>(ReadOnlySpan<byte> bytes, ValidityMask mask, Span<byte> destination)
        where TValue : unmanaged, IBinaryInteger<TValue>
    {
        if (mask.AllInvalid)
        {
            Trilean.Fill(destination, Trilean.Unknown);
            return;
        }

        ReadOnlySpan<TValue> values = MemoryMarshal.Cast<byte, TValue>(bytes)[..destination.Length];
        ref ulong table = ref MemoryMarshal.GetArrayDataReference(_slots);
        ref TValue value = ref MemoryMarshal.GetReference(values);
        byte miss = _miss;

        // Every row probed as if valid, a null row's slot holding some value of the type, then the nulls marked a word
        // of the bitmap at a time: a test a row in the probe mispredicted on every scattered null.
        for (int i = 0; i < destination.Length; i++)
        {
            ulong key = ulong.CreateTruncating(Unsafe.Add(ref value, i));
            destination[i] = Holds(ref table, key) ? Trilean.True : miss;
        }

        ComparisonKernels.MarkNulls(mask, destination);
    }

    /// <summary>
    /// The membership loop of a float set, each value widened to a double as the equality kernel
    /// widens it. A NaN's bits are no key of the set, which holds no NaN, so it misses. Compiled fully optimized at once,
    /// as <see cref="Core"/> is.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void FloatCore<TValue>(ReadOnlySpan<byte> bytes, ValidityMask mask, Span<byte> destination)
        where TValue : unmanaged, IFloatingPoint<TValue>
    {
        if (mask.AllInvalid)
        {
            Trilean.Fill(destination, Trilean.Unknown);
            return;
        }

        ReadOnlySpan<TValue> values = MemoryMarshal.Cast<byte, TValue>(bytes)[..destination.Length];
        ref ulong table = ref MemoryMarshal.GetArrayDataReference(_slots);
        ref TValue value = ref MemoryMarshal.GetReference(values);
        byte miss = _miss;
        for (int i = 0; i < destination.Length; i++)
        {
            ulong key = FloatKey(double.CreateTruncating(Unsafe.Add(ref value, i)));
            destination[i] = Holds(ref table, key) ? Trilean.True : miss;
        }

        // As Core: the nulls marked after, a word at a time.
        ComparisonKernels.MarkNulls(mask, destination);
    }

    /// <summary>
    /// The membership of a set of few keys where there are 512-bit vectors: whole blocks of 64 rows
    /// compared with each key, the rest probed.
    /// </summary>
    /// <remarks>
    /// Its own method, reached from <see cref="Apply"/> rather than from <see cref="Core"/>: a
    /// branch to it inside the probing loop's method changes how the jit compiles that loop, and
    /// the probe of a set of many keys ran a fifth to a third slower for it.
    /// </remarks>
    private void Few<TValue>(ReadOnlySpan<byte> bytes, ValidityMask mask, Span<byte> destination)
        where TValue : unmanaged, IBinaryInteger<TValue>
    {
        if (mask.AllInvalid)
        {
            Trilean.Fill(destination, Trilean.Unknown);
            return;
        }

        // The keys in the column's type: a key the type cannot hold is dropped, its truncation matching a row the key does
        // not equal, and no row equaling the key itself.
        Span<TValue> keys = stackalloc TValue[FewKeysWide];
        int count = 0;
        foreach (ulong key in _keys!)
        {
            TValue narrow = TValue.CreateTruncating(key);
            if (ulong.CreateTruncating(narrow) == key)
            {
                keys[count++] = narrow;
            }
        }

        ReadOnlySpan<TValue> values = MemoryMarshal.Cast<byte, TValue>(bytes)[..destination.Length];
        Rest(values, mask, destination, Lanes(values, keys[..count], mask, destination));
    }

    /// <summary>
    /// <see cref="Few"/> for a column of floats: the keys unfolded and compared in the column's type, as IEEE 754 compares
    /// them, both zeros equal and a NaN equal to nothing, which is the table's answer too; a key the type cannot hold
    /// exactly equals no row widened, and is dropped. A set of doubles was probed a row at a time whatever its size.
    /// </summary>
    private void FewFloat<TValue>(ReadOnlySpan<byte> bytes, ValidityMask mask, Span<byte> destination)
        where TValue : unmanaged, IFloatingPoint<TValue>
    {
        if (mask.AllInvalid)
        {
            Trilean.Fill(destination, Trilean.Unknown);
            return;
        }

        Span<TValue> keys = stackalloc TValue[FewKeysWide];
        int count = 0;
        foreach (ulong key in _keys!)
        {
            double value = FromFloatKey(key);
            TValue narrow = TValue.CreateTruncating(value);
            if (double.CreateTruncating(narrow) == value)
            {
                keys[count++] = narrow;
            }
        }

        ReadOnlySpan<TValue> values = MemoryMarshal.Cast<byte, TValue>(bytes)[..destination.Length];
        int from = Lanes(values, keys[..count], mask, destination);
        ref ulong table = ref MemoryMarshal.GetArrayDataReference(_slots);
        for (int i = from; i < destination.Length; i++)
        {
            destination[i] = !mask.IsValid(i) ? Trilean.Unknown
                : Holds(ref table, FloatKey(double.CreateTruncating(values[i]))) ? Trilean.True
                : _miss;
        }
    }

    /// <summary>The double a key of <see cref="FloatKey"/> stands for: the fold undone, zero for zero.</summary>
    private static double FromFloatKey(ulong key) =>
        key == 0 ? 0 : BitConverter.UInt64BitsToDouble((key & 0xFFFF_FFFF_0000_0000UL) | ((key ^ (key >> 32)) & 0xFFFF_FFFFUL));

    /// <summary>The rows past the last whole block of <see cref="Lanes"/>, fewer than 64, probed one at a time.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Rest<TValue>(ReadOnlySpan<TValue> values, ValidityMask mask, Span<byte> destination, int from)
        where TValue : unmanaged, IBinaryInteger<TValue>
    {
        ref ulong table = ref MemoryMarshal.GetArrayDataReference(_slots);
        for (int i = from; i < destination.Length; i++)
        {
            destination[i] = !mask.IsValid(i) ? Trilean.Unknown
                : Holds(ref table, ulong.CreateTruncating(values[i])) ? Trilean.True
                : _miss;
        }
    }

    /// <summary>
    /// The states of whole blocks of 64 rows, each 512-bit vector of rows compared with each key:
    /// the matches' masks gathered into a word, the word spread back to a byte a row.
    /// </summary>
    /// <returns>The rows answered, a multiple of 64; the rest are the caller's.</returns>
    /// <remarks>
    /// The keys are compared in the column's type, so a key the type cannot hold is dropped: its
    /// truncation would match a row the key does not equal, and no row equals the key itself. A
    /// null row is compared like any other and its state replaced by unknown, which the no-match
    /// state may be too when a candidate was null.
    /// </remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private int Lanes<TValue>(ReadOnlySpan<TValue> values, ReadOnlySpan<TValue> keys, ValidityMask mask, Span<byte> destination)
        where TValue : unmanaged
    {
        int count = keys.Length;
        int rows = destination.Length;
        bool wide = WordBytes.IsAccelerated && Vector512<TValue>.IsSupported;
        bool half = !wide && Vector256.IsHardwareAccelerated && Vector256<TValue>.IsSupported;
        WordBytes spread = wide ? WordBytes.Create() : default;
        ref TValue from = ref MemoryMarshal.GetReference(values);
        ref TValue key0 = ref MemoryMarshal.GetReference(keys);
        ref byte into = ref MemoryMarshal.GetReference(destination);
        ulong missUnknown = _miss == Trilean.Unknown ? ulong.MaxValue : 0;
        ReadOnlySpan<byte> bits = mask.Bits;
        int offset = mask.BitOffset;
        bool allValid = mask.AllValid;
        int i = 0;
        for (; i <= rows - 64; i += 64)
        {
            ref TValue at = ref Unsafe.Add(ref from, i);
            ulong hits = wide ? Hits512(ref at, ref key0, count) : half ? Hits256(ref at, ref key0, count) : Hits128(ref at, ref key0, count);

            // A match is true and a valid miss the no-match state; a null row is unknown whatever
            // it held. Unknown is 2, so its ones are doubled.
            ulong valid = allValid ? ulong.MaxValue : BitWords.Load(bits, offset + i);
            ulong unknownRows = ~valid | (~hits & missUnknown);
            if (wide)
            {
                Vector512<byte> unknown = spread.Ones(unknownRows);
                (spread.Ones(hits & valid) | (unknown + unknown)).StoreUnsafe(ref into, (nuint)i);
            }
            else
            {
                // Where AVX-512 is not: the word spread sixteen rows a 128-bit shuffle.
                WordBytes.Store128(hits & valid, unknownRows, ref Unsafe.Add(ref into, i));
            }
        }

        return i;
    }

    /// <summary>The rows of 64 from <paramref name="at"/> that equal one of the <paramref name="count"/> keys, over 512-bit vectors.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Hits512<TValue>(ref TValue at, ref TValue key0, int count)
        where TValue : unmanaged
    {
        ulong hits = 0;
        for (int row = 0; row < 64; row += Vector512<TValue>.Count)
        {
            Vector512<TValue> block = Vector512.LoadUnsafe(ref at, (nuint)row);
            Vector512<TValue> any = Vector512<TValue>.Zero;
            for (int k = 0; k < count; k++)
            {
                any |= Vector512.Equals(block, Vector512.Create(Unsafe.Add(ref key0, k)));
            }

            hits |= any.ExtractMostSignificantBits() << row;
        }

        return hits;
    }

    /// <summary>As <see cref="Hits512"/>, over 256-bit vectors.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Hits256<TValue>(ref TValue at, ref TValue key0, int count)
        where TValue : unmanaged
    {
        ulong hits = 0;
        for (int row = 0; row < 64; row += Vector256<TValue>.Count)
        {
            Vector256<TValue> block = Vector256.LoadUnsafe(ref at, (nuint)row);
            Vector256<TValue> any = Vector256<TValue>.Zero;
            for (int k = 0; k < count; k++)
            {
                any |= Vector256.Equals(block, Vector256.Create(Unsafe.Add(ref key0, k)));
            }

            hits |= (ulong)any.ExtractMostSignificantBits() << row;
        }

        return hits;
    }

    /// <summary>As <see cref="Hits512"/>, over 128-bit vectors.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Hits128<TValue>(ref TValue at, ref TValue key0, int count)
        where TValue : unmanaged
    {
        ulong hits = 0;
        for (int row = 0; row < 64; row += Vector128<TValue>.Count)
        {
            Vector128<TValue> block = Vector128.LoadUnsafe(ref at, (nuint)row);
            Vector128<TValue> any = Vector128<TValue>.Zero;
            for (int k = 0; k < count; k++)
            {
                any |= Vector128.Equals(block, Vector128.Create(Unsafe.Add(ref key0, k)));
            }

            hits |= (ulong)any.ExtractMostSignificantBits() << row;
        }

        return hits;
    }
}
