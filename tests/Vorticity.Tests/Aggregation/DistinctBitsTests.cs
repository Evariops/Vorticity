using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Vorticity.Aggregating;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Execution;
using Vorticity.Paging;
using Vorticity.Types;
using Xunit;

namespace Vorticity.Tests.Aggregation;

/// <summary>
/// The distinct integers of each group against sets of them: held as bits while their span weighs less than their pairs, as
/// pairs past it, and as bits again once the pairs are many; through spans that widen on either side, values at both ends of
/// their type, merges of one form into the other, keeps, numbers given anew, and the merge of every lane.
/// </summary>
public sealed class DistinctBitsTests
{
    private static readonly DTypeArena Types = new DTypeArena();

    // Values from around a middle, a span that widens batch after batch on both sides until no pairs justify its bits: a
    // table, then bits, then a table again count alike.
    [Fact]
    public void EachValueCountsOnceAGroupWhateverHoldsIt()
    {
        Check<byte>(0, 120);
        Check<sbyte>(-3, 60);
        Check<short>(-300, 30_000);
        Check<ushort>(40_000, 20_000);
        Check<int>(-5, 1 << 30);
        Check<uint>(3_000_000_000, 1_000_000_000);
        Check<long>(long.MinValue / 4, 1L << 61);
        Check<long>(0, long.MaxValue);
        Check<ulong>(1UL << 60, 1L << 60);
        Check<double>(0.5, 1 << 20);
    }

    private static void Check<TValue>(TValue middle, long most)
        where TValue : unmanaged, INumber<TValue>
    {
        Random random = new Random(5);
        DistinctPairs<TValue> pairs = new DistinctPairs<TValue>();
        HashSet<(int, TValue)> expected = [];
        long[] counts = new long[64];
        int groups = 1;
        bool bits = false;
        for (long span = 1; ; span = span > most / 4 ? most : span * 4)
        {
            pairs.EnsureGroups(groups);
            TValue[] values = [.. Enumerable.Range(0, 700).Select(_ => middle + TValue.CreateTruncating(random.NextInt64(-span, span)))];
            int[] of = [.. values.Select(_ => random.Next(groups))];
            pairs.AddMany(of.AsSpan(0, 500), values, counts);
            for (int i = 500; i < 600; i++)
            {
                counts[of[i]] += pairs.Add(of[i], values[i]) ? 1 : 0;
            }

            pairs.AddMany(groups - 1, values.AsSpan(600), counts);
            for (int i = 0; i < values.Length; i++)
            {
                expected.Add((i < 600 ? of[i] : groups - 1, values[i]));
            }

            bits |= pairs.Bits is not null;
            Assert.Equal(expected.Count, pairs.Count);
            Assert.Equal(expected, Walked(pairs.All()));
            Assert.Equal(expected.Where(pair => pair.Item1 == groups - 1).ToHashSet(), Walked(pairs.Of(groups - 1)));
            groups = Math.Min(groups + 7, counts.Length);
            if (span == most)
            {
                break;
            }
        }

        for (int group = 0; group < counts.Length; group++)
        {
            Assert.Equal(expected.Count(pair => pair.Item1 == group), counts[group]);
        }

        // Bits at some point for integers; at the end for two hundred of them, a table for a billion, either between the two.
        Assert.Equal(IntegerValues.Are<TValue>(), bits);
        Assert.True(most > 1_000 || pairs.Bits is not null);
        Assert.True(most < 1 << 30 || pairs.Bits is null);
        pairs.Release();
    }

    // Many pairs of few groups whose values spread over a span no batch justifies at first: pairs, then bits once they are
    // so many that a table of twice their number would weigh more.
    [Fact]
    public void ATableAboutToDoubleBecomesBitsOnceTheyWeighLess()
    {
        Random random = new Random(6);
        DistinctPairs<int> pairs = new DistinctPairs<int>();
        HashSet<(int, int)> expected = [];
        long[] counts = new long[8];
        pairs.EnsureGroups(8);
        bool wereTable = false;
        for (int batch = 0; batch < 300; batch++)
        {
            int[] values = [.. Enumerable.Range(0, 1_000).Select(_ => random.Next(3_000_000))];
            int[] of = [.. values.Select(_ => random.Next(8))];
            pairs.AddMany(of, values, counts);
            expected.UnionWith(of.Zip(values));
            wereTable |= pairs.Bits is null;
        }

        Assert.True(wereTable);
        Assert.NotNull(pairs.Bits);
        Assert.Equal(expected.Count, pairs.Count);
        Assert.Equal(expected.Count, counts.Sum());
        Assert.Equal(expected, Walked(pairs.All()));
        Assert.True(pairs.Footprint <= DistinctPairs<int>.BytesOf(expected.Count), $"{pairs.Footprint:N0} bytes for {expected.Count:N0} pairs");
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(1, 1_000_003)]
    [InlineData(1_000_003, 1)]
    [InlineData(1_000_003, 1_000_003)]
    public void AMergeMeetsBitsAndPairsAlike(long ownStep, long otherStep)
    {
        DistinctPairs<long> own = Filled(5, 300, ownStep, out HashSet<(int, long)> expected);
        DistinctPairs<long> other = Filled(9, 200, otherStep, out HashSet<(int, long)> theirs);
        Assert.Equal(ownStep == 1, own.Bits is not null);
        Assert.Equal(otherStep == 1, other.Bits is not null);
        int[] map = [0, 1, 2, 3, 4, 5, 6, 0, 1];
        long[] counts = new long[7];
        for (int group = 0; group < 5; group++)
        {
            counts[group] = 300;
        }

        own.EnsureGroups(7);
        own.MergeAll(other, map, counts);
        expected.UnionWith(theirs.Select(pair => (map[pair.Item1], pair.Item2)));
        Assert.Equal(expected, Walked(own.All()));

        // Group 3 of the other into group 6, then again: nothing new.
        long already = counts[6];
        own.MergeGroup(other, 3, 6, counts);
        int before = expected.Count;
        expected.UnionWith(theirs.Where(pair => pair.Item1 == 3).Select(pair => (6, pair.Item2)));
        Assert.Equal(expected.Count - before, counts[6] - already);
        own.MergeGroup(other, 3, 6, counts);
        Assert.Equal(expected.Count - before, counts[6] - already);
        Assert.Equal(expected, Walked(own.All()));
        for (int group = 0; group < 7; group++)
        {
            Assert.Equal(expected.Count(pair => pair.Item1 == group), counts[group]);
        }
    }

    // A streaming group by keeps its last group, batch after batch, and its values climb with its groups: the span follows
    // them, so the bits stay those of the groups held, whatever the values gone by.
    [Fact]
    public void AKeepHoldsItsGroupsAloneAndTheSpanFollowsThem()
    {
        const int Groups = 12;
        DistinctPairs<long> pairs = new DistinctPairs<long>();
        HashSet<(int, long)> expected = [];
        Random random = new Random(7);
        long[] counts = new long[Groups];
        for (int batch = 0; batch < 2_000; batch++)
        {
            pairs.EnsureGroups(Groups);
            int[] of = [.. Enumerable.Range(0, 400).Select(_ => random.Next(Groups))];
            long[] values = [.. of.Select(group => ((((batch * (Groups - 1L)) + group) * 1_000) + random.Next(3_000)) * 1_000)];
            pairs.AddMany(of, values, counts);
            expected.UnionWith(of.Zip(values));
            pairs.Keep([Groups - 1]);
            expected = [.. expected.Where(pair => pair.Item1 == Groups - 1).Select(pair => (0, pair.Item2))];
            Assert.Equal(expected.Count, pairs.Count);
            Assert.Equal(expected, Walked(pairs.All()));
        }

        Assert.True(pairs.Footprint < 1 << 21, $"{pairs.Footprint:N0} bytes");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3_001)]
    public void NumbersGivenAnewKeepEachPairAndFindIt(int step)
    {
        DistinctPairs<int> pairs = new DistinctPairs<int>();
        pairs.EnsureGroups(4);
        int[] numbers = new int[(600 * step) + 1];
        for (int i = 0; i < 200; i++)
        {
            Assert.True(pairs.Add(i % 4, 3 * i * step));
            numbers[3 * i * step] = i;
        }

        Assert.Equal(step == 1, pairs.Bits is not null);
        pairs.Renumber(numbers);
        Assert.Equal(200, pairs.Count);
        for (int i = 0; i < 200; i++)
        {
            Assert.False(pairs.Add(i % 4, i));
            Assert.True(pairs.Add((i + 1) % 4, i));
        }
    }

    // A count over a whole scan holds its values as bits, then in a set once they spread, and bits again in a denser one; the
    // lanes' merge counts the values once whether each holds bits or a set.
    [Theory]
    [InlineData(1, 1)]
    [InlineData(1, 1_000_003)]
    [InlineData(1_000_003, 1)]
    [InlineData(300, 300)]
    public void ASlotOfOneGroupCountsEachValueOnce(long step, long otherStep)
    {
        Random random = new Random(9);
        FixedDistinctSlot<long>[] lanes = new FixedDistinctSlot<long>[3];
        HashSet<long> all = [];
        for (int p = 0; p < lanes.Length; p++)
        {
            FixedDistinctSlot<long> lane = lanes[p] = Ungrouped();
            HashSet<long> own = [];
            for (int batch = 1; batch <= 20; batch++)
            {
                long[] values = [.. Enumerable.Range(0, 3_000).Select(_ => random.Next(40_000) * (p == 1 ? otherStep : step))];
                ulong[] kept = batch % 2 == 0 ? [.. Enumerable.Range(0, (values.Length + 63) / 64).Select(_ => (ulong)random.NextInt64())] : [];
                Step(lane, batch, values, kept, byRows: batch % 3 == 0);
                own.UnionWith(values.Where((_, row) => kept.Length == 0 || ((kept[row >> 6] >> (row & 63)) & 1) != 0));
            }

            Assert.Equal(own.Count, lane.Result(0));
            all.UnionWith(own);
        }

        FixedDistinctSlot<long> series = Ungrouped();
        foreach (FixedDistinctSlot<long> lane in lanes)
        {
            series.MergeFrom(lane, [0], [0]);
        }

        Assert.Equal(all.Count, series.Result(0));
    }

    private static void Step(FixedDistinctSlot<long> slot, int batch, long[] values, ulong[] kept, bool byRows = false)
    {
        CanonicalArena arena = new CanonicalArena();
        VortexBuffer buffer = arena.Allocate(values.Length * sizeof(long), sizeof(long), out Span<byte> bytes);
        MemoryMarshal.AsBytes<long>(values).CopyTo(bytes);
        int node = arena.AddPrimitive(Types.Primitive(PType.I64, Nullability.NonNullable), values.Length, Validity.NonNullable, PType.I64, buffer);
        BatchInput input = new BatchInput(batch, arena, node, values.Length, kept);
        if (byRows)
        {
            slot.StepRows(input, new int[values.Length]);
        }
        else
        {
            slot.StepRange(input, 0, values.Length, 0);
        }
    }

    // The values of lanes, some of which hold bits and some a set, written a share of them after the other and read back: each
    // counts once, whichever lanes held it.
    [Theory]
    [InlineData(1, 1)]
    [InlineData(1, 1_000_003)]
    public void SharesOfBitsAndOfSetsCountOnce(long step, long otherStep)
    {
        Random random = new Random(10);
        FixedDistinctSlot<long>[] lanes = [Ungrouped(), Ungrouped()];
        HashSet<long> all = [];
        for (int batch = 1; batch <= 30; batch++)
        {
            for (int p = 0; p < lanes.Length; p++)
            {
                long[] values = [.. Enumerable.Range(0, 3_000).Select(_ => random.Next(-20_000, 60_000) * (p == 0 ? step : otherStep))];
                Step(lanes[p], batch, values, []);
                all.UnionWith(values);
            }
        }

        FixedDistinctSlot<long> read = Ungrouped();
        for (int share = 0; share < 8; share++)
        {
            foreach (FixedDistinctSlot<long> lane in lanes)
            {
                for (long cursor = 0; cursor >= 0;)
                {
                    SpillBuffer chunk = new SpillBuffer();
                    lane.WriteSome(0, chunk, new HashShare(share, Bits: 3), most: 16 << 10, ref cursor);
                    SpillReader reader = new SpillReader(chunk.Chunk);
                    read.ReadStates(ref reader, 1);
                    chunk.Release();
                }
            }

            read.PassDone(last: share == 7);
        }

        Assert.Equal(all.Count, read.Result(0));
    }

    private static FixedDistinctSlot<long> Ungrouped()
    {
        FixedDistinctSlot<long> slot = new FixedDistinctSlot<long>(StorageKind.Primitive);
        slot.Ungrouped();
        slot.EnsureGroups(1);
        return slot;
    }

    private static HashSet<(int, TValue)> Walked<TValue>(DistinctPairs<TValue>.Walk walk)
        where TValue : unmanaged, IEquatable<TValue>
    {
        HashSet<(int, TValue)> pairs = [];
        while (walk.Next(out int group, out TValue value))
        {
            Assert.True(pairs.Add((group, value)));
        }

        return pairs;
    }

    private static DistinctPairs<long> Filled(int groups, int perGroup, long step, out HashSet<(int, long)> expected)
    {
        DistinctPairs<long> pairs = new DistinctPairs<long>();
        pairs.EnsureGroups(groups);
        expected = [];
        for (int i = 0; i < perGroup; i++)
        {
            for (int group = 0; group < groups; group++)
            {
                long value = ((i * 3L) + group) * step;
                Assert.True(pairs.Add(group, value));
                expected.Add((group, value));
            }
        }

        return pairs;
    }
}
