using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Aggregating;
using Xunit;

namespace Vorticity.Tests.Aggregation;

/// <summary>The lanes of a group by of integers that fill their span, folding into one table a run of values together (<see cref="RunTables"/>).</summary>
public sealed partial class RunTablesTests
{
    private const int Rows = 1_200_000;
    private const int Span = 900_000;

    private static readonly Lazy<Task<(string Path, Row[] Rows)>> s_file = new Lazy<Task<(string, Row[])>>(WriteAsync);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The runs cover the span whatever its length, and are few.</summary>
    [Theory]
    [InlineData(1UL, 16, 2)]
    [InlineData(65_536UL, 16, 2)]
    [InlineData(65_537UL, 16, 3)]
    [InlineData(8_388_608UL, 16, 129)]
    [InlineData(8_388_609UL, 17, 66)]
    [InlineData(2_000_000_000UL, 24, 121)]
    public void ASpanIsCutInAFewRunsOfItsValues(ulong span, int shift, int count)
    {
        ValueRuns runs = RunTables.Of(-5, span);

        Assert.Equal((shift, count), (runs.Shift, runs.Count));
        Assert.Equal(count - 2, runs.RunOf(span - 1));
        Assert.Equal(count - 1, runs.RunOf(span));
    }

    /// <summary>States that lie apart, a sketch a group, are cut finer: a lane waits for a run less often.</summary>
    [Theory]
    [InlineData(5_000UL, 6, 80)]
    [InlineData(100_000UL, 10, 99)]
    public void ASpanOfHeavyStatesIsCutFiner(ulong span, int shift, int count)
    {
        ValueRuns runs = RunTables.Of(3, span, areHeavy: true);

        Assert.Equal((shift, count), (runs.Shift, runs.Count));
    }

    /// <summary>A sketch a group, which every lane met: the lanes fold them together, and each is the one a lane alone makes.</summary>
    [Theory]
    [InlineData(1L << 30)]
    [InlineData(8L << 20)]
    public async Task SketchesFoldedTogetherAreThoseOfOneLane(long budget)
    {
        (string path, _) = await s_file.Value;
        (Dictionary<int, Sketched> alone, _) = await SketchedAsync(1, 1L << 30);
        (Dictionary<int, Sketched> together, bool isTogether) = await SketchedAsync(8, budget);

        Assert.Equal(alone.Count, together.Count);
        foreach ((int key, Sketched expected) in alone)
        {
            Assert.Equal(expected, together[key]);
        }

        if (budget == 1L << 30)
        {
            Assert.SkipUnless(isTogether, "Too few lanes ran at once for them to fold together.");
        }

        async Task<(Dictionary<int, Sketched> Rows, bool IsTogether)> SketchedAsync(int degree, long bytes)
        {
            await using VortexSession session = VortexSession.Create(options =>
            {
                options.MaxDegreeOfParallelism = degree;
                options.MemoryBudget = Budgets.Of(bytes);
            });
            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            var sketches = file.Scan<Row>().GroupBy(r => r.Few)
                .Select(g => (g.Key, g.Quantile(r => r.Price, 0.95), g.ApproximateCountDistinct(r => r.Value), g.Count()));
            Dictionary<int, Sketched> rows = [];
            await foreach (Sketched row in sketches.As<Sketched>().ToRecordsAsync(Ct))
            {
                rows.Add(row.Key, row);
            }

            return (rows, ((AggregationQuery)sketches.Query).Plan.LastRun!.IsTogether);
        }
    }

    /// <summary>
    /// Every group is exact, a null's too, alone and four questions at once, with room for all and under a budget that sends the
    /// tables to disk; the file mapped, or read by copy, as a 32-bit process reads it, whose chunks take the budget's room.
    /// </summary>
    [Theory]
    [InlineData(1L << 30, 1, true)]
    [InlineData(24L << 20, 1, true)]
    [InlineData(8L << 20, 4, true)]
    [InlineData(8L << 20, 4, false)]
    [InlineData(4L << 20, 4, false)]
    public async Task LanesThatFoldTogetherGiveEveryGroupOnce(long budget, int together, bool maps)
    {
        (string path, Row[] rows) = await s_file.Value;
        Dictionary<int, (long Count, long Sum, double Least, double Mean)> expected = rows.Where(r => r.Key is not null).GroupBy(r => r.Key!.Value)
            .ToDictionary(g => g.Key, g => ((long)g.Count(), g.Sum(r => (long)r.Value), g.Min(r => r.Price), g.Average(r => r.Price)));
        (long Count, long Sum) nulls = (rows.LongCount(r => r.Key is null), rows.Where(r => r.Key is null).Sum(r => (long)r.Value));
        QueryMemoryBudget memory = Budgets.Of(budget);
        await using VortexSession session = VortexSession.Create(options =>
        {
            options.MaxDegreeOfParallelism = 8;
            options.MemoryBudget = memory;
            options.MapFiles = maps;
        });
        await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
        bool[] used = await Task.WhenAll(Enumerable.Range(0, together).Select(_ => Task.Run(AskAsync, Ct)));

        Assert.InRange(memory.PeakBytes, 1, memory.CeilingBytes);
        if (together == 1 && budget == 1L << 30)
        {
            // A lane alone, on a machine busy elsewhere, folds into its own table.
            Assert.SkipUnless(used[0], "Too few lanes ran at once for them to fold together.");
        }

        async Task<bool> AskAsync()
        {
            var totals = file.Scan<Row>().GroupBy(r => r.Key)
                .Select(g => (g.Key, g.Count(), g.Sum(r => r.Value), g.Min(r => r.Price), g.Average(r => r.Price)));
            HashSet<int> met = [];
            bool isNullMet = false;
            await foreach (Total total in totals.As<Total>().ToRecordsAsync(Ct))
            {
                if (total.Key is not int key)
                {
                    Assert.False(isNullMet);
                    isNullMet = true;
                    Assert.Equal(nulls, (total.Count, total.Sum));
                    continue;
                }

                Assert.True(met.Add(key));
                (long count, long sum, double least, double mean) = expected[key];
                Assert.Equal((count, sum, least), (total.Count, total.Sum, total.Least));
                Assert.Equal(mean, total.Mean!.Value, 9);
            }

            Assert.Equal(expected.Count, met.Count);
            Assert.True(isNullMet);
            return ((AggregationQuery)totals.Query).Plan.LastRun!.IsTogether;
        }
    }

    /// <summary>Lanes that take their batches a part at a time, for want of room, as they begin to fold together: no row is left out.</summary>
    [Fact]
    public async Task LanesShortOfRoomFoldEveryRowTogether()
    {
        (string path, Row[] rows) = await s_file.Value;
        await using VortexSession session = VortexSession.Create(options => options.MaxDegreeOfParallelism = 8);
        await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
        var totals = file.Scan<Row>().GroupBy(r => r.Key).Select(g => (g.Key, g.Count(), g.Sum(r => r.Value), g.Min(r => r.Price), g.Average(r => r.Price)));
        ((AggregationQuery)totals.Query).Plan.Watch = static lanes => Array.ForEach(lanes, static lane => lane.TakeAtOnce(1));
        long count = 0;
        long sum = 0;
        await foreach (Total total in totals.As<Total>().ToRecordsAsync(Ct))
        {
            count += total.Count;
            sum += total.Sum;
        }

        Assert.Equal((Rows, rows.Sum(r => (long)r.Value)), (count, sum));
        Assert.SkipUnless(((AggregationQuery)totals.Query).Plan.LastRun!.IsTogether, "Too few lanes ran at once for them to fold together.");
    }

    private static async Task<(string Path, Row[] Rows)> WriteAsync()
    {
        string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"vorticity-runs-{Guid.NewGuid():N}.vortex");
        AppDomain.CurrentDomain.ProcessExit += (_, _) => System.IO.File.Delete(path);
        Random random = new Random(41);
        Row[] rows = new Row[Rows];
        for (int i = 0; i < rows.Length; i++)
        {
            rows[i] = new Row(i % 1_000 == 7 ? null : 1_000_000 + random.Next(Span), i % 97, random.Next(10_000) / 8.0, random.Next(5_000));
        }

        await using VortexFileWriter writer = VortexSession.Default.CreateWriter<Row>(path);
        await writer.WriteAsync<Row>(rows, CancellationToken.None);
        await writer.CompleteAsync(CancellationToken.None);
        return (path, rows);
    }

    [VortexRecord]
    public partial record struct Row(int? Key, int Value, double Price, int Few);

    [VortexRecord]
    public partial record struct Sketched(int Key, double? High, long Values, long Count);

    [VortexRecord]
    public partial record struct Total(int? Key, long Count, long Sum, double Least, double? Mean);
}
