using System;
using System.Collections.Generic;
using System.Linq;
using Vorticity.Aggregating;
using Vorticity.Buffers;
using Xunit;

namespace Vorticity.Tests.Aggregation;

/// <summary>
/// The pairs of a distinct count laid by part of their values' hash, and the table that counts a share of them: every pair in
/// the part of its value, whichever lane laid it, and each counted once.
/// </summary>
public sealed class LaidPairsTests
{
    private const int Groups = 37;

    [Theory]
    [InlineData(1, 5_000)]
    [InlineData(2, 200_000)]
    public void EachPairOfAShareIsCountedOnceWhicheverLaneLaidIt(int seed, int rows)
    {
        // Two lanes, each with numbers of its own for the groups: the second's are the first's backwards.
        Random random = new Random(seed);
        LaidPairs<long>[] lanes = [new LaidPairs<long>(TableArrays.Uncounted), new LaidPairs<long>(TableArrays.Uncounted)];
        int[][] maps = [[.. Enumerable.Range(0, Groups)], [.. Enumerable.Range(0, Groups).Reverse()]];
        HashSet<(int, long)> expected = [];
        for (int row = 0; row < rows; row++)
        {
            int lane = random.Next(2);
            int group = random.Next(Groups);
            long value = random.Next(rows / 2);
            lanes[lane].Add([group], [value]);
            expected.Add((maps[lane][group], value));
        }

        Assert.Equal(rows, lanes[0].Count + lanes[1].Count);
        long[] counts = new long[Groups];
        PairSet<long> set = new PairSet<long>(TableArrays.Uncounted);
        const int ShareBits = 4;
        for (int share = 0; share < 1 << ShareBits; share++)
        {
            (int from, int to) = LaidPairs<long>.PartsOf(new HashShare(share, ShareBits));
            for (int part = from; part < to; part++)
            {
                for (int lane = 0; lane < lanes.Length; lane++)
                {
                    LaidPairs<long>.Walk walk = lanes[lane].Of(part);
                    while (walk.Next(out ReadOnlySpan<PairEntry<long>> run))
                    {
                        set.Add(run, maps[lane]);
                    }
                }
            }

            set.CountInto(counts);
            Assert.Equal(0, set.Count);
        }

        Assert.Equal(Enumerable.Range(0, Groups).Select(group => (long)expected.Count(pair => pair.Item1 == group)), counts);
        set.Release();
        Array.ForEach(lanes, static lane => lane.Release());
    }

    [Fact]
    public void AShareIsPutInTheOrderOfItsGroupsWithAllOfItsValues()
    {
        Random random = new Random(3);
        LaidPairs<int> laid = new LaidPairs<int>(TableArrays.Uncounted);
        List<(int Group, int Value)> pairs = [];
        for (int row = 0; row < 40_000; row++)
        {
            (int group, int value) = (random.Next(Groups), random.Next());
            laid.Add(group, [value]);
            pairs.Add((group, value));
        }

        ScratchBlock<int> values = default;
        ScratchBlock<int> starts = default;
        List<(int, int)> read = [];
        for (int share = 0; share < LaidPairs<int>.Parts; share++)
        {
            HashShare of = new HashShare(share, LaidPairs<int>.PartBits);
            laid.Order(of, Groups, ref values, ref starts);
            for (int group = 0; group < Groups; group++)
            {
                foreach (int value in values.AsSpan(starts[group], starts[group + 1] - starts[group]))
                {
                    Assert.True(of.Holds(DistinctValues<int>.Hash(value)));
                    read.Add((group, value));
                }
            }
        }

        Assert.Equal(pairs.Order(), read.Order());
        Scratch.Return(ref values);
        Scratch.Return(ref starts);
        laid.Release();
    }

    [Theory]
    [InlineData(10, true)]
    [InlineData(1_000_000, false)]
    public void PairsThatComeBackOftenAreToldFromPairsThatDoNot(int values, bool repeats)
    {
        Random random = new Random(5);
        LaidPairs<long> laid = new LaidPairs<long>(TableArrays.Uncounted);
        for (int row = 0; row < 100_000; row++)
        {
            laid.Add(0, [random.Next(values)]);
        }

        Assert.Equal(repeats, laid.Repeats());
        laid.Release();
    }
}
