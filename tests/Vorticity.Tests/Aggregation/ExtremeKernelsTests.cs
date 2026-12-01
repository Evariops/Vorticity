// The least and greatest of a dense span on vectors (ExtremeKernels), four accumulators a step, as a loop a value finds
// them: every NaN skipped, -0.0 below +0.0, at every length up to several steps of four vectors and their tails.
using System;
using System.Numerics;
using Vorticity.Aggregating;
using Xunit;

namespace Vorticity.Tests.Aggregation;

public sealed class ExtremeKernelsTests
{
    [Fact]
    public void ExtremesOfIntegersAreTheLoopsExtremes()
    {
        Check<long>(random => random.NextInt64());
        Check<int>(random => random.Next(int.MinValue, int.MaxValue));
        Check<short>(random => (short)random.Next(short.MinValue, short.MaxValue));
        Check<byte>(random => (byte)random.Next(256));
    }

    [Fact]
    public void ExtremesOfFloatsSkipNaNAndRankZerosBySign()
    {
        Check<double>(random => random.Next(9) switch { 0 => double.NaN, 1 => 0.0, 2 => -0.0, _ => random.NextDouble() - 0.5 });
        Check<float>(random => random.Next(9) switch { 0 => float.NaN, 1 => 0f, 2 => -0f, _ => (float)(random.NextDouble() - 0.5) });
    }

    private static void Check<T>(Func<Random, T> draw)
        where T : unmanaged, INumber<T>
    {
        Random random = new Random(typeof(T).Name.Length);
        for (int length = 0; length <= 300; length++)
        {
            T[] values = new T[length];
            for (int i = 0; i < length; i++)
            {
                values[i] = draw(random);
            }

            bool any = false;
            T least = default;
            T most = default;
            foreach (T value in values)
            {
                if (T.IsNaN(value))
                {
                    continue;
                }

                if (!any || value < least || (T.IsZero(value) && T.IsZero(least) && T.IsNegative(value)))
                {
                    least = value;
                }

                if (!any || value > most || (T.IsZero(value) && T.IsZero(most) && T.IsNegative(most)))
                {
                    most = value;
                }

                any = true;
            }

            Assert.Equal(any, ExtremeKernels.TryMin<T>(values, out T min));
            Assert.Equal(any, ExtremeKernels.TryMax<T>(values, out T max));
            if (any)
            {
                Assert.Equal(least, min);
                Assert.Equal(most, max);
                Assert.Equal(T.IsNegative(least), T.IsNegative(min));
                Assert.Equal(T.IsNegative(most), T.IsNegative(max));
            }
        }
    }
}
