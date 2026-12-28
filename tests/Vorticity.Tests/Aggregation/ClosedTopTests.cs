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
/// The first groups of an order on what the groups hold, where the key is sorted: each lane keeps the best of the groups
/// that have every one of their rows, beside those a range of rows opened or left open, and the answer is LINQ's, ties by
/// key, whatever the order, the filters before it, the windows after it, the degree and the key's type, groups of one row
/// and groups longer than a range among them. An order that reads what is known only once the pass is over, a custom
/// aggregate, a key no statistic says sorted and a window past the most a top keeps hold every group.
/// </summary>
public sealed partial class ClosedTopTests
{
    private const int BatchRows = 4_096;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(14)]
    public async Task TheFirstGroupsOfAnyOrderOnASortedKeyAreThoseOfEveryGroup(int degree)
    {
        (Row[] rows, string path) = await WriteAsync();
        try
        {
            await using VortexSession session = VortexSession.Create(options => options.MaxDegreeOfParallelism = degree);
            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            IGrouping<long, Row>[] all = [.. rows.GroupBy(r => r.Id)];

            // By a sum, from the largest and from the smallest, the groups kept holding every other aggregate and a chosen row.
            foreach (int take in new[] { 1, 10, 700 })
            {
                await CheckAsync(
                    Scan(file).GroupBy(r => r.Id).OrderByDescending(g => g.Sum(r => r.Value)).Take(take).Select(g => (g.Key, g.Count(), g.Sum(r => r.Value), g.First().Name)),
                    all.OrderByDescending(g => g.Sum(r => r.Value)).ThenBy(g => g.Key).Take(take).Select(Whole));
                await CheckAsync(
                    Scan(file).GroupBy(r => r.Id).OrderBy(g => g.Sum(r => r.Value)).Take(take).Select(g => (g.Key, g.Count(), g.Sum(r => r.Value), g.First().Name)),
                    all.OrderBy(g => g.Sum(r => r.Value)).ThenBy(g => g.Key).Take(take).Select(Whole));
            }

            // Ties by thousands, by the key alone or by a second column; windows one after the other.
            await CheckAsync(
                Scan(file).GroupBy(r => r.Id).OrderByDescending(g => g.Count()).Take(500).Select(g => (g.Key, g.Count(), g.Sum(r => r.Value), g.First().Name)),
                all.OrderByDescending(g => g.Count()).ThenBy(g => g.Key).Take(500).Select(Whole));
            await CheckAsync(
                Scan(file).GroupBy(r => r.Id).OrderBy(g => g.Count()).ThenByDescending(g => g.Min(r => r.Value)).ThenByDescending(g => g.Key).Skip(30).Take(60).Skip(10).Take(20)
                    .Select(g => (g.Key, g.Count(), g.Sum(r => r.Value), g.First().Name)),
                all.OrderBy(g => g.Count()).ThenByDescending(g => g.Min(r => r.Value)).ThenByDescending(g => g.Key).Skip(40).Take(20).Select(Whole));

            // A mean, null where no row has a price, whose nulls go last both ways; a text; a number of values.
            await CheckAsync(
                Scan(file).GroupBy(r => r.Id).OrderBy(g => g.Average(r => r.Price)).Take(50).Select(g => (g.Key, g.Count(), g.Sum(r => r.Value), g.First().Name)),
                all.OrderBy(g => g.Average(r => r.Price) is null ? 1 : 0).ThenBy(g => g.Average(r => r.Price)).ThenBy(g => g.Key).Take(50).Select(Whole));
            await CheckAsync(
                Scan(file).GroupBy(r => r.Id).OrderByDescending(g => g.Max(r => r.Name)).Take(50).Select(g => (g.Key, g.Count(), g.Sum(r => r.Value), g.First().Name)),
                all.OrderByDescending(g => g.Select(r => r.Name).Max(StringComparer.Ordinal), StringComparer.Ordinal).ThenBy(g => g.Key).Take(50).Select(Whole));
            await CheckAsync(
                Scan(file).GroupBy(r => r.Id).OrderByDescending(g => g.CountDistinct(r => r.Name)).Take(50).Select(g => (g.Key, g.Count(), g.Sum(r => r.Value), g.First().Name)),
                all.OrderByDescending(g => g.Select(r => r.Name).Distinct().Count()).ThenBy(g => g.Key).Take(50).Select(Whole));

            // Filters before the order, on what a group holds and on two things at once, one that keeps the longest groups
            // alone, those the ranges cut, and one that keeps none; a filter on the rows, which leaves groups without any.
            await CheckAsync(
                Scan(file).GroupBy(r => r.Id).Where(g => g.Count() > 1).Where(g => g.Sum(r => r.Value) < 900 && g.Max(r => r.Value) > 100).OrderByDescending(g => g.Sum(r => r.Value)).Take(80)
                    .Select(g => (g.Key, g.Count(), g.Sum(r => r.Value), g.First().Name)),
                all.Where(g => g.Count() > 1 && g.Sum(r => r.Value) < 900 && g.Max(r => r.Value) > 100).OrderByDescending(g => g.Sum(r => r.Value)).ThenBy(g => g.Key).Take(80).Select(Whole));
            await CheckAsync(
                Scan(file).GroupBy(r => r.Id).Where(g => g.Count() > 100).OrderBy(g => g.Sum(r => r.Value)).Take(80).Select(g => (g.Key, g.Count(), g.Sum(r => r.Value), g.First().Name)),
                all.Where(g => g.Count() > 100).OrderBy(g => g.Sum(r => r.Value)).ThenBy(g => g.Key).Take(80).Select(Whole));
            await CheckAsync(
                Scan(file).GroupBy(r => r.Id).Where(g => g.Count() < 0).OrderBy(g => g.Count()).Take(80).Select(g => (g.Key, g.Count(), g.Sum(r => r.Value), g.First().Name)),
                []);
            await CheckAsync(
                Scan(file).Where(r => r.Value > 700).GroupBy(r => r.Id).OrderByDescending(g => g.Sum(r => r.Value)).Take(80).Select(g => (g.Key, g.Count(), g.Sum(r => r.Value), g.First().Name)),
                rows.Where(r => r.Value > 700).GroupBy(r => r.Id).OrderByDescending(g => g.Sum(r => r.Value)).ThenBy(g => g.Key).Take(80).Select(Whole));

            static Group Whole(IGrouping<long, Row> group) => new Group(group.Key, group.Count(), group.Sum(r => r.Value), group.First().Name);
        }
        finally
        {
            System.IO.File.Delete(path);
        }

        static async Task CheckAsync(Vorticity.Aggregation asked, IEnumerable<Group> expected)
        {
            AggregationQuery query = (AggregationQuery)asked.Query;
            Assert.True(KeyTop.ClosedOf(query, query.Host.Source) is { Closed: true, SharedEdge: null });
            Assert.Equal(expected, await asked.As<Group>().ToRecordsAsync(Ct).ToListAsync(Ct));
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(14)]
    public async Task ANullATextAndAFloatKeyRankAsAWholeNumberDoes(int degree)
    {
        (Row[] rows, string path) = await WriteAsync();
        try
        {
            await using VortexSession session = VortexSession.Create(options => options.MaxDegreeOfParallelism = degree);
            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);

            // The null group, of the first rows of the file, first by its weight, though not on each lane that holds some.
            Vorticity.Aggregation maybe = Scan(file).GroupBy(r => r.Maybe).OrderByDescending(g => g.Sum(r => r.Weight)).Take(20).Select(g => (g.Key, g.Count()));
            Assert.NotNull(KeyTop.ClosedOf((AggregationQuery)maybe.Query, ((AggregationQuery)maybe.Query).Host.Source));
            MaybeCount[] counted = [.. rows.GroupBy(r => r.Maybe).OrderByDescending(g => g.Sum(r => r.Weight)).ThenBy(g => g.Key is null ? 1 : 0).ThenBy(g => g.Key).Take(20).Select(g => new MaybeCount(g.Key, g.Count()))];
            Assert.Null(counted[0].Key);
            Assert.Equal(counted, await maybe.As<MaybeCount>().ToRecordsAsync(Ct).ToListAsync(Ct));

            Vorticity.Aggregation code = Scan(file).GroupBy(r => r.Code).OrderByDescending(g => g.Sum(r => r.Value)).Take(20).Select(g => (g.Key, g.Count()));
            Assert.NotNull(KeyTop.ClosedOf((AggregationQuery)code.Query, ((AggregationQuery)code.Query).Host.Source));
            Assert.Equal(
                rows.GroupBy(r => r.Code).OrderByDescending(g => g.Sum(r => r.Value)).ThenBy(g => g.Key, StringComparer.Ordinal).Take(20).Select(g => new CodeCount(g.Key, g.Count())),
                await code.As<CodeCount>().ToRecordsAsync(Ct).ToListAsync(Ct));

            Vorticity.Aggregation at = Scan(file).GroupBy(r => r.At).OrderBy(g => g.Sum(r => r.Value)).Take(20).Select(g => (g.Key, g.Count()));
            Assert.NotNull(KeyTop.ClosedOf((AggregationQuery)at.Query, ((AggregationQuery)at.Query).Host.Source));
            Assert.Equal(
                rows.GroupBy(r => r.At).OrderBy(g => g.Sum(r => r.Value)).ThenBy(g => g.Key).Take(20).Select(g => new AtCount(g.Key, g.Count())),
                await at.As<AtCount>().ToRecordsAsync(Ct).ToListAsync(Ct));
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task EachLaneHoldsTheBestAloneAndPastTheMostEveryGroup(int degree)
    {
        (Row[] rows, string path) = await WriteAsync();
        try
        {
            await using VortexSession session = VortexSession.Create(options => options.MaxDegreeOfParallelism = degree);
            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            int groups = rows.Select(r => r.Id).Distinct().Count();
            foreach (int take in new[] { 10, KeyTop.MostClosedAlone, KeyTop.MostClosedAlone + 1 })
            {
                Vorticity.Aggregation asked = Scan(file).GroupBy(r => r.Id).OrderByDescending(g => g.Sum(r => r.Value)).Take(take).Select(g => (g.Key, g.Count()));
                AggregationQuery query = (AggregationQuery)asked.Query;
                Assert.Equal(
                    rows.GroupBy(r => r.Id).OrderByDescending(g => g.Sum(r => r.Value)).ThenBy(g => g.Key).Take(take).Select(g => new IdCount(g.Key, g.Count())),
                    await asked.As<IdCount>().ToRecordsAsync(Ct).ToListAsync(Ct));

                // Those kept and half as many, those the lane judges at once, and a batch's.
                int held = degree * ((take * 3 / 2) + Math.Max(8_192, 6 * take) + BatchRows);
                Assert.True(
                    degree == 1 && take > KeyTop.MostClosedAlone ? query.PeakGroups == groups : query.PeakGroups <= held,
                    $"{query.PeakGroups} groups of {groups} held for the first {take} on {degree} lanes");
            }
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task ABudgetTooShortForEveryGroupHoldsTheBest(int degree)
    {
        (Row[] rows, string path) = await WriteAsync();
        try
        {
            IdCount[] expected = [.. rows.GroupBy(r => r.Id).OrderByDescending(g => g.Sum(r => r.Value)).ThenBy(g => g.Key).Take(10).Select(g => new IdCount(g.Key, g.Count()))];
            int answered = 0;
            foreach (int kilobytes in new[] { 512, 1_024, 2_048, 4_096, 8_192, 16_384 })
            {
                QueryMemoryBudget budget = new QueryMemoryBudget(kilobytes << 10);
                await using VortexSession session = VortexSession.Create(options =>
                {
                    options.MaxDegreeOfParallelism = degree;
                    options.MemoryBudget = budget;
                });

                await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);

                // Judging takes memory too, which a budget may not have: the answer or a refusal, never another answer.
                bool every = await AnswersAsync(file, KeyTop.MostClosed + 1, expected);
                bool best = await AnswersAsync(file, 10, expected);
                Assert.Equal(0, budget.ReservedBytes);
                Assert.True(best || !every, $"every group in {kilobytes} KB, and not the first ten");
                answered += best && !every ? 1 : 0;
            }

            Assert.True(answered > 0, "no budget held the first ten that was too short for every group");
        }
        finally
        {
            System.IO.File.Delete(path);
        }

        static async Task<bool> AnswersAsync(VortexFile file, int take, IdCount[] expected)
        {
            try
            {
                List<IdCount> first = await Scan(file).GroupBy(r => r.Id).OrderByDescending(g => g.Sum(r => r.Value)).Take(take).Select(g => (g.Key, g.Count()))
                    .As<IdCount>().ToRecordsAsync(Ct).ToListAsync(Ct);
                Assert.Equal(expected, first.Take(expected.Length));
                return true;
            }
            catch (VortexMemoryException)
            {
                return false;
            }
        }
    }

    [Fact]
    public async Task AnyOtherQuestionHoldsEveryGroup()
    {
        (_, string path) = await WriteAsync();
        try
        {
            await using VortexFile file = await VortexSession.Default.OpenAsync(path, cancellationToken: Ct);
            GroupedScan<Row, Sym<long>> grouped = Scan(file).GroupBy(r => r.Id);
            Assert.NotNull(Closed(grouped.OrderBy(g => g.Count()).Take(KeyTop.MostClosed).Select(g => g.Key).Query));

            // Past the most a top keeps, no window, a filter between the order and the window.
            Assert.Null(Closed(grouped.OrderBy(g => g.Count()).Take(KeyTop.MostClosed + 1).Select(g => g.Key).Query));
            Assert.Null(Closed(grouped.OrderBy(g => g.Count()).Select(g => g.Key).Query));
            Assert.Null(Closed(grouped.OrderBy(g => g.Count()).Where(g => g.Count() > 1).Take(10).Select(g => g.Key).Query));
            Assert.Null(Closed(grouped.Where(g => g.Count() > 1).Take(10).Select(g => g.Key).Query));

            // A key in no order, two keys.
            Assert.Null(Closed(Scan(file).GroupBy(r => r.Value).OrderBy(g => g.Count()).Take(10).Select(g => g.Key).Query));
            Assert.Null(Closed(Scan(file).GroupBy(r => (r.Id, r.Maybe)).OrderBy(g => g.Count()).Take(10).Select(g => g.Key.Id).Query));

            // An aggregate of the caller's own, whose answer its code gives once a group.
            Assert.Null(Closed(grouped.OrderBy(g => g.Count()).Take(10).Select(g => g.Aggregate<double, PlainSum, SumCount>(r => r.At)).Query));

            // An order on a chosen row's column, which the rows tell once the pass is over.
            Assert.Null(Closed(grouped.OrderBy(g => g.First().Name).Take(10).Select(g => g.Key).Query));
        }
        finally
        {
            System.IO.File.Delete(path);
        }

        static KeyTop? Closed(object query) => KeyTop.ClosedOf((AggregationQuery)query, ((AggregationQuery)query).Host.Source);
    }

    /// <summary>In batches of a few thousand rows, so that a lane judges its groups many times.</summary>
    private static Scan<Row> Scan(VortexFile file) => file.Scan<Row>().With(new ScanOptions { BatchRows = BatchRows });

    /// <summary>
    /// Rows in the order of every key: groups of one to four rows, and now and then one of up to twelve thousand, longer
    /// than a batch and than a lane's range; two thousand names, and a price a third of the rows have. The greatest values
    /// lie on both sides of where the chunks and the batches end, in groups cut there. The first fifteen thousand rows have
    /// no second key, and a weight that makes them the heaviest group, whose last rows, which a range shares with the first
    /// values, weigh the least.
    /// </summary>
    private static async Task<(Row[] Rows, string Path)> WriteAsync()
    {
        string directory = Path.Combine(AppContext.BaseDirectory, "closed-top");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, $"rows-{Environment.ProcessId}-{Guid.NewGuid():N}.vortex");
        Random random = new Random(23);
        List<Row> rows = [];
        for (int group = 0; rows.Count < 200_000; group++)
        {
            int length = group % 9_973 == 5_000 ? random.Next(4_000, 12_000) : random.Next(1, 5);
            for (int i = 0; i < length; i++)
            {
                int row = rows.Count;
                long value = length > 4 ? (row % 3) - 1 : row % 2_048 is 0 or 2_047 ? 2_000 : random.Next(-1_000, 1_000);
                int weight = row < 13_000 ? 10 : row < 15_000 ? -5 : -1;
                rows.Add(new Row(1_000 + (group * 7L), row < 15_000 ? null : group, $"c{group:D7}-of-the-rows", group / 4.0, $"n{random.Next(2_000):D4}", value, random.Next(3) == 0 ? random.Next(10_000) : null, weight));
            }
        }

        // In chunks of two thousand rows, so that several lanes take ranges of them in turn.
        Row[] written = [.. rows];
        await using (VortexFileWriter writer = VortexSession.Default.CreateWriter<Row>(path, new VortexWriteOptions { BlockRows = 1_024, ChunkTargetBytes = 16 << 10 }))
        {
            for (int first = 0; first < written.Length; first += 2_048)
            {
                await writer.WriteAsync<Row>(written.AsSpan(first, Math.Min(2_048, written.Length - first)), Ct);
            }

            await writer.CompleteAsync(Ct);
        }

        return (written, path);
    }

    [VortexRecord]
    public partial record struct Row(long Id, int? Maybe, string Code, double At, string Name, long Value, double? Price, int Weight);

    [VortexRecord]
    public partial record struct Group(long Key, long Count, long Sum, string First);

    [VortexRecord]
    public partial record struct IdCount(long Key, long Count);

    [VortexRecord]
    public partial record struct MaybeCount(int? Key, long Count);

    [VortexRecord]
    public partial record struct CodeCount(string Key, long Count);

    [VortexRecord]
    public partial record struct AtCount(double Key, long Count);
}
