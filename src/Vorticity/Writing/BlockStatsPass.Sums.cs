using System;
using System.Numerics;
using Vorticity.Aggregating;
using Vorticity.Arrays.Decoders.Canonical;

namespace Vorticity.Writing;

// The sum of a block's integers, which the file statistics state for the whole column.
internal static partial class BlockStatsPass
{
    /// <summary>The rows of a range with nulls summed at once, a null as zero.</summary>
    private const int SummedAtOnce = 256;

    /// <summary>The sum of a range's valid rows, exact.</summary>
    private static Int128 SumOf<T>(ReadOnlySpan<T> values, in ValidityMask mask, int start)
        where T : unmanaged, IBinaryInteger<T>, IMinMaxValue<T>
    {
        if (mask.AllValid)
        {
            return SumOf(values);
        }

        Span<T> held = stackalloc T[SummedAtOnce];
        Int128 total = 0;
        for (int from = 0; from < values.Length; from += SummedAtOnce)
        {
            ReadOnlySpan<T> some = values.Slice(from, Math.Min(SummedAtOnce, values.Length - from));
            for (int i = 0; i < some.Length; i++)
            {
                held[i] = mask.IsValid(start + from + i) ? some[i] : T.Zero;
            }

            total += SumOf<T>(held[..some.Length]);
        }

        return total;
    }

    private static Int128 SumOf<T>(ReadOnlySpan<T> values)
        where T : unmanaged, IBinaryInteger<T>, IMinMaxValue<T> =>
        T.IsNegative(T.MinValue) ? SumKernels.Signed(values) : (Int128)SumKernels.Unsigned(values);
}
