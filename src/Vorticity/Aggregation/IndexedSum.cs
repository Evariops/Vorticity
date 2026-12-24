using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Vorticity.Aggregating;

/// <summary>
/// A sum of doubles that is the same bits whatever the order of its values and the cut of its rows:
/// an indexed sum (Demmel and Nguyen; Ahrens, Demmel and Nguyen's ReproBLAS). Bins sit on one grid of
/// exponents for every sum, bin <c>j</c>'s unit <c>2^(27j − 1074)</c>, and three are kept: the bin
/// the largest value calls for and the two below, at least 53 bits under that value. A value is
/// split from the top bin down by rounding at each unit, the pre-rounding of an extractor
/// <c>1.5 · 2^52</c> units wide, each part an integer of its bin's unit read off the rounded bits.
/// A bin above a value takes nothing of it, so a value's parts do not depend on when the top moved,
/// and a bin is the exact sum of its parts, in a long. The answer is the bins' exact total, rounded
/// once.
/// </summary>
/// <remarks>
/// <para>
/// A top that moves up drops the bins it leaves below the three, which a final top that high would
/// not keep either; nothing ever carries from one bin into another, which a drop after it would
/// make depend on the order. The top is each sum's own, from its own values: a group of small
/// values keeps its precision beside a group of large ones.
/// </para>
/// <para>
/// A part is at most 2^26 units, so a sum takes 2^36 values, some 69 billion, in one group or one
/// scan, and throws <see cref="OverflowException"/> past them rather than lose its exactness.
/// Thirty-two bytes a group: three bins and a word for the count, the top and the infinities met. The
/// engine takes it where a source proves its rows within those values, and
/// <see cref="WideIndexedSum"/>, which settles the bins into high parts kept apart, elsewhere.
/// </para>
/// <para>
/// A NaN is skipped, as the statistics skip it; an infinity is counted and marks the sum, which is
/// that infinity, or NaN when both are met, as IEEE 754 gives.
/// </para>
/// </remarks>
internal struct IndexedSum : IFloatSumState<IndexedSum>
{
    /// <summary>The values a chunk of a dense span is checked and split by at once.</summary>
    internal const int Chunk = 2048;

    private const int Width = 27;
    private const int Lowest = -1074;
    private const int MinTop = 2;
    private const int MaxTop = 77;

    // From this top up an extractor passes the doubles: the values are split scaled down by
    // 2^(-27 · 4), four bins lower, where the parts are the same integers.
    private const int HugeTop = 76;

    /// <summary>The top from which values are split scaled, past the doubles' extractors.</summary>
    internal const int SplitScaledTop = HugeTop;
    private const int HugeBins = 4;

    private const int TopShift = 48;
    private const long CountMask = (1L << TopShift) - 1;
    private const long TopMask = 0x7FL << TopShift;
    private const long PositiveInfinity = 1L << 56;
    private const long NegativeInfinity = 1L << 57;

    /// <summary>The values a sum takes: each adds a part of at most 2^26 to a bin, which stays a long, times a weight.</summary>
    internal const long Endurance = 1L << 36;

    private static readonly double HugeScale = Math.ScaleB(1.0, -Width * HugeBins);

    // By bin: the extractor 1.5 · 2^52 units wide, its bits; zero past the doubles.
    private static readonly double[] Sigma = Extractors();
    private static readonly long[] SigmaBits = Array.ConvertAll(Sigma, BitConverter.DoubleToInt64Bits);

    // By top: the magnitude a value must stay below, half the unit of the bin above; zero for no
    // top yet and for the tops split scaled, which every value then reaches through the slow path.
    private static readonly double[] Limit = Limits();

    // The bins from the top down, then the word of the count: the order a fold adds the four of them at once in.
    internal long M0;
    internal long M1;
    internal long M2;

    // The values counted, the top bin above bit 48, the infinities met above bit 56.
    internal long Meta;

    /// <summary>The values summed: every one but the NaN.</summary>
    public readonly long Count => Meta & CountMask;

    /// <summary>The parts of a meta word <paramref name="meta"/>: the values it counts, its top, and the infinities met as two bits.</summary>
    internal static (long Count, int Top, int Infinities) PartsOf(long meta) =>
        (meta & CountMask, (int)((meta & TopMask) >>> TopShift), (int)((meta >>> 56) & 3));

    /// <summary>The meta word of the parts <see cref="PartsOf"/> gives.</summary>
    internal static long MetaOf(long count, int top, int infinities) => count | ((long)top << TopShift) | ((long)infinities << 56);

    /// <summary>
    /// <paramref name="meta"/>, a sum's word of count, top and infinities read from bytes, held to what a sum writes: a
    /// top among the bins the extractors' tables hold, a count within <see cref="Endurance"/>, no bit past the flags.
    /// A state a file or a partial gives is adopted whole by a merge, and rows folded in after read the tables at its top,
    /// by reference: a top past them read past the tables.
    /// </summary>
    /// <exception cref="Vorticity.VortexFormatException">The word is not one a sum writes.</exception>
    internal static long CheckedMeta(long meta)
    {
        long top = (meta & TopMask) >>> TopShift;
        long count = meta & CountMask;
        if (top > MaxTop || count > Endurance || (meta & ~(CountMask | TopMask | PositiveInfinity | NegativeInfinity)) != 0)
        {
            throw new Vorticity.VortexFormatException($"A float sum's state names bin {top} and {count} values, past the {MaxTop} bins and {Endurance} values a sum holds.");
        }

        return meta;
    }

    /// <summary>The bin the largest value called for, the highest of the three; 0 before the first finite value.</summary>
    internal readonly int Top => (int)((Meta & TopMask) >>> TopShift);

    /// <summary>The sum, rounded once from the bins' exact total.</summary>
    public readonly double Value
    {
        get
        {
            long infinities = Meta & (PositiveInfinity | NegativeInfinity);
            if (infinities != 0)
            {
                return infinities == PositiveInfinity ? double.PositiveInfinity : infinities == NegativeInfinity ? double.NegativeInfinity : double.NaN;
            }

            int top = Top;
            if (top == 0)
            {
                return 0;
            }

            // The bins' total in two words, each bin sign-extended and shifted into place, added with
            // their carries: the shifts of an Int128 were calls to its operators.
            ulong low = (ulong)M0 << (2 * Width);
            ulong high = (ulong)(M0 >> (64 - (2 * Width)));
            Add(ref high, ref low, (ulong)(M1 >> (64 - Width)), (ulong)M1 << Width);
            Add(ref high, ref low, (ulong)(M2 >> 63), (ulong)M2);
            return Round(high, low, (Width * (top - 2)) + Lowest);
        }
    }

    /// <summary>
    /// The sum with the high parts <see cref="WideIndexedSum"/> keeps apart added back to the bins, each a
    /// count of 2^56 units of its bin, the top bin's first: rounded once from the exact total, which stays
    /// within 2^126 while each bin's stays within 2^72.
    /// </summary>
    internal readonly double ValueWith(long high0, long high1, long high2)
    {
        int top = Top;
        if ((Meta & (PositiveInfinity | NegativeInfinity)) != 0 || top == 0)
        {
            return Value;
        }

        Int128 b0 = ((Int128)high0 << 56) + M0;
        Int128 b1 = ((Int128)high1 << 56) + M1;
        Int128 b2 = ((Int128)high2 << 56) + M2;
        return Round((b0 << (2 * Width)) + (b1 << Width) + b2, (Width * (top - 2)) + Lowest);
    }

    /// <summary>Adds the word pair (<paramref name="addHigh"/>, <paramref name="addLow"/>) to (<paramref name="high"/>, <paramref name="low"/>), the low word's carry into the high.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Add(ref ulong high, ref ulong low, ulong addHigh, ulong addLow)
    {
        ulong sum = low + addLow;
        high += addHigh + (sum < low ? 1UL : 0UL);
        low = sum;
    }

    /// <summary>
    /// The value of the two's complement total (<paramref name="high"/>, <paramref name="low"/>) units of
    /// <c>2^exponent</c>, rounded to the nearest double, ties to even, as <see cref="Round(Int128, int)"/>:
    /// in words while fewer than 64 bits are dropped, the round bit and the bits below it read off the
    /// low word; through the 128-bit rounding past them.
    /// </summary>
    internal static double Round(ulong high, ulong low, int exponent)
    {
        if ((high | low) == 0)
        {
            return 0;
        }

        bool negative = (long)high < 0;
        if (negative)
        {
            low = ~low + 1;
            high = ~high + (low == 0 ? 1UL : 0UL);
        }

        int length = high != 0 ? 128 - BitOperations.LeadingZeroCount(high) : 64 - BitOperations.LeadingZeroCount(low);
        int leading = length - 1 + exponent;
        int drop = Math.Max(leading - 52, Lowest) - exponent;
        ulong kept;
        if (drop <= 0)
        {
            // At most 53 bits: the low word holds them all, exact as a double.
            kept = low;
        }
        else if (drop < 64)
        {
            kept = (low >> drop) | (high << (64 - drop));
            ulong round = (low >> (drop - 1)) & 1;
            ulong below = low & ((1UL << (drop - 1)) - 1);
            if (round != 0 && (below != 0 || (kept & 1) != 0))
            {
                kept++;
            }

            exponent += drop;
        }
        else
        {
            double wide = Round(new Int128(high, low), exponent);
            return negative ? -wide : wide;
        }

        double result = Math.ScaleB((double)kept, exponent);
        return negative ? -result : result;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Add(double value)
    {
        int top = Top;
        if (!(Math.Abs(value) < Limit[top]))
        {
            AddSlow(value);
            return;
        }

        if ((++Meta & CountMask) > Endurance)
        {
            throw Outgrown();
        }

        Deposit(value, top);
    }

    /// <summary>
    /// A value split once into its parts in the bins its own top calls for, which <see cref="Add(in Split)"/> adds to any sum
    /// whose top lies at or above that top: a bin above a value takes nothing of it, so a sum of a higher top keeps the same
    /// parts, moved down, as <see cref="Add(double)"/> would split them. Several sums that take the same value, the groups of
    /// several columns a row falls in, split it once.
    /// </summary>
    /// <param name="Value">The value.</param>
    /// <param name="Top">The bin it calls for; 0 for a value only <see cref="Add(double)"/> takes: a NaN, an infinity, or one past the extractors.</param>
    /// <param name="P0">Its part in bin <paramref name="Top"/>.</param>
    /// <param name="P1">Its part in the bin below.</param>
    /// <param name="P2">Its part in the bin below that.</param>
    internal readonly record struct Split(double Value, int Top, long P0, long P1, long P2);

    /// <summary>Splits <paramref name="value"/> into its parts in the bins its own top calls for (<see cref="Split"/>).</summary>
    internal static Split SplitOf(double value)
    {
        double magnitude = Math.Abs(value);
        if (!(magnitude < Limit[HugeTop - 1]))
        {
            return new Split(value, 0, 0, 0, 0);
        }

        int top = Needed(magnitude);
        ref double sigma = ref MemoryMarshal.GetArrayDataReference(Sigma);
        ref long bits = ref MemoryMarshal.GetArrayDataReference(SigmaBits);
        double s = Unsafe.Add(ref sigma, top);
        double y = s + value;
        long p0 = BitConverter.DoubleToInt64Bits(y) - Unsafe.Add(ref bits, top);
        double r = value - (y - s);
        s = Unsafe.Add(ref sigma, top - 1);
        y = s + r;
        long p1 = BitConverter.DoubleToInt64Bits(y) - Unsafe.Add(ref bits, top - 1);
        r -= y - s;
        long p2 = BitConverter.DoubleToInt64Bits(Unsafe.Add(ref sigma, top - 2) + r) - Unsafe.Add(ref bits, top - 2);
        return new Split(value, top, p0, p1, p2);
    }

    /// <summary>Folds a value split by <see cref="SplitOf"/>: its parts, moved down to the sum's top, or the value itself when the top must rise.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void Add(in Split split)
    {
        int top = Top;
        if (top < split.Top || split.Top == 0)
        {
            Add(split.Value);
            return;
        }

        if ((++Meta & CountMask) > Endurance)
        {
            throw Outgrown();
        }

        switch (top - split.Top)
        {
            case 0:
                M0 += split.P0;
                M1 += split.P1;
                M2 += split.P2;
                break;
            case 1:
                M1 += split.P0;
                M2 += split.P1;
                break;
            case 2:
                M2 += split.P0;
                break;
            default:
                break;
        }
    }

    /// <summary>Folds <paramref name="count"/> values equal to <paramref name="value"/>: a run, a constant, a dictionary entry.</summary>
    public void AddWeighted(double value, long count)
    {
        if (double.IsNaN(value))
        {
            return;
        }

        Counted(count);
        if (double.IsInfinity(value))
        {
            Meta |= value > 0 ? PositiveInfinity : NegativeInfinity;
            return;
        }

        int top = Raise(Math.Abs(value));
        if (top >= HugeTop)
        {
            value *= HugeScale;
            top -= HugeBins;
        }

        // Each part times the count: at most 2^26 times what the endurance leaves, exact in a long.
        ref double sigma = ref MemoryMarshal.GetArrayDataReference(Sigma);
        ref long bits = ref MemoryMarshal.GetArrayDataReference(SigmaBits);
        double s = Unsafe.Add(ref sigma, top);
        double y = s + value;
        M0 += (BitConverter.DoubleToInt64Bits(y) - Unsafe.Add(ref bits, top)) * count;
        double r = value - (y - s);
        s = Unsafe.Add(ref sigma, top - 1);
        y = s + r;
        M1 += (BitConverter.DoubleToInt64Bits(y) - Unsafe.Add(ref bits, top - 1)) * count;
        r -= y - s;
        M2 += (BitConverter.DoubleToInt64Bits(Unsafe.Add(ref sigma, top - 2) + r) - Unsafe.Add(ref bits, top - 2)) * count;
    }

    /// <summary>
    /// Folds a dense span, a chunk at a time: split in vector lanes with the extractors of the sum's top, which
    /// takes nearly every chunk once the first has set it, or, a value of the chunk calling for a higher top,
    /// with those its largest magnitude calls for; a chunk holding a NaN or an infinity is folded a value at a
    /// time. The parts are the ones a value at a time gives.
    /// </summary>
    /// <remarks>
    /// Whether the top takes a chunk is met as it is split: its largest magnitude read first, a pass of its own whose
    /// every step waits for the maximum before it, cost more than the split.
    /// </remarks>
    public void AddSpan(ReadOnlySpan<double> values)
    {
        for (int start = 0; start < values.Length; start += Chunk)
        {
            ReadOnlySpan<double> chunk = values.Slice(start, Math.Min(Chunk, values.Length - start));
            if (Top is >= MinTop and < HugeTop and int set && TryDepositSpan(chunk, set))
            {
                Counted(chunk.Length);
                continue;
            }

            if (!TryMagnitude(chunk, out double largest))
            {
                foreach (double value in chunk)
                {
                    Add(value);
                }

                continue;
            }

            int top = Raise(largest);
            Counted(chunk.Length);
            if (top >= HugeTop)
            {
                foreach (double value in chunk)
                {
                    Deposit(value * HugeScale, top - HugeBins);
                }

                continue;
            }

            _ = TryDepositSpan(chunk, top);
        }
    }

    /// <summary>Takes back <paramref name="count"/> values counted that were not values: the zeros standing for rows left out.</summary>
    internal void Uncount(long count) => Meta -= count;

    /// <summary>
    /// Takes out <paramref name="taken"/>, the sum of some of this sum's values: its bins lined up under this top and
    /// subtracted, which leaves the other values' parts as their own sum holds them when a value that calls for this top
    /// stays, which every value taken out calling for a lower one proves, or the caller. False, nothing changed, when that
    /// is not proven, or an infinity was taken out, or more values than this sum holds.
    /// </summary>
    /// <param name="taken">The sum of the values taken out.</param>
    /// <param name="topStays">
    /// Whether the caller knows a value of the largest magnitude stays: the least and the greatest of the sum's values
    /// both remain.
    /// </param>
    internal bool TryTakeOut(in IndexedSum taken, bool topStays = false)
    {
        int top = Top;
        int theirs = taken.Top;
        if (taken.Count == 0)
        {
            return true;
        }

        if ((taken.Meta & (PositiveInfinity | NegativeInfinity)) != 0 || taken.Count > Count || top == 0 || top >= SplitScaledTop
            || theirs > top || (theirs == top && !topStays))
        {
            return false;
        }

        if (theirs != 0)
        {
            IndexedSum lined = taken;
            lined.Shift(top);
            M0 -= lined.M0;
            M1 -= lined.M1;
            M2 -= lined.M2;
        }

        Meta -= taken.Count;
        return true;
    }

    /// <summary>Folds another sum: the higher top for both, the bins added.</summary>
    public void Merge(in IndexedSum other)
    {
        // An empty sum takes the other whole: its count, its top, its infinities and its bins are what the
        // fold would give, with no shift. Nearly every group of db-benchmark's q10 merges into an empty
        // one, 9 % of its cycles at fourteen lanes.
        if (Meta == 0)
        {
            this = other;
            return;
        }

        IndexedSum theirs = other;
        Counted(theirs.Count);
        int mine = Top;
        int top = theirs.Top;
        if (top > mine)
        {
            Shift(top);
        }
        else if (top != 0 && mine > top)
        {
            theirs.Shift(mine);
        }

        if (top != 0)
        {
            M0 += theirs.M0;
            M1 += theirs.M1;
            M2 += theirs.M2;
        }

        Meta |= theirs.Meta & (PositiveInfinity | NegativeInfinity);
    }

    /// <summary>The value of <paramref name="total"/> units of <c>2^exponent</c>, rounded to the nearest double, ties to even.</summary>
    internal static double Round(Int128 total, int exponent)
    {
        if (total == Int128.Zero)
        {
            return 0;
        }

        bool negative = total < Int128.Zero;
        UInt128 magnitude = negative ? (UInt128)(-total) : (UInt128)total;
        int length = 128 - (int)UInt128.LeadingZeroCount(magnitude);

        // The lowest bit a double keeps there: 52 below the leading one, never below 2^-1074.
        int leading = length - 1 + exponent;
        int drop = Math.Max(leading - 52, Lowest) - exponent;
        UInt128 kept = magnitude;
        if (drop > 0)
        {
            kept = drop >= 128 ? UInt128.Zero : magnitude >> drop;
            UInt128 rest = drop >= 128 ? magnitude : magnitude & ((UInt128.One << drop) - UInt128.One);
            UInt128 half = drop > 128 ? UInt128.MaxValue : UInt128.One << (drop - 1);
            if (rest > half || (rest == half && (kept & UInt128.One) == UInt128.One))
            {
                kept++;
            }

            exponent += drop;
        }

        // At most 2^53 now, exact as a double; the scale is exact unless it passes the largest double.
        double result = Math.ScaleB((double)(ulong)kept, exponent);
        return negative ? -result : result;
    }

    private static OverflowException Outgrown() =>
        new OverflowException($"A float sum takes {Endurance} values at most, in one group or one scan: past them its bins would lose their exactness.");

    private static double[] Extractors()
    {
        double[] sigma = new double[MaxTop + 1];
        for (int bin = 0; bin < sigma.Length; bin++)
        {
            int exponent = 52 + (Width * bin) + Lowest;
            sigma[bin] = exponent <= 1023 ? 1.5 * Math.ScaleB(1.0, exponent) : 0;
        }

        return sigma;
    }

    private static double[] Limits()
    {
        double[] limit = new double[MaxTop + 1];
        for (int top = MinTop; top < HugeTop; top++)
        {
            limit[top] = Math.ScaleB(1.0, (Width * top) + Lowest + Width - 1);
        }

        return limit;
    }

    /// <summary>
    /// The top a magnitude calls for: the lowest whose limit, <c>2^(27 · top − 1048)</c>, the whole
    /// binade of the magnitude stays below. The binade read off the exponent's bits, or for a subnormal
    /// off its highest bit, as <see cref="Math.ILogB"/> gives it, which is a call.
    /// </summary>
    internal static int Needed(double magnitude)
    {
        if (magnitude == 0)
        {
            return MinTop;
        }

        ulong bits = (ulong)BitConverter.DoubleToInt64Bits(magnitude);
        int biased = (int)(bits >> 52);
        int binade = biased != 0 ? biased - 1023 : 63 - BitOperations.LeadingZeroCount(bits) + Lowest;
        int bound = binade + 1 - (Lowest + Width - 1);
        return Math.Max(MinTop, (bound + Width - 1) / Width);
    }

    /// <summary>
    /// The largest magnitude of <paramref name="values"/>, false when one of them is a NaN or an
    /// infinity.
    /// </summary>
    private static bool TryMagnitude(ReadOnlySpan<double> values, out double largest)
    {
        int i = 0;
        double best = 0;
        if (Vector.IsHardwareAccelerated && values.Length >= Vector<double>.Count)
        {
            Vector<double> most = Vector<double>.Zero;
            Vector<long> finite = Vector<long>.AllBitsSet;
            Vector<double> infinity = new Vector<double>(double.PositiveInfinity);
            ref double first = ref MemoryMarshal.GetReference(values);
            for (; i <= values.Length - Vector<double>.Count; i += Vector<double>.Count)
            {
                Vector<double> magnitude = Vector.Abs(Vector.LoadUnsafe(ref first, (nuint)i));
                finite &= Vector.LessThan(magnitude, infinity);
                most = Vector.Max(most, magnitude);
            }

            if (!Vector.EqualsAll(finite, Vector<long>.AllBitsSet))
            {
                largest = 0;
                return false;
            }

            for (int lane = 0; lane < Vector<double>.Count; lane++)
            {
                best = Math.Max(best, most[lane]);
            }
        }

        for (; i < values.Length; i++)
        {
            double magnitude = Math.Abs(values[i]);
            if (!(magnitude < double.PositiveInfinity))
            {
                largest = 0;
                return false;
            }

            best = Math.Max(best, magnitude);
        }

        largest = best;
        return true;
    }

    private void AddSlow(double value)
    {
        if (double.IsNaN(value))
        {
            return;
        }

        Counted(1);
        if (double.IsInfinity(value))
        {
            Meta |= value > 0 ? PositiveInfinity : NegativeInfinity;
            return;
        }

        int top = Raise(Math.Abs(value));
        if (top >= HugeTop)
        {
            Deposit(value * HugeScale, top - HugeBins);
        }
        else
        {
            Deposit(value, top);
        }
    }

    private void Counted(long count)
    {
        if (Count + count > Endurance)
        {
            throw Outgrown();
        }

        Meta += count;
    }

    /// <summary>The top once <paramref name="magnitude"/> is in: this one, or the one it calls for, the bins moved up to it.</summary>
    private int Raise(double magnitude)
    {
        int top = Top;
        int needed = Needed(magnitude);
        if (needed > top)
        {
            Shift(needed);
            return needed;
        }

        return top;
    }

    /// <summary>Moves the bins up to <paramref name="top"/>; those left below the three fall out.</summary>
    private void Shift(int top)
    {
        int now = Top;
        if (now != 0)
        {
            int steps = Math.Min(top - now, 3);
            for (int step = 0; step < steps; step++)
            {
                M2 = M1;
                M1 = M0;
                M0 = 0;
            }
        }

        Meta = (Meta & ~TopMask) | ((long)top << TopShift);
    }

    /// <summary>Splits one value into the three bins from <paramref name="top"/> down.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Deposit(double value, int top)
    {
        ref double sigma = ref MemoryMarshal.GetArrayDataReference(Sigma);
        ref long bits = ref MemoryMarshal.GetArrayDataReference(SigmaBits);
        double s = Unsafe.Add(ref sigma, top);
        double y = s + value;
        M0 += BitConverter.DoubleToInt64Bits(y) - Unsafe.Add(ref bits, top);
        double r = value - (y - s);
        s = Unsafe.Add(ref sigma, top - 1);
        y = s + r;
        M1 += BitConverter.DoubleToInt64Bits(y) - Unsafe.Add(ref bits, top - 1);
        r -= y - s;
        M2 += BitConverter.DoubleToInt64Bits(Unsafe.Add(ref sigma, top - 2) + r) - Unsafe.Add(ref bits, top - 2);
    }

    /// <summary>
    /// Splits a chunk in vector lanes, unless one of its values lies at or past the limit of <paramref name="top"/>, a NaN or
    /// an infinity among them: false then, nothing added. A lane sums the rounded bits themselves, wrapping, and the
    /// extractors' bits come off once a chunk: exact modulo 2^64, where each bin's true sum lies.
    /// </summary>
    private bool TryDepositSpan(ReadOnlySpan<double> values, int top)
    {
        // A magnitude's bits order as the magnitude does, a NaN's past an infinity's: less than the limit's when their
        // difference is negative, the sign the lanes keep of every value's.
        double limit = Limit[top];
        int i = 0;
        long m0 = 0;
        long m1 = 0;
        long m2 = 0;
        ref double first = ref MemoryMarshal.GetReference(values);
        if (Vector512.IsHardwareAccelerated && values.Length >= Vector512<double>.Count)
        {
            Vector512<double> s0 = Vector512.Create(Sigma[top]);
            Vector512<double> s1 = Vector512.Create(Sigma[top - 1]);
            Vector512<double> s2 = Vector512.Create(Sigma[top - 2]);
            Vector512<long> magnitude = Vector512.Create(long.MaxValue);
            Vector512<long> limits = Vector512.Create(BitConverter.DoubleToInt64Bits(limit));
            Vector512<long> below = Vector512<long>.AllBitsSet;
            Vector512<long> a0 = Vector512<long>.Zero;
            Vector512<long> a1 = Vector512<long>.Zero;
            Vector512<long> a2 = Vector512<long>.Zero;
            for (; i <= values.Length - Vector512<double>.Count; i += Vector512<double>.Count)
            {
                Vector512<double> x = Vector512.LoadUnsafe(ref first, (nuint)i);
                below &= (x.AsInt64() & magnitude) - limits;
                Vector512<double> y = s0 + x;
                a0 += y.AsInt64();
                Vector512<double> r = x - (y - s0);
                y = s1 + r;
                a1 += y.AsInt64();
                r -= y - s1;
                a2 += (s2 + r).AsInt64();
            }

            if (Vector512.GreaterThanOrEqualAny(below, Vector512<long>.Zero))
            {
                return false;
            }

            (m0, m1, m2) = (Vector512.Sum(a0), Vector512.Sum(a1), Vector512.Sum(a2));
        }
        else if (Vector.IsHardwareAccelerated && values.Length >= Vector<double>.Count)
        {
            Vector<double> s0 = new Vector<double>(Sigma[top]);
            Vector<double> s1 = new Vector<double>(Sigma[top - 1]);
            Vector<double> s2 = new Vector<double>(Sigma[top - 2]);
            Vector<long> magnitude = new Vector<long>(long.MaxValue);
            Vector<long> limits = new Vector<long>(BitConverter.DoubleToInt64Bits(limit));
            Vector<long> below = Vector<long>.AllBitsSet;
            Vector<long> a0 = Vector<long>.Zero;
            Vector<long> a1 = Vector<long>.Zero;
            Vector<long> a2 = Vector<long>.Zero;
            for (; i <= values.Length - Vector<double>.Count; i += Vector<double>.Count)
            {
                Vector<double> x = Vector.LoadUnsafe(ref first, (nuint)i);
                below &= (Vector.AsVectorInt64(x) & magnitude) - limits;
                Vector<double> y = s0 + x;
                a0 += Vector.AsVectorInt64(y);
                Vector<double> r = x - (y - s0);
                y = s1 + r;
                a1 += Vector.AsVectorInt64(y);
                r -= y - s1;
                a2 += Vector.AsVectorInt64(s2 + r);
            }

            if (Vector.GreaterThanOrEqualAny(below, Vector<long>.Zero))
            {
                return false;
            }

            (m0, m1, m2) = (Vector.Sum(a0), Vector.Sum(a1), Vector.Sum(a2));
        }

        for (int row = i; row < values.Length; row++)
        {
            if (!(Math.Abs(values[row]) < limit))
            {
                return false;
            }
        }

        unchecked
        {
            M0 += m0 - (i * SigmaBits[top]);
            M1 += m1 - (i * SigmaBits[top - 1]);
            M2 += m2 - (i * SigmaBits[top - 2]);
        }

        for (; i < values.Length; i++)
        {
            Deposit(values[i], top);
        }

        return true;
    }

    /// <summary>
    /// Folds the rows [<paramref name="start"/>, <paramref name="end"/>) of <paramref name="values"/> into the
    /// sums of their groups, <paramref name="states"/>: the window's largest magnitude calls for a top, whose
    /// extractors stay in registers. A row whose group sits at that top is split with them, four rows at once with
    /// AVX2, its group read for its bins alone; a group that holds no value yet takes its first at the top the value
    /// calls for; any other row is folded as <see cref="Add(double)"/> folds it. A window with a NaN or an infinity, or
    /// that calls for a top split scaled, is folded a row at a time. The parts are those Add gives.
    /// </summary>
    /// <remarks>
    /// Add reads the group's top, then its extractors by it, then splits the value: a chain from the group's
    /// state through seven additions to its bins, which a row whose group a row still in flight holds
    /// waits for whole. A hundred groups took ≈ 12 cycles a value (vortex-queries --micro floatsum). Here
    /// the split does not wait on the group: only the three bins and the count do, one vector of the four
    /// words a sum is, loaded, added to and stored once a row.
    /// </remarks>
    /// <returns>The rows folded as Add folds them: groups at another top than the window's.</returns>
    internal static int Fold(StateView<IndexedSum> states, ReadOnlySpan<int> groups, ReadOnlySpan<double> values, int start, int end)
    {
        int top = TopOf(states, groups, values, start, end);
        if (top is < MinTop or >= HugeTop)
        {
            for (int row = start; row < end; row++)
            {
                states[groups[row]].Add(values[row]);
            }

            return end - start;
        }

        // The group's top and count read at once: their difference from the top's, unsigned, is the count
        // when the group sits at the top, past the endurance otherwise. A value at or past the top's limit,
        // a NaN or an infinity among them, is folded as Add folds it.
        long topBits = (long)top << TopShift;
        double limit = Limit[top];
        double s0 = Sigma[top];
        double s1 = Sigma[top - 1];
        double s2 = Sigma[top - 2];
        long b0 = SigmaBits[top];
        long b1 = SigmaBits[top - 1];
        long b2 = SigmaBits[top - 2];
        nint offset = states.Offset;
        ref int groupOf = ref MemoryMarshal.GetReference(groups);
        ref double valueOf = ref MemoryMarshal.GetReference(values);
        int added = 0;
        int at = start;
        if (Avx2.IsSupported)
        {
            Vector256<double> v0 = Vector256.Create(s0);
            Vector256<double> v1 = Vector256.Create(s1);
            Vector256<double> v2 = Vector256.Create(s2);
            Vector256<long> w0 = Vector256.Create(b0);
            Vector256<long> w1 = Vector256.Create(b1);
            Vector256<long> w2 = Vector256.Create(b2);
            Vector256<double> limits = Vector256.Create(limit);
            for (; at <= end - Vector256<double>.Count; at += Vector256<double>.Count)
            {
                Vector256<double> x = Vector256.LoadUnsafe(ref valueOf, (nuint)at);
                if (!Vector256.LessThanAll(Vector256.Abs(x), limits))
                {
                    for (int row = at; row < at + Vector256<double>.Count; row++)
                    {
                        added += AddApart(ref Unsafe.As<byte, IndexedSum>(ref Unsafe.AddByteOffset(ref states.Record(Unsafe.Add(ref groupOf, row)), offset)), Unsafe.Add(ref valueOf, row), top);
                    }

                    continue;
                }

                Vector256<double> y = v0 + x;
                Vector256<long> p0 = y.AsInt64() - w0;
                Vector256<double> r = x - (y - v0);
                y = v1 + r;
                Vector256<long> p1 = y.AsInt64() - w1;
                r -= y - v1;
                Vector256<long> p2 = (v2 + r).AsInt64() - w2;

                // Each row's parts and its count of one side by side, as its group's sum holds them.
                Vector256<long> even = Avx2.UnpackLow(p0, p1);
                Vector256<long> odd = Avx2.UnpackHigh(p0, p1);
                Vector256<long> evenOne = Avx2.UnpackLow(p2, Vector256<long>.One);
                Vector256<long> oddOne = Avx2.UnpackHigh(p2, Vector256<long>.One);
                added += AddParts(ref states.Record(Unsafe.Add(ref groupOf, at)), offset, Avx2.Permute2x128(even, evenOne, 0x20), topBits, ref valueOf, at, top);
                added += AddParts(ref states.Record(Unsafe.Add(ref groupOf, at + 1)), offset, Avx2.Permute2x128(odd, oddOne, 0x20), topBits, ref valueOf, at + 1, top);
                added += AddParts(ref states.Record(Unsafe.Add(ref groupOf, at + 2)), offset, Avx2.Permute2x128(even, evenOne, 0x31), topBits, ref valueOf, at + 2, top);
                added += AddParts(ref states.Record(Unsafe.Add(ref groupOf, at + 3)), offset, Avx2.Permute2x128(odd, oddOne, 0x31), topBits, ref valueOf, at + 3, top);
            }
        }

        for (; at < end; at++)
        {
            double value = Unsafe.Add(ref valueOf, at);
            ref IndexedSum sum = ref Unsafe.As<byte, IndexedSum>(ref Unsafe.AddByteOffset(ref states.Record(Unsafe.Add(ref groupOf, at)), offset));
            long meta = sum.Meta;
            if (((ulong)((meta & (TopMask | CountMask)) - topBits) < Endurance) & (Math.Abs(value) < limit))
            {
                sum.Meta = meta + 1;
                double y = s0 + value;
                sum.M0 += BitConverter.DoubleToInt64Bits(y) - b0;
                double r = value - (y - s0);
                y = s1 + r;
                sum.M1 += BitConverter.DoubleToInt64Bits(y) - b1;
                r -= y - s1;
                sum.M2 += BitConverter.DoubleToInt64Bits(s2 + r) - b2;
            }
            else
            {
                added += AddApart(ref sum, value, top);
            }
        }

        return added;
    }

    /// <summary>
    /// Adds a row's parts and its count, the four words a sum is, to the sum <paramref name="offset"/> bytes into
    /// <paramref name="record"/> when it sits at the top they were split at, and folds the value apart otherwise.
    /// </summary>
    /// <returns>1 when the sum sat at another top (<see cref="AddApart"/>), 0 otherwise.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int AddParts(ref byte record, nint offset, Vector256<long> parts, long topBits, ref double values, int row, int top)
    {
        ref IndexedSum sum = ref Unsafe.As<byte, IndexedSum>(ref Unsafe.AddByteOffset(ref record, offset));
        if ((ulong)((sum.Meta & (TopMask | CountMask)) - topBits) < Endurance)
        {
            (Vector256.LoadUnsafe(ref sum.M0) + parts).StoreUnsafe(ref sum.M0);
            return 0;
        }

        return AddApart(ref sum, Unsafe.Add(ref values, row), top);
    }

    /// <summary>
    /// Folds a value the window's extractors do not split for its sum: a sum's first value at the top the value calls
    /// for, any other as <see cref="Add(double)"/> folds it.
    /// </summary>
    /// <returns>1 when Add folded it, 0 for a first value.</returns>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int AddApart(ref IndexedSum sum, double value, int top)
    {
        double magnitude = Math.Abs(value);
        if (sum.Meta == 0 && magnitude < double.PositiveInfinity && Needed(magnitude) is int own && own < HugeTop)
        {
            // A group's first value, which no NaN came before: counted, its top the value's, as AddSlow
            // does with no bin to move.
            sum.Meta = ((long)own << TopShift) + 1;
            sum.Deposit(value, own);
            return 0;
        }

        int apart = sum.Top == top && magnitude < Limit[top] ? 0 : 1;
        sum.Add(value);
        return apart;
    }

    /// <summary>
    /// The top a window is split at: that of its first row's group, or of the first row's value when its
    /// group holds none yet; 0 when that value is a NaN or an infinity.
    /// </summary>
    private static int TopOf(StateView<IndexedSum> states, ReadOnlySpan<int> groups, ReadOnlySpan<double> values, int start, int end)
    {
        if (start >= end)
        {
            return 0;
        }

        int top = states[groups[start]].Top;
        double magnitude = Math.Abs(values[start]);
        return top != 0 ? top : magnitude < double.PositiveInfinity ? Needed(magnitude) : 0;
    }
}

/// <summary>
/// An exact float sum's state, <see cref="IndexedSum"/> or <see cref="WideIndexedSum"/>, for an aggregate
/// built on such sums, as a variance is on two: the same folds, the narrow or the wide chosen as the run
/// starts.
/// </summary>
internal interface IFloatSumState<TSelf>
    where TSelf : struct, IFloatSumState<TSelf>
{
    /// <summary>The values summed: every one but the NaN.</summary>
    long Count { get; }

    /// <summary>The sum, rounded once from its exact total.</summary>
    double Value { get; }

    void Add(double value);

    /// <summary>Folds <paramref name="count"/> values equal to <paramref name="value"/>.</summary>
    void AddWeighted(double value, long count);

    void AddSpan(ReadOnlySpan<double> values);

    void Merge(in TSelf other);
}

/// <summary>A sum of floating-point values in an <see cref="IndexedSum"/>: the same bits in any order and under any cut.</summary>
internal readonly struct IndexedFloatSum<TValue> : IValueOp<TValue, IndexedSum>
    where TValue : unmanaged, INumberBase<TValue>
{
    public IndexedSum Seed() => default;

    public void Add(ref IndexedSum state, TValue value) => state.Add(double.CreateTruncating(value));

    public void AddSelected(ref IndexedSum state, TValue value) => Add(ref state, value);

    public void AddWeighted(ref IndexedSum state, TValue value, long count) => state.AddWeighted(double.CreateTruncating(value), count);

    [SkipLocalsInit]
    public void AddSpan(ref IndexedSum state, ReadOnlySpan<TValue> values)
    {
        if (typeof(TValue) == typeof(double))
        {
            state.AddSpan(MemoryMarshal.Cast<TValue, double>(values));
            return;
        }

        // Widened a chunk at a time, exactly: a float or a half is a double.
        Span<double> widened = stackalloc double[IndexedSum.Chunk];
        for (int start = 0; start < values.Length; start += IndexedSum.Chunk)
        {
            ReadOnlySpan<TValue> chunk = values.Slice(start, Math.Min(IndexedSum.Chunk, values.Length - start));
            Arrays.Kernels.NumberWidening.Widen(chunk, widened[..chunk.Length]);
            state.AddSpan(widened[..chunk.Length]);
        }
    }

    public void Merge(ref IndexedSum into, in IndexedSum other) => into.Merge(in other);

    public double? Mean(in IndexedSum state) => state.Count == 0 ? null : state.Value / state.Count;

    /// <remarks>
    /// A persisted sum is a <see cref="WideIndexedSum"/>, which settles nothing below an epoch of values:
    /// its sum inside is then the whole of it, and merges as the narrow sum's would. One past an epoch is
    /// past what a source of the narrow sum's rows holds.
    /// </remarks>
    public bool FoldState(ref IndexedSum state, in StateInput input, int row)
    {
        WideIndexedSum persisted = input.FloatSum(row);
        if (persisted.High != 0)
        {
            throw new OverflowException("A persisted float sum past an epoch of values folds into a wide sum only.");
        }

        state.Merge(in persisted.Sum);
        return true;
    }

    /// <remarks>A narrow sum is a <see cref="WideIndexedSum"/> of no epoch, as a table of states holds every float sum.</remarks>
    public bool ExportState(in IndexedSum state, Span<long> words, bool floats) => StateExports.Sum(words, new WideIndexedSum { Sum = state });

    /// <remarks>The rows left out read as zero, which no bin takes anything of, and come off the count.</remarks>
    [SkipLocalsInit]
    public void AddWords(ref IndexedSum state, ReadOnlySpan<TValue> block, ReadOnlySpan<ulong> words)
    {
        Span<TValue> selected = stackalloc TValue[WordFold.Run * 64];
        selected = selected[..block.Length];
        WordFold.Select(block, words, TValue.Zero, selected);
        AddSpan(ref state, selected);
        state.Uncount(selected.Length - WordFold.Count(words));
    }
}
