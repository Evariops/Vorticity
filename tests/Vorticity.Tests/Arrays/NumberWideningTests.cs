// Numbers widened on vectors (NumberWidening.Widen) as the loop a value widens them (WidenScalar): every pair the vectors
// take, at every length up to a few vectors past the widest, the extremes of each type among the values.
using System;
using System.Numerics;
using Vorticity.Arrays.Kernels;
using Xunit;

namespace Vorticity.Tests.Arrays;

public sealed class NumberWideningTests
{
    [Fact]
    public void IntegersWidenAsTheirLoopWidensThem()
    {
        Check<int, long>();
        Check<uint, long>();
        Check<uint, ulong>();
        Check<short, long>();
        Check<ushort, long>();
        Check<ushort, ulong>();
        Check<sbyte, long>();
        Check<byte, long>();
        Check<byte, ulong>();
    }

    [Fact]
    public void FloatsWidenToDoublesExactly()
    {
        Check<float, double>();
        Check<Half, double>();
    }

    private static void Check<TFrom, TTo>()
        where TFrom : unmanaged, INumberBase<TFrom>, IMinMaxValue<TFrom>
        where TTo : unmanaged, INumberBase<TTo>
    {
        Random random = new Random(typeof(TFrom).Name.Length * 31 + typeof(TTo).Name.Length);
        for (int length = 0; length <= 100; length++)
        {
            TFrom[] from = new TFrom[length];
            for (int i = 0; i < length; i++)
            {
                from[i] = (i % 7) switch
                {
                    0 => TFrom.MinValue,
                    1 => TFrom.MaxValue,
                    2 => TFrom.Zero,
                    _ => TFrom.CreateTruncating(random.Next(-200_000, 200_000)),
                };
            }

            TTo[] expected = new TTo[length];
            NumberWidening.WidenScalar<TFrom, TTo>(from, expected);
            TTo[] widened = new TTo[length];
            NumberWidening.Widen<TFrom, TTo>(from, widened);
            Assert.Equal(expected, widened);

            // A target shorter than the source: only its length is written.
            if (length > 1)
            {
                TTo[] shorter = new TTo[length - 1];
                NumberWidening.Widen<TFrom, TTo>(from, shorter);
                Assert.Equal(expected[..^1], shorter);
            }
        }
    }
}
