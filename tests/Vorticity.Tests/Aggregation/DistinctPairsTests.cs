using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Aggregating;
using Xunit;

namespace Vorticity.Tests.Aggregation;

/// <summary>
/// The pairs of a distinct count chained by group: a merge of some groups
/// takes their pairs alone, keeping some groups keeps theirs alone, and a group by counts each value
/// once a group whether its lanes merge in series, in many parts, or as it streams.
/// </summary>
public sealed partial class DistinctPairsTests
{
    private const int Rows = 240_000;

    // The hash of a pair adds its group to the low bits of its value's: a value's pairs over a thousand
    // groups filled runs of slots in a row, which linear probing walked to their end, 34 s for a count by
    // a thousand keys where a million took 1.6. Their homes spread: placed as the table places them,
    // 200 000 pairs at 38 % load land a few slots from home, and no further.
    [Fact]
    public void PairsOfFewGroupsAndManyValuesSpreadOverTheTable()
    {
        const int Length = 1 << 19;
        bool[] taken = new bool[Length];
        int longest = 0;
        for (long value = 0; value < 200; value++)
        {
            for (int group = 0; group < 1_000; group++)
            {
                int home = DistinctPairs<long>.HomeOf(group, value * 7_919, Length);
                int at = home;
                while (taken[at])
                {
                    at = (at + 1) & (Length - 1);
                }

                taken[at] = true;
                longest = Math.Max(longest, (at - home) & (Length - 1));
            }
        }

        Assert.True(longest < 64, $"a pair landed {longest} slots past its home");
    }

    [Fact]
    public void AMergeOfSomeGroupsTakesTheirPairsAlone()
    {
        DistinctPairs<long> source = Filled(groups: 10, perGroup: 50);
        DistinctPairs<long> target = new DistinctPairs<long>();
        target.EnsureGroups(2);

        // Groups 3 and 7 of the source into groups 0 and 1, group 7 twice: its pairs are there already.
        Assert.Equal(50, target.MergeGroup(source, from: 3, into: 0));
        Assert.Equal(50, target.MergeGroup(source, from: 7, into: 1));
        Assert.Equal(0, target.MergeGroup(source, from: 7, into: 1));
        Assert.Equal(100, target.Count);
        Assert.False(target.Add(0, Value(3, 0)));
        Assert.True(target.Add(0, Value(7, 0)));
    }

    [Fact]
    public void AMergeOfEveryGroupMapsEachAndCountsTheNewPairs()
    {
        DistinctPairs<long> source = Filled(groups: 4, perGroup: 30);
        DistinctPairs<long> target = Filled(groups: 2, perGroup: 30);
        long[] counts = [30, 30];

        // Groups 0 and 1 meet the target's own, which hold the same values; 2 and 3 fold into them.
        target.MergeAll(source, [0, 1, 0, 1], counts);
        Assert.Equal([60, 60], counts);
        Assert.Equal(120, target.Count);
    }

    /// <summary>
    /// The first rows of a count to come foretell pairs that bits hold for less than a table: they are bits from there, for
    /// values past those the first rows met too, and count what a table counts. A memory without room for them, or rows
    /// that will give no more pairs, leaves the table.
    /// </summary>
    [Theory]
    [InlineData(4_000_000, 1L << 30, true)]
    [InlineData(4_000_000, 1L << 20, false)]
    [InlineData(70_000, 1L << 30, false)]
    public void TheFirstRowsOfACountChooseTheFormOfItsPairs(long expected, long budget, bool bits)
    {
        const int Groups = 100;
        const int First = 65_536;
        using QueryMemory memory = new QueryMemory(new QueryMemoryBudget(budget));
        DistinctPairs<int> pairs = new DistinctPairs<int>();
        pairs.EnsureGroups(Groups);
        HashSet<(int Group, int Value)> met = [];
        for (int row = 0; row < First; row++)
        {
            Add(row, 1_000_000);
        }

        Assert.Null(pairs.Bits);
        pairs.Foretell(First, expected, Groups, memory, lanes: 1);
        Assert.Equal(bits, pairs.Bits is not null);
        Assert.Equal(met.Count, pairs.Count);
        for (int row = First; row < 2 * First; row++)
        {
            Add(row, 1_040_000);
        }

        Assert.Equal(bits, pairs.Bits is not null);
        Assert.Equal(met.Count, pairs.Count);

        void Add(int row, int span)
        {
            ulong mix = (ulong)row * 0x9E37_79B9_7F4A_7C15UL;
            (int Group, int Value) pair = ((int)((mix >> 50) % Groups), (int)((mix >> 20) % (ulong)span));
            Assert.Equal(met.Add(pair), pairs.Add(pair.Group, pair.Value));
        }
    }

    [Fact]
    public void KeepingGroupsKeepsTheirPairsUnderTheirNewNumbers()
    {
        DistinctPairs<long> pairs = Filled(groups: 10, perGroup: 20);
        pairs.Keep([2, 9]);
        Assert.Equal(40, pairs.Count);
        Assert.False(pairs.Add(0, Value(2, 5)));
        Assert.False(pairs.Add(1, Value(9, 19)));
        Assert.True(pairs.Add(0, Value(9, 19)));
    }

    [Theory]
    [InlineData(4, true)]
    [InlineData(4, false)]
    [InlineData(14, true)]
    public async Task AGroupByCountsEachValueOnceAGroupWhateverItsMerge(int degree, bool inParts)
    {
        Row[] rows = Rows_(sorted: false);
        string path = await WriteAsync(rows);
        try
        {
            await using VortexSession session = VortexSession.Create(options => options.MaxDegreeOfParallelism = degree);
            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            Vorticity.Aggregation query = file.Scan<Row>()
                .GroupBy(r => r.Key)
                .Select(g => (g.Key, g.CountDistinct(x => x.Value), g.CountDistinct(x => x.Text)));
            query.Plan.MergeInParts = inParts;
            query.Plan.MergeParts = inParts ? 64 : null;
            Dictionary<int, KeyCounts> got = (await ListAsync(query.As<KeyCounts>())).ToDictionary(c => c.Key);
            Assert.Equal(Expected(rows), got);
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    // Sixty thousand groups and one that holds most of the pairs, a dominant customer's: merged in series, the lanes' pairs
    // go by parts, which a cut by group would leave lopsided, the dominant group's part on one worker; cut by the pairs'
    // hash instead, each value still counts once a group.
    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public async Task AGroupThatHoldsMostPairsCountsEachValueOnce(int degree)
    {
        Row[] rows = Rows_(sorted: false);
        for (int row = 0; row < rows.Length; row += 4)
        {
            rows[row] = rows[row] with { Key = 7 };
        }

        for (int row = 1; row < rows.Length; row += 4)
        {
            rows[row] = new Row(7, 1_000 + row, $"w-{row}");
        }

        string path = await WriteAsync(rows);
        try
        {
            await using VortexSession session = VortexSession.Create(options => options.MaxDegreeOfParallelism = degree);
            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            Vorticity.Aggregation query = file.Scan<Row>()
                .GroupBy(r => r.Key)
                .Select(g => (g.Key, g.CountDistinct(x => x.Value), g.CountDistinct(x => x.Text)));
            query.Plan.MergeInParts = false;
            Dictionary<int, KeyCounts> got = (await ListAsync(query.As<KeyCounts>())).ToDictionary(c => c.Key);
            Assert.Equal(Expected(rows), got);
            Assert.True(got[7].Values > Rows / 4, $"group 7 holds {got[7].Values} values");
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    // A group that holds half the rows' distinct values, under the whole budget and under a fifth and a tenth of the group
    // by's peak. A spill cuts its parts by group, and the one group's pairs go whole to one part: once the budget does not
    // hold them, that part is merged in passes, each counting a share of the values, and each value still counts once a
    // group; the budget is whole again and no file is left.
    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public async Task AGroupWhosePairsPassTheBudgetIsCountedInPasses(int degree)
    {
        Row[] rows = Rows_(sorted: false);
        for (int row = 0; row < rows.Length; row += 2)
        {
            rows[row] = new Row(7, 1_000 + row, $"w-{row}");
        }

        string path = await WriteAsync(rows);
        string scratch = TestScratch.Create("vorticity-pairs-");
        try
        {
            long peak = 0;
            foreach (int share in (int[])[1, 5, 10])
            {
                QueryMemoryBudget budget = new QueryMemoryBudget(share == 1 ? 1L << 30 : peak / share);
                await using VortexSession session = VortexSession.Create(options =>
                {
                    options.MaxDegreeOfParallelism = degree;
                    options.MemoryBudget = budget;
                    options.ScratchDirectory = scratch;
                });
                await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
                Vorticity.Aggregation query = file.Scan<Row>()
                    .With(new ScanOptions { BatchRows = 4_096 })
                    .GroupBy(r => r.Key)
                    .Select(g => (g.Key, g.CountDistinct(x => x.Value), g.CountDistinct(x => x.Text)));
                query.Plan.MergeInParts = false;
                Assert.Equal(Expected(rows), (await ListAsync(query.As<KeyCounts>())).ToDictionary(c => c.Key));
                if (share == 1)
                {
                    peak = budget.PeakBytes;
                }
                else
                {
                    // A fifth holds them in one pass when the lanes happen to have written the rest: under the budget, but for
                    // the pages of the scratch and those each lane has begun.
                    long most = budget.CeilingBytes + (512L << 10) + (degree * (128L << 10));
                    Assert.True(
                        query.Plan.LastRun?.MergePasses > 1 || (share == 5 && budget.PeakBytes <= most),
                        $"one pass under {budget.CeilingBytes:N0} bytes of {peak:N0}, {budget.PeakBytes:N0} held at once");
                }

                Assert.Equal(0, budget.ReservedBytes);
            }

            Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
            System.IO.File.Delete(path);
        }
    }

    // The dominant group again, its values far apart, a sum beside its distinct count and the plan as it comes: a part merged
    // in passes merges the sum in its first pass alone, each value counted once a group and each row summed once.
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task ASumBesideADistinctCountMergedInPassesIsTakenOnce(int degree)
    {
        Row[] rows = Rows_(sorted: false);
        for (int row = 0; row < rows.Length; row += 2)
        {
            rows[row] = new Row(7, row * 7_919, $"w-{row}");
        }

        Dictionary<int, KeyValuesSum> expected = rows.GroupBy(r => r.Key).ToDictionary(
            g => g.Key,
            g => new KeyValuesSum(g.Key, g.Select(r => r.Value).Distinct().Count(), g.Sum(r => r.Value)));
        string path = await WriteAsync(rows);
        string scratch = TestScratch.Create("vorticity-pairs-");
        try
        {
            long peak = 0;
            foreach (int share in (int[])[1, 10])
            {
                QueryMemoryBudget budget = new QueryMemoryBudget(share == 1 ? 1L << 30 : peak / share);
                await using VortexSession session = VortexSession.Create(options =>
                {
                    options.MaxDegreeOfParallelism = degree;
                    options.MemoryBudget = budget;
                    options.ScratchDirectory = scratch;
                });
                await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
                Vorticity.Aggregation query = file.Scan<Row>()
                    .With(new ScanOptions { BatchRows = 4_096 })
                    .GroupBy(r => r.Key)
                    .Select(g => (g.Key, g.CountDistinct(x => x.Value), g.Sum(x => x.Value)));
                Assert.Equal(expected, (await ListAsync(query.As<KeyValuesSum>())).ToDictionary(c => c.Key));
                if (share == 1)
                {
                    peak = budget.PeakBytes;
                }
                else
                {
                    Assert.True(query.Plan.LastRun?.MergePasses > 1, $"one pass under {budget.CeilingBytes:N0} bytes of {peak:N0}, {budget.PeakBytes:N0} held at once");
                }

                Assert.Equal(0, budget.ReservedBytes);
            }

            Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
            System.IO.File.Delete(path);
        }
    }

    [Fact]
    public void PartsOneOfWhichHoldsMoreThanTwiceTheAverageAreLopsided()
    {
        // Two lanes over four parts: 100 pairs in all, an average part of 25.
        Assert.False(PairedParts.Lopsided([[0, 10, 20, 30, 40], [0, 15, 30, 45, 60]], 4));
        Assert.False(PairedParts.Lopsided([[0, 25, 30, 35, 40], [0, 25, 40, 50, 60]], 4));
        Assert.True(PairedParts.Lopsided([[0, 26, 30, 35, 40], [0, 25, 40, 50, 60]], 4));
        Assert.True(PairedParts.Lopsided([[0, 0, 0, 40, 40], [0, 0, 0, 60, 60]], 4));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task AStreamingGroupByKeepsItsOpenGroupsPairs(int degree)
    {
        // The key sorted: the groups go out as they close, and each batch keeps the open ones' pairs.
        Row[] rows = Rows_(sorted: true);
        string path = await WriteAsync(rows);
        try
        {
            await using VortexSession session = VortexSession.Create(options => options.MaxDegreeOfParallelism = degree);
            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            Vorticity.Aggregation query = file.Scan<Row>()
                .GroupBy(r => r.Key)
                .Select(g => (g.Key, g.CountDistinct(x => x.Value), g.CountDistinct(x => x.Text)));
            List<KeyCounts> got = await ListAsync(query.As<KeyCounts>());
            Assert.Equal(Expected(rows), got.ToDictionary(c => c.Key));
            Assert.Equal(got.Select(c => c.Key).Order(), got.Select(c => c.Key));

            // It streamed: it held about a batch's groups at once, kept from one batch to the next.
            long peak = ((AggregationQuery)query.Query).PeakGroups;
            Assert.True(peak * 3 < got.Count, $"the group by held {peak} of {got.Count} groups at once");
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    [Theory]
    [InlineData(4)]
    [InlineData(14)]
    public async Task ACountOverTheScanAndByAFewGroupsMergesItsPairsByParts(int degree)
    {
        // A hundred and twenty thousand users over seven days: the lanes' pairs, too many to pour into
        // one table on one thread, merge by parts of their hash.
        Visit[] visits = new Visit[Rows];
        for (int row = 0; row < Rows; row++)
        {
            ulong mix = (ulong)row * 0x9E37_79B9_7F4A_7C15UL;
            long user = (long)((mix >> 16) % 120_000);
            visits[row] = new Visit(row % 7, user, $"user-{user % 90_000}");
        }

        string path = await WriteAsync(visits);
        try
        {
            await using VortexSession session = VortexSession.Create(options => options.MaxDegreeOfParallelism = degree);
            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            Assert.Equal(visits.Select(v => v.User).Distinct().Count(), await file.Scan<Visit>().CountDistinctAsync(v => v.User, Ct));
            Assert.Equal(visits.Select(v => v.Name).Distinct(StringComparer.Ordinal).Count(), await file.Scan<Visit>().CountDistinctAsync(v => v.Name, Ct));

            Vorticity.Aggregation byDay = file.Scan<Visit>()
                .GroupBy(v => v.Day)
                .Select(g => (g.Key, g.CountDistinct(v => v.User), g.CountDistinct(v => v.Name)));
            Dictionary<int, KeyCounts> got = (await ListAsync(byDay.As<KeyCounts>())).ToDictionary(c => c.Key);
            Dictionary<int, KeyCounts> expected = visits.GroupBy(v => v.Day).ToDictionary(
                g => g.Key,
                g => new KeyCounts(g.Key, g.Select(v => v.User).Distinct().Count(), g.Select(v => v.Name).Distinct(StringComparer.Ordinal).Count()));
            Assert.Equal(expected, got);
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    [Theory]
    [InlineData(1, true, false)]
    [InlineData(4, true, false)]
    [InlineData(14, true, false)]
    [InlineData(1, false, false)]
    [InlineData(4, false, true)]
    [InlineData(14, false, false)]
    public async Task AKeyOfFewGroupsCountsEachValueOnceAGroupWhetherItStreamsOrNot(int degree, bool sorted, bool inParts)
    {
        // Two hundred keys the statistics bound. Sorted, the group by streams: each group's values in a
        // set of its own, the sets of the groups a batch closes taken again by those it opens, and the
        // ranges of several lanes followed one into the other. In no order, pairs, merged in series or by
        // parts. The value of zero bits, which no slot holds, every NaN and both zeros of a float, which
        // a count takes as one value each.
        const int rows = 200_000;
        Reading[] readings = new Reading[rows];
        for (int row = 0; row < rows; row++)
        {
            ulong mix = (ulong)row * 0x9E37_79B9_7F4A_7C15UL;
            double real = (row % 89) switch
            {
                0 => double.NaN,
                1 => -0.0,
                2 => 0.0,
                _ => (long)((mix >> 12) % 3_000) / 4.0,
            };
            readings[row] = new Reading((int)((mix >> 24) % 200), row % 97 == 0 ? 0 : (long)((mix >> 8) % 50_000), real);
        }

        if (sorted)
        {
            Array.Sort(readings, (a, b) => a.Key.CompareTo(b.Key));
        }

        string path = await WriteAsync(readings);
        try
        {
            await using VortexSession session = VortexSession.Create(options => options.MaxDegreeOfParallelism = degree);
            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            Vorticity.Aggregation query = file.Scan<Reading>()
                .GroupBy(r => r.Key)
                .Select(g => (g.Key, g.CountDistinct(x => x.Value), g.CountDistinct(x => x.Real)));
            if (inParts)
            {
                query.Plan.MergeInParts = true;
                query.Plan.MergeParts = 64;
            }

            Dictionary<int, KeyReals> got = (await ListAsync(query.As<KeyReals>())).ToDictionary(c => c.Key);
            Dictionary<int, KeyReals> expected = readings.GroupBy(r => r.Key).ToDictionary(
                g => g.Key,
                g => new KeyReals(g.Key, g.Select(r => r.Value).Distinct().Count(), g.Select(r => r.Real).Distinct().Count()));
            Assert.Equal(expected, got);
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    private static Dictionary<int, KeyCounts> Expected(Row[] rows) =>
        rows.GroupBy(r => r.Key).ToDictionary(
            g => g.Key,
            g => new KeyCounts(g.Key, g.Select(r => r.Value).Distinct().Count(), g.Select(r => r.Text).Distinct(StringComparer.Ordinal).Count()));

    /// <summary>Pairs of <paramref name="groups"/> groups, <paramref name="perGroup"/> values each, the values of one group the same in every set.</summary>
    private static DistinctPairs<long> Filled(int groups, int perGroup)
    {
        DistinctPairs<long> pairs = new DistinctPairs<long>();
        pairs.EnsureGroups(groups);
        for (int group = 0; group < groups; group++)
        {
            for (int i = 0; i < perGroup; i++)
            {
                Assert.True(pairs.Add(group, Value(group, i)));
                Assert.False(pairs.Add(group, Value(group, i)));
            }
        }

        return pairs;
    }

    /// <summary>The <paramref name="i"/>-th value a group was filled with: its own, apart from any other group's.</summary>
    private static long Value(int group, int i) => ((long)group << 32) | (uint)i;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Sixty thousand keys, a value of a few hundred and a text of a few dozen a row, the keys in no order or sorted.</summary>
    private static Row[] Rows_(bool sorted)
    {
        Row[] rows = new Row[Rows];
        for (int row = 0; row < Rows; row++)
        {
            ulong mix = (ulong)row * 0x9E37_79B9_7F4A_7C15UL;
            rows[row] = new Row((int)((mix >> 24) % 60_000), (long)((mix >> 8) % 300), $"t-{(mix >> 16) % 40:D2}");
        }

        if (sorted)
        {
            Array.Sort(rows, (a, b) => a.Key.CompareTo(b.Key));
        }

        return rows;
    }

    private static async Task<List<T>> ListAsync<T>(Scan<T> scan)
        where T : IVortexRecord<T>
    {
        List<T> rows = [];
        await foreach (T row in scan.ToRecordsAsync(Ct))
        {
            rows.Add(row);
        }

        return rows;
    }

    private static async Task<string> WriteAsync<T>(T[] rows)
        where T : IVortexRecord<T>
    {
        string directory = Path.Combine(AppContext.BaseDirectory, "distinct-pairs");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, $"rows-{Environment.ProcessId}-{Guid.NewGuid():N}.vortex");
        await using (VortexFileWriter writer = VortexSession.Default.CreateWriter<T>(path))
        {
            await writer.WriteAsync<T>(rows, Ct);
            await writer.CompleteAsync(Ct);
        }

        return path;
    }

    [VortexRecord]
    public partial record struct Row(int Key, long Value, string Text);

    [VortexRecord]
    public partial record struct Visit(int Day, long User, string Name);

    [VortexRecord]
    public partial record struct Reading(int Key, long Value, double Real);

    [VortexRecord]
    public partial record struct KeyReals(int Key, long Values, long Reals);

    [VortexRecord]
    public partial record struct KeyCounts(int Key, long Values, long Texts);

    [VortexRecord]
    public partial record struct KeyValuesSum(int Key, long Values, long Sum);
}
