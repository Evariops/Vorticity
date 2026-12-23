using System;
using System.Linq;
using System.Numerics;
using Vorticity.Arrays.Decoders.Compressed;
using Vorticity.Writing;
using Xunit;

namespace Vorticity.Tests.Writing;

/// <summary>
/// The exponents ALP chooses for a sample against a plain search that prices every pair over every value, a row at a
/// time: the search leaves a pair as soon as the values read cost more than the best, and reads the sample by the
/// machine's vectors, and neither may move a choice, since the pair decides the bytes written.
/// </summary>
public sealed class AlpExponentSearchTests
{
    /// <summary>The values a search samples of a longer column, all of a column no longer.</summary>
    private const int Sampled = 64;

    private static readonly double[] Edges =
    [
        0.0, -0.0, double.NaN, BitConverter.UInt64BitsToDouble(0xFFF8_0000_0000_0123), double.PositiveInfinity, double.NegativeInfinity,
        double.Epsilon, -double.Epsilon, 2.2250738585072009E-308, 1.4e-45, 1e-40, double.MaxValue, double.MinValue, float.MaxValue, 1e300, 1e-300,
        9.2233720368547758E18, -9.2233720368547758E18, 9.223372036854774E18, 2147483648.0, -2147483648.0, 2147483520.0, 2251799813685248.0,
        2251799813685247.5, -2251799813685248.0, 4503599627370496.0, 4503599627370495.5, 9007199254740993.0, 6755399441055744.0, 12582912.0,
        4194304.0, 4194303.5, -4194304.0, 8388608.0, 0.5, -0.5, 1.5, 2.5, 0.1, 1.0, -1.0, 123456789.123,
    ];

    /// <summary>Shapes of samples: each value of a sample from its row, the sample's own draws taken from the generator first.</summary>
    private static readonly (string Name, Func<Random, Func<int, double>> Draw)[] Shapes =
    [
        ("decimals", static random =>
        {
            int digits = random.Next(0, 9);
            double scale = Math.Pow(10, random.Next(-2, 11));
            return _ => Math.Round(((random.NextDouble() * 2) - 0.5) * scale, digits);
        }),
        ("decimals and patches", static random =>
        {
            int every = random.Next(2, 20);
            return row => row % every == 0 ? Bits(random) : Math.Round(random.NextDouble() * 1_000, 2);
        }),
        ("integers", static random =>
        {
            long range = 1L << random.Next(0, 62);
            return _ => random.NextInt64(-range, range);
        }),
        ("uniform", static random => _ => random.NextDouble()),
        ("random bits", static random => _ => Bits(random)),
        ("one value", static random =>
        {
            double value = random.Next(3) switch { 0 => 0.0, 1 => random.Next(1_000), _ => Math.Round(random.NextDouble() * 100, random.Next(0, 6)) };
            return _ => value;
        }),
        ("two values", static random =>
        {
            double first = Math.Round(random.NextDouble() * 100, 1);
            double second = Math.Round(random.NextDouble() * 1_000_000, 4);
            return _ => random.Next(2) == 0 ? first : second;
        }),
        ("wide ranges", static random => _ => Math.Round(random.NextDouble() * Math.Pow(10, random.Next(-20, 21)), random.Next(0, 16))),
        ("past the integers", static random => _ => (random.Next(2) == 0 ? 1 : -1) * (Math.Pow(2, random.Next(50, 65)) + (random.Next(-4, 5) * 0.5))),
        ("cents a power of two away", static random =>
        {
            double edge = Math.Pow(2, random.Next(20, 54));
            return _ => (edge + random.Next(-200, 200)) / 100.0;
        }),
        ("edges", static random => _ => Edges[random.Next(Edges.Length)]),
        ("decimals and edges", static random => _ => random.Next(6) == 0 ? Edges[random.Next(Edges.Length)] : random.Next(100_000) / 1_000.0),
        ("a range that grows", static random =>
        {
            int from = random.Next(Sampled);
            return row => row < from ? random.Next(10) / 10.0 : random.Next(10_000_000) / 10.0;
        }),
    ];

    public static TheoryData<string> Names
    {
        get
        {
            TheoryData<string> names = [];
            foreach ((string name, _) in Shapes)
            {
                names.Add(name);
            }

            return names;
        }
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void TheExponentsChosenAreThoseOfAPlainSearch(string shape)
    {
        Func<Random, Func<int, double>> draw = Shapes.Single(one => one.Name == shape).Draw;
        Random random = new Random(1_009);
        for (int sample = 0; sample < 160; sample++)
        {
            Func<int, double> value = draw(random);
            double[] doubles = new double[sample % 3 == 0 ? random.Next(0, Sampled + 1) : Sampled];
            float[] singles = new float[doubles.Length];
            for (int row = 0; row < doubles.Length; row++)
            {
                doubles[row] = value(row);
                singles[row] = (float)doubles[row];
            }

            (int E, int F) chosen = AlpPlan.BestExponents(doubles);
            (int E, int F) plain = Search(doubles, 18);
            Assert.True(chosen == plain, $"{shape}, sample {sample} of {doubles.Length} doubles: {chosen}, a plain search {plain}.");
            chosen = AlpPlan.BestExponents(singles);
            plain = Search(singles, 10);
            Assert.True(chosen == plain, $"{shape}, sample {sample} of {singles.Length} floats: {chosen}, a plain search {plain}.");
        }
    }

    /// <summary>
    /// A pair past the bar is left before its sample's end, at a size past the bar that its whole sample's is no less than;
    /// at the bar, or under it, it is priced whole.
    /// </summary>
    [Fact]
    public void APairIsLeftOnceTheValuesReadPassTheBar()
    {
        // The integers' range widens at every value, so that each part of the sample costs less than the next.
        double[] doubles = new double[Sampled];
        float[] singles = new float[Sampled];
        for (int row = 0; row < Sampled; row++)
        {
            singles[row] = 1 << (row / 4);
            doubles[row] = singles[row];
        }

        long whole = Cost<double, long>(doubles, 0, 0);
        Assert.Equal(whole, AlpPlan.EstimateSampleDouble(doubles, 0, 0, long.MaxValue));
        Assert.Equal(whole, AlpPlan.EstimateSampleDouble(doubles, 0, 0, whole));
        Assert.InRange(AlpPlan.EstimateSampleDouble(doubles, 0, 0, whole - 1), whole, long.MaxValue);
        Assert.InRange(AlpPlan.EstimateSampleDouble(doubles, 0, 0, 0), 1, whole / 2);

        whole = Cost<float, int>(singles, 0, 0);
        Assert.Equal(whole, AlpPlan.EstimateSampleSingle(singles, 0, 0, long.MaxValue));
        Assert.Equal(whole, AlpPlan.EstimateSampleSingle(singles, 0, 0, whole));
        Assert.InRange(AlpPlan.EstimateSampleSingle(singles, 0, 0, whole - 1), whole, long.MaxValue);
        Assert.InRange(AlpPlan.EstimateSampleSingle(singles, 0, 0, 0), 1, whole / 2);
    }

    /// <summary>The cheapest pair, every one priced over the whole sample; of pairs as cheap, the one of the smaller <c>e - f</c>, the first met.</summary>
    private static (int E, int F) Search<T>(T[] sample, int exponents)
        where T : unmanaged, IBinaryFloatingPointIeee754<T>
    {
        (int E, int F) best = (0, 0);
        long least = Price(sample, 0, 0);
        for (int e = exponents - 1; e >= 0; e--)
        {
            for (int f = 0; f <= e; f++)
            {
                long size = Price(sample, e, f);
                if (size < least || (size == least && e - f < best.E - best.F))
                {
                    least = size;
                    best = (e, f);
                }
            }
        }

        return best;

        static long Price(T[] sample, int e, int f) => typeof(T) == typeof(double) ? Cost<T, long>(sample, e, f) : Cost<T, int>(sample, e, f);
    }

    /// <summary>
    /// The bytes of <paramref name="sample"/> at a pair of exponents: every value's integer packed at the width of their
    /// range, and each value whose integer does not give its bits back whole, with two bytes for its place.
    /// </summary>
    private static long Cost<T, TInteger>(T[] sample, int e, int f)
        where T : unmanaged, IBinaryFloatingPointIeee754<T>
        where TInteger : unmanaged, IBinaryInteger<TInteger>, IMinMaxValue<TInteger>
    {
        bool wide = typeof(T) == typeof(double);
        T scale = wide ? T.CreateChecked(AlpTables.F10Double[e]) : T.CreateChecked(AlpTables.F10Single[e]);
        T inverse = wide ? T.CreateChecked(AlpTables.If10Double[f]) : T.CreateChecked(AlpTables.If10Single[f]);
        T back = wide ? T.CreateChecked(AlpTables.F10Double[f]) : T.CreateChecked(AlpTables.F10Single[f]);
        T backInverse = wide ? T.CreateChecked(AlpTables.If10Double[e]) : T.CreateChecked(AlpTables.If10Single[e]);
        T sweet = wide ? T.CreateChecked(6755399441055744.0) : T.CreateChecked(12582912.0);

        long least = long.MaxValue;
        long most = long.MinValue;
        int patches = 0;
        foreach (T value in sample)
        {
            T scaled = value * scale * inverse;
            TInteger integer = TInteger.CreateSaturating((scaled + sweet) - sweet);
            if (Same(T.CreateChecked(integer) * back * backInverse, value))
            {
                least = Math.Min(least, long.CreateChecked(integer));
                most = Math.Max(most, long.CreateChecked(integer));
            }
            else
            {
                patches++;
            }
        }

        ulong range = patches == sample.Length ? 0 : unchecked((ulong)most - (ulong)least);
        int bits = 64 - BitOperations.LeadingZeroCount(range);
        return ((((long)sample.Length * bits) + 7) / 8) + ((long)patches * (wide ? 10 : 6));

        static bool Same(T left, T right) => typeof(T) == typeof(double)
            ? BitConverter.DoubleToInt64Bits((double)(object)left) == BitConverter.DoubleToInt64Bits((double)(object)right)
            : BitConverter.SingleToInt32Bits((float)(object)left) == BitConverter.SingleToInt32Bits((float)(object)right);
    }

    private static double Bits(Random random) => BitConverter.Int64BitsToDouble(random.NextInt64(long.MinValue, long.MaxValue));
}
