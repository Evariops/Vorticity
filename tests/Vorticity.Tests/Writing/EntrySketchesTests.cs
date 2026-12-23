// The sketches of a measure over a column's entries, a window of counts an entry and a sign: each entry's encodes to the bytes a sketch of its
// values writes, whatever its values (negatives, zeros of either sign, NaNs, infinities, some too far apart for a window)
// and after its entries move.
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using Vorticity.Aggregating;
using Vorticity.Writing;
using Xunit;

namespace Vorticity.Tests.Writing;

public sealed class EntrySketchesTests
{
    /// <summary>
    /// 300 entries fed values of every kind in no order, one fed NaNs alone and some none: each entry's bytes are those of a
    /// sketch of its values, null for an entry no value reached; and once the entries move, a third of them onto one, each
    /// new entry's bytes are those of the sketches of the entries that moved onto it, merged. With values further apart than
    /// a window spans, and without.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnEntrysSketchEncodesAsASketchOfItsValuesDoes(bool farApart)
    {
        const int Entries = 300;
        Random random = new Random(17);
        List<double>[] values = new List<double>[Entries];
        for (int e = 0; e < Entries; e++)
        {
            values[e] = [];
        }

        using EntrySketches sketches = new EntrySketches(ColumnCountsBuilder.SketchBits);
        double[] odd = farApart
            ? [0.0, -0.0, double.NaN, double.PositiveInfinity, double.NegativeInfinity, double.Epsilon, -double.MaxValue]
            : [0.0, -0.0, double.NaN];
        List<(int Entry, double Value)> rows = [];
        for (int i = 0; i < 40_000; i++)
        {
            int entry = random.Next(Entries);
            if (entry % 7 == 3)
            {
                continue;
            }

            double value = entry == 5 ? double.NaN
                : random.Next(20) == 0 ? odd[random.Next(odd.Length)]
                : (random.NextDouble() - 0.3) * Math.Pow(10, random.Next(-5, 9));
            values[entry].Add(value);
            rows.Add((entry, value));
        }

        Feed(sketches, rows);

        // The entries moved as the values left out move them: every third onto the first of them, the others in order.
        int[] to = new int[Entries];
        List<double>[] moved = new List<double>[Entries];
        int next = 0;
        int others = -1;
        for (int e = 0; e < Entries; e++)
        {
            int into = e % 3 == 2 ? others >= 0 ? others : others = next++ : next++;
            to[e] = into;
            moved[into] ??= [];
            moved[into].AddRange(values[e]);
        }

        using EntrySketches before = new EntrySketches(ColumnCountsBuilder.SketchBits);
        Feed(before, [.. rows.OrderBy(static row => row.Entry)]);
        before.Seal(Entries);
        for (int e = 0; e < Entries; e++)
        {
            Assert.Equal(Encoded(values[e]), before.Encoded(e));
        }

        sketches.Remap(to);
        sketches.Seal(next);
        for (int e = 0; e < next; e++)
        {
            Assert.Equal(Encoded(moved[e]), sketches.Encoded(e));
        }
    }

    /// <summary>
    /// Integers, signed and as their bits, and rows of no value have the buckets of the floats they are: each entry's bytes are
    /// those of a sketch of its rows' values.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void IntegersAreSketchedAsTheFloatsTheyAre(bool signed)
    {
        const int Entries = 5;
        Random random = new Random(23);
        long[] integers = [.. Enumerable.Range(0, 4_000).Select(i => i % 11 == 0 ? 0 : i % 13 == 0 ? -1 : random.NextInt64(-40, 1L << random.Next(1, 40)))];
        byte[] valid = [.. integers.Select(_ => (byte)(random.Next(6) == 0 ? 0 : 1))];
        int[] entries = [.. integers.Select(_ => random.Next(Entries))];
        int[] buckets = new int[integers.Length];
        EntrySketches.Buckets(integers, signed, valid, buckets);
        using EntrySketches sketches = new EntrySketches(ColumnCountsBuilder.SketchBits);
        sketches.Add(Entries, entries, buckets);
        sketches.Seal(Entries);
        for (int e = 0; e < Entries; e++)
        {
            List<double> expected = [.. Enumerable.Range(0, integers.Length)
                .Where(row => entries[row] == e && valid[row] == 1)
                .Select(row => signed ? integers[row] : (double)(ulong)integers[row])];
            Assert.Equal(Encoded(expected), sketches.Encoded(e));
        }
    }

    /// <summary>The rows given to the sketches as a writer gives them: batches of a few thousand, the buckets found first, the entries known growing.</summary>
    private static void Feed(EntrySketches sketches, List<(int Entry, double Value)> rows)
    {
        int held = 0;
        foreach ((int Entry, double Value)[] batch in rows.Chunk(3_000))
        {
            int[] buckets = new int[batch.Length];
            EntrySketches.Buckets([.. batch.Select(static row => row.Value)], default, buckets);
            held = Math.Max(held, batch.Max(static row => row.Entry) + 1);
            sketches.Add(held, [.. batch.Select(static row => row.Entry)], buckets);
        }
    }

    /// <summary>The bytes of a sketch of <paramref name="values"/>; null for none, an entry no value reached.</summary>
    private static byte[]? Encoded(List<double> values)
    {
        if (values.Count == 0)
        {
            return null;
        }

        QuantileSketch sketch = new QuantileSketch(ColumnCountsBuilder.SketchBits);
        foreach (double value in values)
        {
            sketch.Add(value);
        }

        ArrayBufferWriter<byte> writer = new ArrayBufferWriter<byte>();
        sketch.Encode(writer);
        return writer.WrittenSpan.ToArray();
    }
}
