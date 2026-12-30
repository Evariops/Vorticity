// The jobs' budget a session gives its background work (VortexSessionOptions.JobMemoryBudget): an append holds its rows
// within it, and writes its largest partition sooner when the budget refuses them, reading back the rows it was given; a
// consolidation of variants counts its paths and writes its ranges on as many lanes as the budget holds, one at least.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Dataset;
using Vorticity.Types.Variants;
using Xunit;

namespace Vorticity.Tests.Dataset;

public sealed partial class DatasetJobBudgetTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// Six days of rows appended in ten writes, partitioned by day: under a budget that holds them, an object a day once the
    /// append ends; under a budget that holds none, every day written at each write, more objects, the same rows.
    /// </summary>
    [Fact]
    public async Task AnAppendTheJobsBudgetRefusesWritesItsPartsSoonerAndHoldsTheSameRows()
    {
        (long roomy, List<Row> wide) = await AppendAsync(jobs: null);
        QueryMemoryBudget nothing = Budgets.Of(4L << 20);
        using IDisposable others = Budgets.Press(nothing, 4L << 20);
        (long tight, List<Row> narrow) = await AppendAsync(jobs: nothing);
        Assert.Equal(6, roomy);
        Assert.True(tight > roomy, $"{tight} objects under a budget others hold whole, {roomy} under the process's jobs' share");
        Assert.Equal(wide.OrderBy(static row => row.Sequence), narrow.OrderBy(static row => row.Sequence));
    }

    /// <summary>
    /// An append of 34 MiB of rows, six days of them sorted by service, under 8 MiB: it holds no more than its budget and a
    /// block's encoding, writes days before it ends, and reads back every row. With the budget held whole by another, it
    /// goes on by a call's rows and a day's.
    /// </summary>
    [Theory]
    [InlineData(1, false)]
    [InlineData(4, false)]
    [InlineData(1, true)]
    [InlineData(4, true)]
    public async Task AnAppendHoldsNoMoreThanItsBudget(int degree, bool held)
    {
        const int Rows = 600_000;
        const int CallRows = 10_000;
        QueryMemoryBudget jobs = Budgets.Of(8L << 20);
        using IDisposable? others = held ? Budgets.Press(jobs, jobs.CeilingBytes) : null;
        await using MemoryObjectStore store = new MemoryObjectStore();
        await using VortexSession session = VortexSession.Create(options =>
        {
            options.JobMemoryBudget = jobs;
            options.MaxDegreeOfParallelism = degree;
        });
        await using VortexDataset dataset = await VortexDataset.CreateAsync(store, Row.Schema, new DatasetOptions
        {
            Session = session,
            Layout = new DatasetLayout { Partition = LayoutValue.Column(nameof(Row.Day)), SortKey = [LayoutValue.Column(nameof(Row.Service))] },
        }, Ct);
        await using (ObjectDraft draft = dataset.StartObject())
        {
            Row[] rows = new Row[CallRows];
            for (int from = 0; from < Rows; from += CallRows)
            {
                for (int i = 0; i < CallRows; i++)
                {
                    long sequence = from + i;
                    ulong mixed = (ulong)sequence * 0x9E3779B97F4A7C15;
                    rows[i] = new Row((int)(mixed >> 32) % 6, $"service {mixed >> 52:x}", sequence, mixed / 1e6);
                }

                await draft.Writer.WriteAsync<Row>(rows, Ct);
            }

            await dataset.AppendAsync(draft, Ct);
        }

        long past = jobs.PeakBytes - jobs.CeilingBytes;
        Assert.Equal(held ? jobs.CeilingBytes : 0, jobs.ReservedBytes);
        Assert.True(await dataset.ScanBuilder().ObjectsAsync(Ct).CountAsync(Ct) > 6);
        Assert.Equal((Rows, Rows * (Rows - 1L) / 2), (await dataset.Scan<Row>().CountAsync(Ct), await dataset.Scan<Row>().SumAsync(r => r.Sequence, Ct)));
        long most = held ? 6L << 20 : 0;
        Assert.True(past <= most, $"{past >> 10} KiB held past a budget of {jobs.CeilingBytes >> 10}{(held ? ", held whole by another" : "")}, under {most >> 10}");
    }

    /// <summary>
    /// Two days of documents consolidated on four lanes, under the process's jobs' share and under a budget of 24 MiB, which
    /// holds a lane but not four: the census of their paths and the ranges on fewer lanes, every row the same. Under a budget
    /// that holds nothing, no job is small enough: each goes past it in its turn.
    /// </summary>
    [Fact]
    public async Task AConsolidationOfVariantsTheJobsBudgetRefusesCountsAndWritesOnOneLaneAndHoldsTheSameRows()
    {
        List<Doc> wide = await ConsolidateAsync(jobs: null);
        List<Doc> narrow = await ConsolidateAsync(jobs: Budgets.Of(24L << 20));
        QueryMemoryBudget nothing = Budgets.Of(4L << 20);
        using IDisposable others = Budgets.Press(nothing, 4L << 20);
        List<Doc> past = await ConsolidateAsync(nothing);
        Assert.Equal(4L << 20, nothing.ReservedBytes);
        Assert.Equal(wide.Count, narrow.Count);
        Assert.Equal(wide.Count, past.Count);
        for (int i = 0; i < wide.Count; i++)
        {
            Assert.Equal((wide[i].Sequence, wide[i].Sequence), (narrow[i].Sequence, past[i].Sequence));
            Assert.True(wide[i].Attributes.Equals(narrow[i].Attributes), $"row {wide[i].Sequence}: {wide[i].Attributes.ToJson()} against {narrow[i].Attributes.ToJson()}");
            Assert.True(wide[i].Attributes.Equals(past[i].Attributes), $"row {wide[i].Sequence}: {wide[i].Attributes.ToJson()} against {past[i].Attributes.ToJson()}");
        }
    }

    /// <summary>
    /// The jobs' budget held by other work, a job of another table, as a consolidation starts: the job waits for the memory
    /// rather than start and be refused a block, then runs once it is given back, with every input, narrowed by nothing.
    /// </summary>
    [Fact]
    public async Task AJobWaitsForTheMemoryAnotherHoldsThenRunsAtItsWidth()
    {
        QueryMemoryBudget jobs = Budgets.Of(256L << 20);
        Random random = new Random(17);
        await using MemoryObjectStore store = new MemoryObjectStore();
        await using VortexSession session = VortexSession.Create(options => options.JobMemoryBudget = jobs);
        await using VortexDataset dataset = await VortexDataset.CreateAsync(store, Doc.Schema, new DatasetOptions
        {
            Session = session,
            Layout = new DatasetLayout { Partition = LayoutValue.Column(nameof(Doc.Day)), SortKey = [LayoutValue.Column(nameof(Doc.Service))], CalmAfter = null },
        }, Ct);
        for (int a = 0; a < 4; a++)
        {
            Doc[] rows = [.. Enumerable.Range(a * 4_000, 4_000).Select(i => new Doc(0, $"svc-{random.Next(0, 60):D2}", i, Attributes(random)))];
            await using ObjectDraft draft = dataset.StartObject();
            await draft.Writer.WriteAsync<Doc>(rows, Ct);
            await dataset.AppendAsync(draft, Ct);
        }

        // Another work holds all but a mebibyte, which measures an input but holds no job.
        using TestMemory other = new TestMemory(jobs);
        Assert.True(other.Room.Owing.TryTake(jobs.CeilingBytes - (1L << 20)));
        Task<IReadOnlyList<CompactionResult>> consolidating = dataset.ConsolidateAsync(Ct).AsTask();
        await Task.Delay(500, Ct);
        Assert.False(consolidating.IsCompleted, "the job did not wait for the memory");
        other.Dispose();

        IReadOnlyList<CompactionResult> results = await consolidating.WaitAsync(TimeSpan.FromSeconds(60), Ct);
        Assert.Single(results);
        Assert.Equal(4, results[0].ObjectsIn);
        Assert.False(results[0].StoppedShort);
        Assert.Equal(16_000, await dataset.Scan<Doc>().ToRecordsAsync(Ct).CountAsync(Ct));
        Assert.Equal(0, jobs.ReservedBytes);
    }

    private static async Task<List<Doc>> ConsolidateAsync(QueryMemoryBudget? jobs)
    {
        Random random = new Random(13);
        await using MemoryObjectStore store = new MemoryObjectStore();
        await using VortexSession session = VortexSession.Create(options =>
        {
            options.MaxDegreeOfParallelism = 4;
            options.JobMemoryBudget = jobs;
        });
        await using VortexDataset dataset = await VortexDataset.CreateAsync(store, Doc.Schema, new DatasetOptions
        {
            Session = session,
            Layout = new DatasetLayout
            {
                Partition = LayoutValue.Column(nameof(Doc.Day)),
                SortKey = [LayoutValue.Column(nameof(Doc.Service))],
                ObjectBytes = 1 << 18,
                CalmAfter = null,
            },
        }, Ct);
        for (int a = 0; a < 6; a++)
        {
            Doc[] rows = [.. Enumerable.Range(a * 8_000, 8_000).Select(i => new Doc(random.Next(0, 2), $"svc-{random.Next(0, 60):D2}", i, Attributes(random)))];
            await using ObjectDraft draft = dataset.StartObject();
            await draft.Writer.WriteAsync<Doc>(rows, Ct);
            await dataset.AppendAsync(draft, Ct);
        }

        Assert.NotEmpty(await dataset.ConsolidateAsync(Ct));
        return [.. (await dataset.Scan<Doc>().ToRecordsAsync(Ct).ToListAsync(Ct)).OrderBy(static row => row.Sequence)];
    }

    /// <summary>Attributes of a service's records: a route, a status, a duration, a user, and now and then a key of its own.</summary>
    private static Variant Attributes(Random random)
    {
        List<(string, Variant)> fields =
        [
            ("route", Variant.From($"/api/r{random.Next(20)}")),
            ("status", Variant.From(200 + (random.Next(4) * 100))),
            ("duration", Variant.From(random.NextDouble() * 100)),
            ("user", Variant.From($"user-{random.Next(500)}")),
        ];
        if (random.Next(5) == 0)
        {
            fields.Add(($"k{random.Next(40)}", Variant.From(random.Next(1_000))));
        }

        return Variant.Object([.. fields]);
    }

    private static async Task<(long Objects, List<Row> Rows)> AppendAsync(QueryMemoryBudget? jobs)
    {
        Random random = new Random(5);
        await using MemoryObjectStore store = new MemoryObjectStore();
        await using VortexSession session = VortexSession.Create(options => options.JobMemoryBudget = jobs);
        await using VortexDataset dataset = await VortexDataset.CreateAsync(store, Row.Schema, new DatasetOptions
        {
            Session = session,
            Layout = new DatasetLayout { Partition = LayoutValue.Column(nameof(Row.Day)), SortKey = [LayoutValue.Column(nameof(Row.Service))] },
        }, Ct);
        await using (ObjectDraft draft = dataset.StartObject())
        {
            for (int write = 0; write < 10; write++)
            {
                Row[] rows = [.. Enumerable.Range(write * 6_000, 6_000).Select(i => new Row(random.Next(0, 6), $"svc-{random.Next(0, 40):D2}", i, random.NextDouble()))];
                await draft.Writer.WriteAsync<Row>(rows, Ct);
            }

            await dataset.AppendAsync(draft, Ct);
        }

        long objects = await dataset.ScanBuilder().ObjectsAsync(Ct).CountAsync(Ct);
        return (objects, await dataset.Scan<Row>().ToRecordsAsync(Ct).ToListAsync(Ct));
    }

    [VortexRecord]
    public partial record struct Row(int Day, string Service, long Sequence, double Value);

    [VortexRecord]
    public partial record struct Doc(int Day, string Service, long Sequence, Variant Attributes);
}
