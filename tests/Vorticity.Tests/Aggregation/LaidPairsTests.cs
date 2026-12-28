using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Aggregating;
using Vorticity.Buffers;
using Xunit;

namespace Vorticity.Tests.Aggregation;

/// <summary>
/// The pairs of a distinct count laid as their rows gave them and counted by parts once the last row is read: they count what
/// a table of them counts, on one lane and several, for integers, floats, texts and decimals, whatever read them first makes
/// of them, and they are a table again when they repeat.
/// </summary>
public sealed partial class LaidPairsTests
{
    private const int Groups = 300;
    private const int First = 65_536;

    [Theory]
    [InlineData(1, 1)]
    [InlineData(1, 4)]
    [InlineData(3, 1)]
    [InlineData(3, 4)]
    public async Task PairsLaidCountWhatTheirRowsHold(int lanes, int degree)
    {
        await using VortexSession session = VortexSession.Create(options => options.MaxDegreeOfParallelism = 4);
        await CountsAsync<long>(session, lanes, degree, static mix => (long)(mix % 3_000_000) * 1_000_003);
        await CountsAsync<double>(session, lanes, degree, static mix => (mix % 1_000) switch
        {
            0 => double.NaN,
            1 => 0.0,
            2 => -0.0,
            3 => BitConverter.UInt64BitsToDouble(0xFFF8_0000_0000_0001),
            _ => (mix % 3_000_000) / 7.0,
        });
        await CountsAsync<Int128>(session, lanes, degree, static mix => (Int128)(mix % 3_000_000) << 70);
        await CountsAsync<byte>(session, lanes, degree, static mix => (byte)mix, lays: false);
    }

    /// <summary>Each lane numbers the groups its own way, one lane holds a table and the rest lay their pairs.</summary>
    private static async Task CountsAsync<TValue>(VortexSession session, int lanes, int degree, Func<ulong, TValue> valueOf, bool lays = true)
        where TValue : unmanaged, IEquatable<TValue>
    {
        HashSet<(int, TValue)> expected = [];
        DistinctPairs<TValue>[] all = new DistinctPairs<TValue>[lanes];
        int[][] maps = new int[lanes][];
        for (int p = 0; p < lanes; p++)
        {
            int[] map = maps[p] = [.. Enumerable.Range(0, Groups).Select(g => (g + (p * 7)) % Groups)];
            DistinctPairs<TValue> pairs = all[p] = new DistinctPairs<TValue>();
            pairs.EnsureGroups(Groups);
            long[] counts = new long[Groups];
            int rows = p == 2 ? 1_000 : 150_000 + p;
            for (int from = 0; from < rows; from += First)
            {
                int length = Math.Min(First, rows - from);
                int[] groups = new int[length];
                TValue[] values = new TValue[length];
                for (int i = 0; i < length; i++)
                {
                    ulong mix = Mix((ulong)(from + i + (p * 50_000)));
                    groups[i] = (int)((mix >> 40) % Groups);
                    values[i] = valueOf(mix);
                    expected.Add((map[groups[i]], values[i]));
                }

                pairs.AddMany(groups, values, counts);
                if (from == 0 && rows > First)
                {
                    pairs.TryLay(First, 1_000_000, Groups, memory: null, lanes, counts);
                    Assert.Equal(lays, pairs.Laid is not null);
                    Assert.True(!lays || counts.AsSpan().IndexOfAnyExcept(0L) < 0);
                }
            }
        }

        long[] want = new long[Groups];
        foreach ((int group, _) in expected)
        {
            want[group]++;
        }

        Block<long> got = Blocks.Allocate<long>(Groups);
        using QueryMemory memory = new QueryMemory(new QueryMemoryBudget(1L << 30));
        await PairedParts.CountAsync(all, null, 0, maps, Groups, 16, new Vorticity.Execution.Spread(session.Lanes, degree), memory, got, Ct);
        Assert.Equal(want, got.AsSpan(0, Groups).ToArray());
    }

    /// <summary>What reads the pairs before they are counted makes a table of them: each once, counted at its group, walked by group, kept or cleared as a table's.</summary>
    [Fact]
    public void PairsLaidMadeATableAreHeldEachOnce()
    {
        (DistinctPairs<long> pairs, long[] counts, HashSet<(int Group, long Value)> met) = Laid(120_000, 1_000_000);
        Assert.Throws<InvalidOperationException>(() => pairs.All());
        pairs.Settle(counts);
        Assert.Null(pairs.Laid);
        Assert.Equal(met.Count, pairs.Count);
        Assert.Equal(met.GroupBy(pair => pair.Group).OrderBy(g => g.Key).Select(g => (long)g.Count()), counts);
        HashSet<long> seventh = [];
        DistinctPairs<long>.Walk walk = pairs.Of(7);
        while (walk.Next(out _, out long value))
        {
            Assert.True(seventh.Add(value));
        }

        Assert.Equal(met.Where(pair => pair.Group == 7).Select(pair => pair.Value).ToHashSet(), seventh);
        (int again, long known) = met.First();
        Assert.False(pairs.Add(again, known));
        Assert.True(pairs.Add(again, -1));
        pairs.Release();
    }

    [Fact]
    public void PairsLaidAreKeptAndClearedByGroup()
    {
        (DistinctPairs<long> pairs, long[] counts, HashSet<(int Group, long Value)> met) = Laid(90_000, 1_000_000);
        pairs.Keep([3, 250]);
        Assert.NotNull(pairs.Laid);
        pairs.Settle(counts);
        Assert.Equal(met.Count(pair => pair.Group == 3), counts[0]);
        Assert.Equal(met.Count(pair => pair.Group == 250), counts[1]);

        (pairs, _, _) = Laid(90_000, 1_000_000);
        pairs.Clear();
        Assert.Null(pairs.Laid);
        Assert.Equal(0, pairs.Count);
        pairs.EnsureGroups(1);
        Assert.True(pairs.Add(0, 5));
        Assert.False(pairs.Add(0, 5));
    }

    /// <summary>
    /// Pairs laid are walked group by group where they lie, as a lane writes them to the scratch to give their memory back:
    /// nothing is taken for it, and each group's values are those its rows brought.
    /// </summary>
    [Fact]
    public void PairsLaidAreWalkedByGroupWithNothingTaken()
    {
        using QueryMemory memory = new QueryMemory(new QueryMemoryBudget(1L << 30));
        TableArrays account = new TableArrays(memory);
        (DistinctPairs<long> pairs, _, HashSet<(int Group, long Value)> met) = Laid(200_000, 1_000_000, account);
        (long held, long handed) = (memory.Held, account.Handed);
        pairs.Order();
        Assert.Equal(met.Count, WalkedByGroup(pairs, met));
        Assert.Equal(held, memory.Held);
        Assert.Equal(handed, account.Handed);

        // Counted by parts no more, and let go as any other.
        Assert.Throws<InvalidOperationException>(() => pairs.Settle(new long[Groups]));
        pairs.Clear();
        pairs.EnsureGroups(1);
        Assert.True(pairs.Add(0, 5));
        pairs.Release();
    }

    /// <summary>
    /// Two lanes' pairs merged when one of them holds them laid count what their rows hold, each lane's groups numbered its own
    /// way: the slabs of the second change hands, or are given back as they are read when its values are numbered another way.
    /// </summary>
    [Theory]
    [InlineData(200_000, 180_000, false)]
    [InlineData(200_000, 180_000, true)]
    [InlineData(200_000, 1_000, false)]
    [InlineData(200_000, 1_000, true)]
    [InlineData(1_000, 200_000, false)]
    [InlineData(1_000, 200_000, true)]
    public async Task PairsLaidMergeWithNoTableMade(int rows, int others, bool renumbered)
    {
        const int Values = 400_000;
        await using VortexSession session = VortexSession.Create(static options => options.MaxDegreeOfParallelism = 2);
        using QueryMemory memory = new QueryMemory(new QueryMemoryBudget(1L << 30));
        int[] map = [.. Enumerable.Range(0, Groups).Select(static g => (g + 11) % Groups)];
        int[] numbers = [.. Enumerable.Range(0, Values).Select(static v => Values - 1 - v)];
        HashSet<(int Group, int Value)> met = [];
        TableArrays first = new TableArrays(memory);
        TableArrays second = new TableArrays(memory);
        long[] counts = new long[Groups];
        DistinctPairs<int> into = Numbered(rows, 0, first, counts, (g, v) => met.Add((g, v)));
        DistinctPairs<int> from = Numbered(others, 77_000, second, new long[Groups], (g, v) => met.Add((map[g], renumbered ? numbers[v] : v)));
        long most = Math.Max(memory.Peak, memory.Held + (5L << 20));
        Assert.True(into.TryMergeLaid(from, map, renumbered ? numbers : default, counts));

        // Two slabs at most beside those there were, the one filled and the one read, and the lanes' quarters of a megabyte ahead.
        Assert.InRange(memory.Peak, 0, most);
        Assert.All(counts, static count => Assert.Equal(0, count));
        Block<long> got = Blocks.Allocate<long>(Groups);
        int[] own = [.. Enumerable.Range(0, Groups)];
        await PairedParts.CountAsync([into], null, 0, [own], Groups, 16, new Vorticity.Execution.Spread(session.Lanes, 2), memory, got, Ct);
        Assert.Equal(own.Select(g => (long)met.Count(pair => pair.Group == g)), got.AsSpan(0, Groups).ToArray());
        from.Release();
    }

    private static DistinctPairs<int> Numbered(int rows, int start, TableArrays account, long[] counts, Action<int, int> met)
    {
        DistinctPairs<int> pairs = new DistinctPairs<int>(packs: false);
        pairs.Govern(account);
        pairs.EnsureGroups(Groups);
        for (int i = 0; i < rows; i++)
        {
            ulong mix = Mix((ulong)(start + i));
            (int group, int value) = ((int)((mix >> 40) % Groups), (int)(mix % 400_000));
            met(group, value);
            counts[group] += pairs.Add(group, value) ? 1 : 0;
            if (i == First - 1)
            {
                pairs.TryLay(First, 1_000_000, Groups, memory: null, lanes: 1, counts);
                Assert.NotNull(pairs.Laid);
            }
        }

        return pairs;
    }

    private static int WalkedByGroup(DistinctPairs<long> pairs, HashSet<(int Group, long Value)> met)
    {
        HashSet<(int Group, long Value)> walked = [];
        for (int group = 0; group < Groups; group++)
        {
            DistinctPairs<long>.Walk walk = pairs.Of(group);
            while (walk.Next(out int of, out long value))
            {
                Assert.Equal(group, of);
                Assert.Contains((group, value), met);
                walked.Add((group, value));
            }
        }

        return walked.Count;
    }

    /// <summary>Pairs that come back after the first rows, all new, are a table's from there on, and a few values of many groups are never laid.</summary>
    [Fact]
    public void PairsThatRepeatAreHeldEachOnce()
    {
        (DistinctPairs<long> pairs, long[] counts, HashSet<(int Group, long Value)> met) = Laid(First, 1_000_000);
        int[] groups = new int[First];
        long[] values = new long[First];
        for (int round = 0; round < 12; round++)
        {
            for (int i = 0; i < First; i++)
            {
                (groups[i], values[i]) = Pair(i);
            }

            pairs.AddMany(groups, values, counts);
        }

        Assert.Null(pairs.Laid);
        Assert.Equal(met.Count, pairs.Count);
        Assert.Equal(met.Count, counts.Sum());

        DistinctPairs<long> few = new DistinctPairs<long>();
        few.EnsureGroups(First);
        long[] of = new long[First];
        few.AddMany([.. Enumerable.Range(0, First)], [.. Enumerable.Range(0, First).Select(i => (i % 5) * 1_000_000_007L)], of);
        few.TryLay(First, 1_000_000, 1_000_000, memory: null, lanes: 1, of);
        Assert.Null(few.Laid);
        Assert.Equal(First, of.Sum());
    }

    /// <summary>A memory that does not grant the rows, few pairs, or groups many for their pairs on several lanes: a table.</summary>
    [Theory]
    [InlineData(1_000_000, 1L << 30, Groups, 1, true)]
    [InlineData(1_000_000, 1L << 24, Groups, 1, false)]
    [InlineData(100_000, 1L << 30, Groups, 1, false)]
    [InlineData(1_000_000, 1L << 30, 500_000, 1, true)]
    [InlineData(1_000_000, 1L << 30, 500_000, 4, false)]
    public void TheFirstRowsChooseWhetherPairsAreLaid(long expected, long budget, long groups, int lanes, bool laid)
    {
        using QueryMemory memory = new QueryMemory(new QueryMemoryBudget(budget));
        DistinctPairs<long> pairs = new DistinctPairs<long>();
        pairs.EnsureGroups(Groups);
        long[] counts = new long[Groups];
        for (int i = 0; i < First; i++)
        {
            (int group, long value) = Pair(i);
            counts[group] += pairs.Add(group, value) ? 1 : 0;
        }

        pairs.TryLay(First, expected, groups, memory, lanes, counts);
        Assert.Equal(laid, pairs.Laid is not null);
        Assert.Equal(laid ? 0 : First, counts.Sum());
        pairs.Settle(counts);
        Assert.Equal(First, counts.Sum());
        pairs.Release();
    }

    [Theory]
    [InlineData(1, null, 0)]
    [InlineData(4, null, 0)]
    [InlineData(4, true, 0)]
    [InlineData(4, false, 0)]
    [InlineData(1, null, 48)]
    [InlineData(4, null, 48)]
    public async Task AGroupByCountsWhatItCountsThroughATable(int degree, bool? inParts, int budgetMegabytes)
    {
        const int Rows = 700_000;
        Row[] rows = new Row[Rows];
        for (int i = 0; i < Rows; i++)
        {
            ulong mix = Mix((ulong)i);
            rows[i] = new Row(
                i % 97 == 0 ? null : (int)(mix % 500), (long)(mix >> 1) / 3, i % 11 == 0 ? null : (mix % 1_000 == 0 ? double.NaN : (mix >> 20) / 3.0), $"v{mix % 5_000_000}", (int)(mix >> 33));
        }

        string path = Path.Combine(AppContext.BaseDirectory, $"laid-{Guid.NewGuid():N}.vortex");
        try
        {
            await using VortexSession session = VortexSession.Create(options =>
            {
                options.MaxDegreeOfParallelism = degree;
                if (budgetMegabytes > 0)
                {
                    options.MemoryBudget = new QueryMemoryBudget((long)budgetMegabytes << 20);
                }
            });
            await using (VortexFileWriter writer = session.CreateWriter<Row>(path))
            {
                await writer.WriteAsync<Row>(rows, Ct);
                await writer.CompleteAsync(Ct);
            }

            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            foreach (bool filtered in (bool[])[false, true])
            {
                foreach (bool lays in (bool[])[false, true])
                {
                    Scan<Row> scan = filtered ? file.Scan<Row>().Where(r => r.Few > 1 << 28) : file.Scan<Row>();
                    Vorticity.Aggregation query = scan.GroupBy(r => r.Key)
                        .Select(g => (g.Key, g.CountDistinct(x => x.Wide), g.CountDistinct(x => x.Real), g.CountDistinct(x => x.Text), g.Count()));
                    query.Plan.LaysPairs = lays;
                    query.Plan.MergeInParts = inParts;
                    List<Counts> got = [];
                    await foreach (Counts counts in query.As<Counts>().ToRecordsAsync(Ct))
                    {
                        got.Add(counts);
                    }

                    Assert.Equal(
                        rows.Where(r => !filtered || r.Few > 1 << 28).GroupBy(r => r.Key).Select(g => new Counts(
                            g.Key, g.Select(r => r.Wide).Distinct().Count(), g.Select(r => r.Real).Where(v => v is not null).Distinct().Count(), g.Select(r => r.Text).Distinct().Count(), g.Count()))
                            .OrderBy(c => c.Key),
                        got.OrderBy(c => c.Key));
                    Assert.True(lays ? query.Plan.LastLaidPairs > 0 || budgetMegabytes > 0 : query.Plan.LastLaidPairs == 0, $"{query.Plan.LastLaidPairs:N0} pairs laid");
                }
            }
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    private static (DistinctPairs<long> Pairs, long[] Counts, HashSet<(int Group, long Value)> Met) Laid(int rows, long expected, TableArrays? account = null)
    {
        DistinctPairs<long> pairs = new DistinctPairs<long>();
        pairs.Govern(account ?? TableArrays.Uncounted);
        pairs.EnsureGroups(Groups);
        long[] counts = new long[Groups];
        HashSet<(int Group, long Value)> met = [];
        for (int i = 0; i < rows; i++)
        {
            (int group, long value) = Pair(i);
            met.Add((group, value));
            counts[group] += pairs.Add(group, value) ? 1 : 0;
            if (i == First - 1)
            {
                pairs.TryLay(First, expected, Groups, memory: null, lanes: 1, counts);
                Assert.NotNull(pairs.Laid);
            }
        }

        return (pairs, counts, met);
    }

    private static (int Group, long Value) Pair(int row)
    {
        ulong mix = Mix((ulong)row);
        return ((int)((mix >> 40) % Groups), (long)(mix >> 2));
    }

    private static ulong Mix(ulong value)
    {
        value *= 0x9E37_79B9_7F4A_7C15UL;
        value ^= value >> 32;
        value *= 0xBF58_476D_1CE4_E5B9UL;
        return value ^ (value >> 29);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [VortexRecord]
    public readonly partial record struct Row(int? Key, long Wide, double? Real, string Text, int Few);

    [VortexRecord]
    public readonly partial record struct Counts(int? Key, long Wide, long Real, long Text, long Rows);
}
