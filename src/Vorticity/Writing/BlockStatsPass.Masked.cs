using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Vorticity.Arrays;
using Vorticity.Arrays.Decoders.Canonical;
using Vorticity.Compute;

namespace Vorticity.Writing;

// The loops over a column with nulls: 64 rows a word of validity, each register of values under the lanes the word's bits
// hold. The rows past the last whole word are the callers' scalar loops', and the integers of a machine of 512-bit vectors
// have loops of their own beside those, which make the lanes' masks from constants held over the loop.
internal static partial class BlockStatsPass
{
    /// <summary>
    /// The bounds of the valid rows of whole words, folded into <paramref name="low"/> and <paramref name="high"/>, a null
    /// lane standing for the far end of either; <paramref name="any"/> takes 1 when one of them is valid.
    /// </summary>
    /// <returns>The first row past the whole words.</returns>
    private static int MaskedLanes<T, TRegister>(
        ReadOnlySpan<T> values, ReadOnlySpan<byte> bits, int firstBit, ref T low, ref T high, ref nint any)
        where T : unmanaged, IBinaryInteger<T>, IMinMaxValue<T>
        where TRegister : struct, IRegister<TRegister, T>
    {
        ref T value = ref MemoryMarshal.GetReference(values);
        TRegister ceiling = TRegister.All(T.MaxValue);
        TRegister floor = TRegister.All(T.MinValue);
        TRegister lows = ceiling;
        TRegister highs = floor;
        ulong seen = 0;
        int whole = values.Length & ~63;
        for (int row = 0; row < whole; row += 64)
        {
            ulong word = BitWords.Load(bits, firstBit + row);
            seen |= word;
            for (int lane = 0; lane < 64; lane += TRegister.Count)
            {
                TRegister v = TRegister.Load(ref value, (nuint)(row + lane));
                TRegister held = TRegister.Held(word >> lane);
                lows = TRegister.Min(lows, TRegister.Select(held, v, ceiling));
                highs = TRegister.Max(highs, TRegister.Select(held, v, floor));
            }
        }

        for (int lane = 0; lane < TRegister.Count; lane++)
        {
            low = T.Min(low, lows.Lane(lane));
            high = T.Max(high, highs.Lane(lane));
        }

        any |= seen != 0 ? 1 : 0;
        return whole;
    }

    /// <summary>
    /// The bounds and the NaNs of the valid rows of whole words, as <see cref="FloatLanes{T}"/> takes them of a range without
    /// nulls: a lane that is null or a NaN stands for the neutral end of either bound, and <c>Min</c> and <c>Max</c> follow
    /// <c>Math.Min</c>'s rule on the two zeros.
    /// </summary>
    /// <returns>The first row past the whole words.</returns>
    /// <remarks>
    /// Two accumulators per extreme, the loop being latency-bound. The NaNs of a word are counted only when a valid lane of it
    /// held one, a register folded per word, since measurements seldom hold any. A row at a time, whose validity no predictor
    /// guesses, took 4 ns.
    /// </remarks>
    private static int MaskedFloats<T, TRegister>(
        ReadOnlySpan<T> values, ReadOnlySpan<byte> bits, int firstBit, ref T min, ref T max, ref bool any, ref long nans)
        where T : unmanaged, IFloatingPointIeee754<T>
        where TRegister : struct, IRegister<TRegister, T>
    {
        ref T value = ref MemoryMarshal.GetReference(values);
        TRegister positive = TRegister.All(T.PositiveInfinity);
        TRegister negative = TRegister.All(T.NegativeInfinity);
        TRegister lowA = positive;
        TRegister lowB = positive;
        TRegister highA = negative;
        TRegister highB = negative;
        TRegister numbers = default;
        int whole = values.Length & ~63;
        for (int row = 0; row < whole; row += 64)
        {
            ulong word = BitWords.Load(bits, firstBit + row);
            if (word == 0)
            {
                continue;
            }

            TRegister odd = default;
            for (int lane = 0; lane < 64; lane += 2 * TRegister.Count)
            {
                TRegister a = TRegister.Load(ref value, (nuint)(row + lane));
                TRegister b = TRegister.Load(ref value, (nuint)(row + lane + TRegister.Count));
                TRegister heldA = TRegister.Held(word >> lane);
                TRegister heldB = TRegister.Held(word >> (lane + TRegister.Count));
                TRegister realA = TRegister.And(TRegister.Equal(a, a), heldA);
                TRegister realB = TRegister.And(TRegister.Equal(b, b), heldB);
                odd = TRegister.Or(odd, TRegister.Or(TRegister.Without(heldA, realA), TRegister.Without(heldB, realB)));
                numbers = TRegister.Or(numbers, TRegister.Or(realA, realB));
                lowA = TRegister.Min(lowA, TRegister.Select(realA, a, positive));
                lowB = TRegister.Min(lowB, TRegister.Select(realB, b, positive));
                highA = TRegister.Max(highA, TRegister.Select(realA, a, negative));
                highB = TRegister.Max(highB, TRegister.Select(realB, b, negative));
            }

            if (TRegister.Any(odd))
            {
                nans += HeldNaNs(values.Slice(row, 64), word);
            }
        }

        TRegister low = TRegister.Min(lowA, lowB);
        TRegister high = TRegister.Max(highA, highB);
        for (int lane = 0; lane < TRegister.Count; lane++)
        {
            min = Smaller(min, low.Lane(lane));
            max = Larger(max, high.Lane(lane));
        }

        any |= TRegister.Any(numbers);
        return whole;
    }

    /// <summary>The NaNs of a word of rows among those it holds.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int HeldNaNs<T>(ReadOnlySpan<T> values, ulong held)
        where T : unmanaged, IFloatingPointIeee754<T>
    {
        int nans = 0;
        for (; held != 0; held &= held - 1)
        {
            nans += T.IsNaN(values[BitOperations.TrailingZeroCount(held)]) ? 1 : 0;
        }

        return nans;
    }

    /// <summary>
    /// The runs that start among whole words of rows from row 1, added to <paramref name="boundaries"/>: a register of rows
    /// is compared with the register one row behind, by a second load.
    /// </summary>
    /// <returns>The first row past the whole words.</returns>
    private static nint DifferingWords<T, TRegister>(ref T value, ReadOnlySpan<byte> bits, int firstBit, int count, ref nint boundaries)
        where T : unmanaged
        where TRegister : struct, IRegister<TRegister, T>
    {
        int row = 1;
        nint started = 0;
        for (; row + 64 <= count; row += 64)
        {
            ulong valid = BitWords.Load(bits, firstBit + row);
            ulong before = BitWords.Load(bits, firstBit + row - 1);
            ulong equal = 0;
            for (int lane = 0; lane < 64; lane += TRegister.Count)
            {
                equal |= TRegister.Bits(TRegister.Equal(
                    TRegister.Load(ref value, (nuint)(row + lane)), TRegister.Load(ref value, (nuint)(row + lane - 1)))) << lane;
            }

            started += BitOperations.PopCount((valid ^ before) | (valid & before & ~equal));
        }

        boundaries += started;
        return row;
    }
}
