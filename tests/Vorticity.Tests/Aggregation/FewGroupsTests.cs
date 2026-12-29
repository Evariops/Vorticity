// A question of a few groups that its budget holds many times over answers from memory, whatever the rows it reads: a batch is
// folded in parts whose rows, were each a new group, find the room, never refused for the groups it does not have.
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Aggregating;
using Xunit;

namespace Vorticity.Tests.Aggregation;

public sealed partial class FewGroupsTests(FewGroupsTests.Rows rows) : IClassFixture<FewGroupsTests.Rows>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly Dictionary<string, Func<VortexFile, Task<(long, AggregationRun)>>> s_questions = new Dictionary<string, Func<VortexFile, Task<(long, AggregationRun)>>>
    {
        ["numbers"] = file => AskAsync<Totals>(file.Scan<Row>().GroupBy(r => r.Host).Select(g => (g.Key, g.Count(), g.Sum(r => r.A), g.Min(r => r.B), g.Max(r => r.B), g.Average(r => r.A), g.Variance(r => r.B)))),
        ["texts"] = file => AskAsync<NamedTotals>(file.Scan<Row>().GroupBy(r => r.Name).Select(g => (g.Key, g.Count(), g.Sum(r => r.A), g.Min(r => r.B), g.Max(r => r.B), g.Average(r => r.A), g.Variance(r => r.B)))),
        ["both"] = file => AskAsync<Totals>(file.Scan<Row>().GroupBy(r => (r.Host, r.Name)).Select(g => (g.Key.Host, g.Count(), g.Sum(r => r.A), g.Min(r => r.B), g.Max(r => r.B), g.Average(r => r.A), g.Variance(r => r.B)))),
        ["quantiles"] = file => AskAsync<Quantiles>(file.Scan<Row>().GroupBy(r => r.Name).Select(g => (g.Key, g.Quantile(r => r.A, 0.5), g.Quantile(r => r.B, 0.9)))),
        ["approximate"] = file => AskAsync<Counts>(file.Scan<Row>().GroupBy(r => r.Name).Select(g => (g.Key, g.ApproximateCountDistinct(r => r.A), g.ApproximateCountDistinct(r => r.B)))),
        ["distinct"] = file => AskAsync<Counts>(file.Scan<Row>().GroupBy(r => r.Name).Select(g => (g.Key, g.CountDistinct(r => r.C), g.Sum(r => r.A)))),
    };

    /// <summary>
    /// A hundred groups that weigh tens of kilobytes, under budgets of half a megabyte and more: none goes to the scratch.
    /// Asked for the room of a batch of new groups, they were written there at each of 977 batches.
    /// </summary>
    [Theory]
    [InlineData("numbers", 1)]
    [InlineData("numbers", 4)]
    [InlineData("texts", 1)]
    [InlineData("texts", 4)]
    [InlineData("both", 1)]
    [InlineData("both", 4)]
    [InlineData("distinct", 1)]
    [InlineData("distinct", 4)]
    public async Task GroupsTheBudgetHoldsStayInMemory(string question, int degree)
    {
        foreach (int kibibytes in (int[])[512, 1024, 4096])
        {
            Assert.Equal(0, await WrittenAsync(question, degree, kibibytes));
        }
    }

    /// <summary>
    /// Sketches that together weigh several times the budget go to the scratch a budget at a time, not at each batch: what was
    /// reserved for those written is given back for the next.
    /// </summary>
    [Theory]
    [InlineData("quantiles", 1)]
    [InlineData("quantiles", 4)]
    [InlineData("approximate", 1)]
    [InlineData("approximate", 4)]
    public async Task SketchesPastTheBudgetGoToTheScratchABudgetAtATime(string question, int degree)
    {
        foreach (int kibibytes in (int[])[512, 1024, 4096])
        {
            Assert.InRange(await WrittenAsync(question, degree, kibibytes), 0, 400);
        }
    }

    /// <summary>The runs and the parts of the core the question wrote to the scratch, its groups all told.</summary>
    private async Task<long> WrittenAsync(string question, int degree, int kibibytes)
    {
        await using VortexSession session = VortexSession.Create(options =>
        {
            options.MaxDegreeOfParallelism = degree;
            options.MemoryBudget = new QueryMemoryBudget((long)kibibytes << 10);
        });
        await using VortexFile file = await session.OpenAsync(rows.Path, cancellationToken: Ct);
        (long groups, AggregationRun run) = await s_questions[question](file);
        Assert.Equal(100, groups);
        return run.SpilledRuns + (run.Core?.SpilledParts ?? 0);
    }

    private static async Task<(long Groups, AggregationRun Run)> AskAsync<T>(Vorticity.Aggregation asked)
        where T : IVortexRecord<T>
    {
        long groups = 0;
        await foreach (T row in asked.As<T>().ToRecordsAsync(Ct))
        {
            groups++;
        }

        return (groups, asked.Plan.LastRun!);
    }

    public sealed class Rows : IAsyncLifetime
    {
        private readonly string _directory = TestScratch.Create("vorticity-few-groups-");

        internal string Path => System.IO.Path.Combine(_directory, "rows.vortex");

        public async ValueTask InitializeAsync()
        {
            const int Count = 1_000_000;
            Random random = new Random(11);
            await using VortexFileWriter writer = VortexSession.Default.CreateWriter<Row>(Path);
            Row[] rows = new Row[100_000];
            for (int at = 0; at < Count; at += rows.Length)
            {
                for (int i = 0; i < rows.Length; i++)
                {
                    int host = random.Next(100);
                    rows[i] = new Row(host * 1_000_003L, $"host-{host:D3}.example", random.NextInt64(1L << 30), random.Next(1_000_000), random.Next(50));
                }

                await writer.WriteAsync<Row>(rows, Ct);
            }

            await writer.CompleteAsync(Ct);
        }

        public ValueTask DisposeAsync()
        {
            Refusals.DeleteDirectory(_directory);
            return ValueTask.CompletedTask;
        }
    }

    [VortexRecord]
    public partial record struct Row(long Host, string Name, long A, int B, int C);

    [VortexRecord]
    public partial record struct Totals(long Host, long Count, long Sum, int? Least, int? Most, double? Average, double? Variance);

    [VortexRecord]
    public partial record struct NamedTotals(string Name, long Count, long Sum, int? Least, int? Most, double? Average, double? Variance);

    [VortexRecord]
    public partial record struct Quantiles(string Name, double? Middle, double? High);

    [VortexRecord]
    public partial record struct Counts(string Name, long First, long Second);
}
