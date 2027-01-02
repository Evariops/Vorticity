// A group by whose key says which partition a row is in: a partition's groups have no row in another, so each is folded by one lane
// into one table, and merged with none. The answers are LINQ's, whatever the lanes, the memory, and the objects a partition has.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Aggregating;
using Vorticity.Dataset;
using Xunit;

namespace Vorticity.Tests.Dataset;

public sealed partial class PartitionedGroupsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(1, 1L << 30, 12)]
    [InlineData(4, 1L << 30, 12)]
    [InlineData(4, 1L << 30, 60)]
    [InlineData(4, 4L << 20, 12)]
    [InlineData(4, 1L << 30, 3)]
    public async Task EachPartitionIsFoldedByOneLane(int degree, long bytes, int days)
    {
        Random random = new Random(21);
        QueryMemoryBudget budget = Budgets.Of(bytes);
        await using MemoryObjectStore store = new MemoryObjectStore();
        await using VortexSession session = VortexSession.Create(options =>
        {
            options.MaxDegreeOfParallelism = degree;
            options.MemoryBudget = budget;
        });
        await using VortexDataset dataset = await VortexDataset.CreateAsync(store, Hit.Schema, new DatasetOptions
        {
            Session = session,
            Layout = new DatasetLayout { Partition = LayoutValue.Column(nameof(Hit.At)).Truncate(CalendarUnit.Day), SortKey = [LayoutValue.Column(nameof(Hit.At))] },
        }, Ct);
        List<Hit> all = [];
        for (int append = 0; append < 2; append++)
        {
            for (int day = 0; day < days; day++)
            {
                Hit[] hits = new Hit[120_000 / days];
                for (int i = 0; i < hits.Length; i++)
                {
                    hits[i] = new Hit(DateTime.UnixEpoch.AddDays(day).AddSeconds(random.Next(86_400)), $"/{random.Next(9_000):x}", random.Next(1_000));
                }

                all.AddRange(hits);
                await using ObjectDraft draft = dataset.StartObject();
                await draft.Writer.WriteAsync<Hit>(hits, Ct);
                await dataset.AppendAsync(draft, Ct);
            }
        }

        var perDay = dataset.Scan<Hit>().GroupBy(h => (Day: h.At.Truncate(CalendarUnit.Day), h.Url)).Select(g => (g.Key.Day, g.Key.Url, g.Count(), g.Sum(h => h.Bytes), g.CountDistinct(h => h.Bytes)));
        List<PerDay> read = await perDay.As<PerDay>().ToRecordsAsync(Ct).ToListAsync(Ct);
        Assert.Equal(
            all.GroupBy(static h => (h.At.Date, h.Url)).Select(static g => new PerDay(g.Key.Date, g.Key.Url, g.Count(), g.Sum(static h => h.Bytes), g.Select(static h => h.Bytes).Distinct().Count())).OrderBy(static p => p.Day).ThenBy(static p => p.Url, StringComparer.Ordinal),
            read.OrderBy(static p => p.Day).ThenBy(static p => p.Url, StringComparer.Ordinal));

        // Twelve days even four lanes' work; three do not, whose rows the lanes share.
        Assert.Equal(degree > 1 && days > 3, ((AggregationQuery)perDay.Query).Plan.LastRun!.IsTogether);

        // By the instant itself, which says the day too; and by a column that says nothing of it.
        Assert.Equal(
            all.Where(static h => h.Bytes < 500).GroupBy(static h => h.At).Select(static g => new PerInstant(g.Key, g.Count())).OrderByDescending(static p => p.Count).ThenBy(static p => p.At).Take(50),
            await dataset.Scan<Hit>().Where(h => h.Bytes < 500).GroupBy(h => h.At).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).Take(50).Select(g => (g.Key, g.Count())).As<PerInstant>().ToRecordsAsync(Ct).ToListAsync(Ct));
        var perUrl = dataset.Scan<Hit>().GroupBy(h => h.Url).Select(g => (g.Key, g.Count()));
        Assert.Equal(all.GroupBy(static h => h.Url).Count(), (await perUrl.As<PerUrl>().ToRecordsAsync(Ct).ToListAsync(Ct)).Count);
        Assert.InRange(budget.PeakBytes, 1, budget.CeilingBytes);
    }

    [VortexRecord]
    public partial record struct Hit(DateTime At, string Url, int Bytes);

    [VortexRecord]
    public partial record struct PerDay(DateTime Day, string Url, long Count, long Bytes, long Values);

    [VortexRecord]
    public partial record struct PerInstant(DateTime At, long Count);

    [VortexRecord]
    public partial record struct PerUrl(string Url, long Count);
}
