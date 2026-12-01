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

    [Fact]
    public void UuidBytesReadBigEndianAsTheirLoopReadsThem()
    {
        Random random = new Random(16);
        for (int length = 0; length <= 40; length++)
        {
            byte[] bytes = new byte[length * 16];
            random.NextBytes(bytes);
            UInt128[] expected = new UInt128[length];
            NumberWidening.BigEndianScalar(bytes, expected);
            UInt128[] read = new UInt128[length];
            NumberWidening.BigEndian(bytes, read);
            Assert.Equal(expected, read);
        }
    }

    [Fact]
    public void IntegersExtendTo128BitsByTheirSign()
    {
        Random random = new Random(128);
        for (int length = 0; length <= 40; length++)
        {
            long[] longs = new long[length];
            int[] ints = new int[length];
            for (int i = 0; i < length; i++)
            {
                longs[i] = (i % 5) switch { 0 => long.MinValue, 1 => long.MaxValue, 2 => -1, _ => random.NextInt64(long.MinValue, long.MaxValue) };
                ints[i] = (i % 5) switch { 0 => int.MinValue, 1 => int.MaxValue, 2 => -1, _ => random.Next(int.MinValue, int.MaxValue) };
            }

            Int128[] expected = new Int128[length];
            Int128[] extended = new Int128[length];
            NumberWidening.SignExtendScalar<long>(longs, expected);
            NumberWidening.SignExtend(longs, extended);
            Assert.Equal(expected, extended);
            NumberWidening.SignExtendScalar<int>(ints, expected);
            NumberWidening.SignExtend(ints, extended);
            Assert.Equal(expected, extended);
        }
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
