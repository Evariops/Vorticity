// Values that wait in a sketch as their buckets, a group by's, against the same values counted one at a time: the buckets,
// the quantiles, the words and the bytes written are the same whenever they are asked, through every way a sketch is fed.
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Vorticity.Aggregating;
using Xunit;

namespace Vorticity.Tests.Aggregation;

public sealed partial class DistributionTests
{
    private static readonly double[] Shares = [0, 0.001, 0.05, 0.25, 0.5, 0.75, 0.95, 0.99, 0.999, 1];

    /// <summary>
    /// Sketches of every grid fed by turns: values that wait, of one sign or both, near or far apart, zeros, NaNs and
    /// infinities among them; blocks counted at once; other sketches merged, some of whose values wait; encoded ones; a
    /// clear. At each turn the sketch answers as one that counted each value as it came, and its bytes are those its
    /// growth added up to.
    /// </summary>
    [Fact]
    public void ValuesThatWaitCountAsThoseThatDoNot()
    {
        Random random = new Random(1123);
        for (int trial = 0; trial < 400; trial++)
        {
            int bits = trial % 5 == 0 ? QuantileSketch.MaxBits - random.Next(4) : 1 + random.Next(12);
            QuantileSketch alone = new QuantileSketch(bits);
            QuantileSketch waits = new QuantileSketch(bits);
            Func<double> next = Values(random, trial);
            for (int turn = random.Next(1, 9); turn > 0; turn--)
            {
                long before = waits.Bytes;
                long? grown = null;
                switch (random.Next(8))
                {
                    case 0:
                        double[] block = [.. Enumerable.Range(0, random.Next(200)).Select(_ => next())];
                        alone.AddAll<double>(block);
                        grown = waits.AddAll<double>(block);
                        break;
                    case 1:
                        QuantileSketch other = new QuantileSketch(bits);
                        for (int i = random.Next(3) == 0 ? random.Next(3_000) : random.Next(40); i > 0; i--)
                        {
                            double value = next();
                            other.Wait(value);
                            alone.Add(value);
                        }

                        waits.Merge(other);
                        break;
                    case 2:
                        QuantileSketch stored = new QuantileSketch(bits);
                        double[] kept = [.. Enumerable.Range(0, random.Next(100)).Select(_ => next())];
                        stored.AddAll<double>(kept);
                        alone.AddAll<double>(kept);
                        waits.MergeEncoded(Encoded(stored));
                        break;
                    case 3 when turn > 4:
                        alone.Clear();
                        waits.Clear();
                        break;
                    default:
                        grown = 0;
                        for (int i = random.Next(3) == 0 ? random.Next(6_000) : random.Next(100); i > 0; i--)
                        {
                            double value = next();
                            alone.Add(value);
                            grown += waits.Wait(value);
                        }

                        break;
                }

                if (grown is { } bytes)
                {
                    Assert.Equal(waits.Bytes - before, bytes);
                }

                // Asked in an order of its own at each turn: a quantile counts some of the buckets that wait, and leaves others.
                foreach (int question in Enumerable.Range(0, 4).OrderBy(_ => random.Next()).Take(random.Next(1, 5)))
                {
                    switch (question)
                    {
                        case 0:
                            foreach (double q in Shares.OrderBy(_ => random.Next()))
                            {
                                Assert.Equal(alone.Quantile(q), waits.Quantile(q));
                            }

                            break;
                        case 1:
                            Assert.Equal(alone.Buckets(), waits.Buckets());
                            break;
                        case 2:
                            Assert.Equal(Encoded(alone), Encoded(waits));
                            break;
                        default:
                            List<long> expected = [];
                            List<long> words = [];
                            alone.Write(expected.Add);
                            waits.Write(words.Add);
                            Assert.Equal(expected, words);
                            break;
                    }
                }

                Assert.Equal((alone.Count, alone.Zeros), (waits.Count, waits.Zeros));
            }

            QuantileSketch merged = new QuantileSketch(bits);
            merged.Merge(waits);
            merged.Merge(waits);
            alone.Merge(alone.Count == 0 ? new QuantileSketch(bits) : Copy(alone));
            Assert.Equal(alone.Buckets(), merged.Buckets());
        }
    }

    /// <summary>
    /// A few values wait in the sketch itself, for no block; more, in a block that never outweighs by much the window they
    /// are counted in; and a quantile of those that wait takes none.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(1_000)]
    public void ValuesThatWaitTakeNoMoreThanTheirWindow(int spread)
    {
        Random random = new Random(77);
        QuantileSketch sketch = new QuantileSketch(QuantileSketch.BitsFor(0.01));
        for (int i = 0; i < 8; i++)
        {
            Assert.Equal(0, sketch.Wait(1 + (random.NextDouble() * spread)));
        }

        Assert.Equal(0, sketch.Bytes);
        QuantileSketch alone = new QuantileSketch(sketch.Bits);
        for (int i = 0; i < 100_000; i++)
        {
            double value = 1 + (random.NextDouble() * spread);
            sketch.Wait(value);
            alone.Add(value);
            if (i > 1_000)
            {
                // Twice the window, whose length doubles with where its first values lay, and the block of those that wait.
                Assert.InRange(sketch.Bytes, alone.Bytes / 2, 3 * alone.Bytes);
            }
        }

        long held = sketch.Bytes;
        Assert.NotNull(sketch.Quantile(0.99));
        Assert.Equal(held, sketch.Bytes);
    }

    /// <summary>
    /// The quantiles of a thousand groups, whose values wait, of both signs, at one lane and at many, their merge in parts or
    /// in one: each group's are those of a sketch fed its values one at a time, and the distribution's buckets with them.
    /// </summary>
    [Theory]
    [InlineData(1, null)]
    [InlineData(6, 1)]
    [InlineData(6, 8)]
    [InlineData(16, null)]
    public async Task AThousandGroupsQuantilesAreTheirValues(int degree, int? parts)
    {
        (Signed[] rows, string path) = await SignedFixture.Async;
        await using VortexSession session = VortexSession.Create(options => options.MaxDegreeOfParallelism = degree);
        await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
        Vorticity.Aggregation query = file.Scan<Signed>().Where(r => r.Kept == 1).GroupBy(r => r.Key)
            .Select(g => (g.Key, g.Quantile(r => r.Value, 0.05), g.Quantile(r => r.Value, 0.95), g.Count()));
        if (parts is { } cut)
        {
            query.Plan.MergeInParts = cut > 1;
            query.Plan.MergeParts = cut;
        }

        List<SignedQuantiles> found = [];
        await foreach (SignedQuantiles row in query.As<SignedQuantiles>().ToRecordsAsync(Ct))
        {
            found.Add(row);
        }

        Dictionary<int, QuantileSketch> expected = [];
        foreach (Signed row in rows.Where(static r => r.Kept == 1))
        {
            if (!expected.TryGetValue(row.Key, out QuantileSketch? sketch))
            {
                expected[row.Key] = sketch = new QuantileSketch(QuantileSketch.BitsFor(0.01));
            }

            sketch.Add(row.Value);
        }

        Assert.Equal(
            expected.OrderBy(static e => e.Key).Select(static e => new SignedQuantiles(e.Key, e.Value.Quantile(0.05), e.Value.Quantile(0.95), e.Value.Count)),
            found.OrderBy(static f => f.Key));
    }

    /// <summary>What a trial's values are drawn from: of one sign or both, near each other or powers of two apart.</summary>
    private static Func<double> Values(Random random, int trial)
    {
        double spread = trial % 3 == 0 ? 40 : 1 + random.Next(6);
        int negatives = (trial % 4) switch { 0 => 0, 1 => 50, 2 => 5, _ => 100 };
        return () => random.Next(60) switch
        {
            0 => 0,
            1 => -0.0,
            2 => double.NaN,
            3 => trial % 7 == 0 ? double.PositiveInfinity : 1,
            4 => trial % 7 == 0 ? double.NegativeInfinity : 1,
            _ => Math.Exp((random.NextDouble() * spread) - (spread / 2)) * (random.Next(100) < negatives ? -1 : 1),
        };
    }

    private static byte[] Encoded(QuantileSketch sketch)
    {
        ArrayBufferWriter<byte> bytes = new ArrayBufferWriter<byte>();
        sketch.Encode(bytes);
        return bytes.WrittenSpan.ToArray();
    }

    private static QuantileSketch Copy(QuantileSketch sketch)
    {
        List<long> words = [];
        sketch.Write(words.Add);
        int at = 0;
        return QuantileSketch.Read(sketch.Bits, () => words[at++]);
    }

    private static class SignedFixture
    {
        internal static readonly Task<(Signed[] Rows, string Path)> Async = WriteAsync();

        private static async Task<(Signed[], string)> WriteAsync()
        {
            Random random = new Random(23);
            Signed[] rows = [.. Enumerable.Range(0, 300_000).Select(_ => new Signed(random.Next(1_000), (random.NextDouble() * 1_000) - 300, random.Next(3) > 0 ? 1 : 0))];
            string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"vorticity-waiting-{Guid.NewGuid():N}.vortex");
            await using (VortexFileWriter writer = VortexSession.Default.CreateWriter<Signed>(path))
            {
                await writer.WriteAsync<Signed>(rows, default);
                await writer.CompleteAsync(default);
            }

            return (rows, path);
        }
    }

    [VortexRecord]
    public partial record struct Signed(int Key, double Value, int Kept);

    [VortexRecord]
    public partial record struct SignedQuantiles(int Key, double? P5, double? P95, long Rows);
}
