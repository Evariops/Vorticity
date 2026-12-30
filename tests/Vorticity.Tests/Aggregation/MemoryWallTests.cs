// A budget is a wall: what a question holds stays under it whatever the rows it reads and the groups it makes, and the rest
// goes to the scratch. The same question over ten times the rows, under the same budget, holds as much at its peak.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Aggregating;
using Vorticity.Execution;
using Xunit;

namespace Vorticity.Tests.Aggregation;

public sealed partial class MemoryWallTests(MemoryWallTests.Files files) : IClassFixture<MemoryWallTests.Files>
{
    private const int Few = 100_000;
    private const int Many = 10 * Few;
    internal const long Budget = 4L << 20;

    // What goes on without asking: the pages the scratch is read and written by, and on each lane a page of values for a batch
    // begun. A budget keeps as much aside of its ceiling, a quarter of it at most: past a smaller one, or one held whole.
    internal static long Floor(int lanes) => (512L << 10) + (lanes * (128L << 10));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    internal static readonly Dictionary<string, Func<VortexFile, Task<long>>> s_questions = new Dictionary<string, Func<VortexFile, Task<long>>>
    {
        ["numbers"] = file => SumAsync(
            file.Scan<Row>().GroupBy(r => r.Number).Select(g => (g.Key, g.Count(), g.Sum(r => r.Bytes))).As<ByNumber>().ToRecordsAsync(Ct),
            static t => HashCode.Combine(t.Number, t.Count, t.Bytes)),
        ["texts"] = file => SumAsync(
            file.Scan<Row>().GroupBy(r => r.Text).Select(g => (g.Key, g.Count())).As<ByText>().ToRecordsAsync(Ct),
            static t => (t.Text.Length * 31L) + (t.Text[^1] * t.Count)),
        ["composite"] = file => SumAsync(
            file.Scan<Row>().GroupBy(r => (r.Few, r.Text)).Select(g => (g.Key.Few, g.Key.Text, g.Count())).As<ByBoth>().ToRecordsAsync(Ct),
            static t => HashCode.Combine(t.Few, t.Text.Length, t.Text[^1], t.Count)),
        ["greatest texts"] = file => SumAsync(
            file.Scan<Row>().GroupBy(r => r.Number).Select(g => (g.Key, g.Max(r => r.Text))).As<Greatest>().ToRecordsAsync(Ct),
            static t => HashCode.Combine(t.Number, t.Text.Length, t.Text[^1])),
        ["first rows"] = file => SumAsync(
            file.Scan<Row>().GroupBy(r => r.Number).Select(g => (g.Key, g.First().Text)).As<Greatest>().ToRecordsAsync(Ct),
            static t => HashCode.Combine(t.Number, t.Text.Length, t.Text[^1])),
        ["first keys"] = file => InOrderAsync(
            file.Scan<Row>().GroupBy(r => r.Number).OrderBy(g => g.Key).Take(50_000).Select(g => (g.Key, g.Count(), g.Sum(r => r.Bytes))).As<ByNumber>().ToRecordsAsync(Ct),
            static t => HashCode.Combine(t.Number, t.Count, t.Bytes)),
        ["ordered twice"] = file => InOrderAsync(
            file.Scan<Row>().GroupBy(r => r.Number).OrderByDescending(g => g.Sum(r => r.Bytes)).Take(60_000).OrderBy(g => g.Key).Select(g => (g.Key, g.Count(), g.Sum(r => r.Bytes))).As<ByNumber>().ToRecordsAsync(Ct),
            static t => HashCode.Combine(t.Number, t.Count, t.Bytes)),
        ["filtered once taken"] = file => InOrderAsync(
            file.Scan<Row>().GroupBy(r => r.Text).OrderBy(g => g.Key).Skip(500).Take(60_000).Where(g => g.Sum(r => r.Bytes) > 50_000).Skip(10).Select(g => (g.Key, g.Count())).As<ByText>().ToRecordsAsync(Ct),
            static t => HashCode.Combine(t.Text.Length, t.Text[^1], t.Count)),
        ["passed over"] = file => InOrderAsync(
            file.Scan<Row>().GroupBy(r => r.Number).Skip(1_000).Select(g => (g.Key, g.Count(), g.Sum(r => r.Bytes))).As<ByNumber>().ToRecordsAsync(Ct),
            static t => 1),
        ["passed over then filtered"] = file => InOrderAsync(
            file.Scan<Row>().GroupBy(r => r.Number).Skip(1_000).Where(g => g.Count() > 0).Skip(1_000).Select(g => (g.Key, g.Count(), g.Sum(r => r.Bytes))).As<ByNumber>().ToRecordsAsync(Ct),
            static t => 1),
        ["distinct count"] = async file => await file.Scan<Row>().CountDistinctAsync(r => r.Number, Ct),
        ["distinct texts"] = async file => await file.Scan<Row>().CountDistinctAsync(r => r.Text, Ct),
        ["distinct counts"] = file => SumAsync(
            file.Scan<Row>().GroupBy(r => r.Few).Select(g => (g.Key, g.CountDistinct(r => r.Number))).As<ByFew>().ToRecordsAsync(Ct),
            static t => HashCode.Combine(t.Few, t.Count)),
        ["distinct counts of texts"] = file => SumAsync(
            file.Scan<Row>().GroupBy(r => r.Few).Select(g => (g.Key, g.CountDistinct(r => r.Text))).As<ByFew>().ToRecordsAsync(Ct),
            static t => HashCode.Combine(t.Few, t.Count)),
        ["growths"] = file => SumAsync(
            file.Scan<Row>().GroupBy(r => r.Few).Select(g => (g.Key, g.OrderedBy(r => r.Bytes).Increase(r => r.Number))).As<Grown>().ToRecordsAsync(Ct),
            static t => HashCode.Combine(t.Few, t.Growth)),
        ["growth"] = async file => await file.Scan<Row>().AggregateAsync(a => a.OrderedBy(r => r.Bytes).Increase(r => r.Number), Ct) ?? 0,
        ["as they stream"] = file => InOrderAsync(
            file.Scan<Row>().GroupBy(r => r.Rank).Select(g => (g.Key, g.Count(), g.Sum(r => r.Bytes))).As<ByNumber>().ToRecordsAsync(Ct),
            static t => HashCode.Combine(t.Number, t.Count, t.Bytes)),
        ["first rows as they stream"] = file => InOrderAsync(
            file.Scan<Row>().GroupBy(r => r.Rank).Select(g => (g.Key, g.First().Text)).As<Greatest>().ToRecordsAsync(Ct),
            static t => HashCode.Combine(t.Number, t.Text.Length, t.Text[^1])),
        ["numbers of each quarter"] = file => SumAsync(
            file.Scan<Row>().GroupBy(r => (r.Quarter, r.Number)).Select(g => (g.Key.Number, g.Count(), g.Sum(r => r.Bytes))).As<ByNumber>().ToRecordsAsync(Ct),
            static t => HashCode.Combine(t.Number, t.Count, t.Bytes)),
        ["distinct counts of each quarter"] = file => SumAsync(
            file.Scan<Row>().GroupBy(r => r.Quarter).Select(g => (g.Key, g.CountDistinct(r => r.Number))).As<ByFew>().ToRecordsAsync(Ct),
            static t => HashCode.Combine(t.Few, t.Count)),
        ["places"] = file => SumAsync(
            file.Scan<Row>().GroupBy(r => r.Place).Select(g => (g.Key, g.Count(), g.Sum(r => r.Bytes))).As<ByNumber>().ToRecordsAsync(Ct),
            static t => HashCode.Combine(t.Number, t.Count, t.Bytes)),
        ["distinct counts by place"] = file => SumAsync(
            file.Scan<Row>().GroupBy(r => r.Place).Select(g => (g.Key, g.CountDistinct(r => r.Bytes), g.Sum(r => r.Bytes))).As<ByNumber>().ToRecordsAsync(Ct),
            static t => HashCode.Combine(t.Number, t.Count, t.Bytes)),
        ["quantiles"] = file => SumAsync(
            file.Scan<Row>().GroupBy(r => r.Number).Select(g => (g.Key, g.Quantile(r => r.Bytes, 0.5))).As<Measured>().ToRecordsAsync(Ct),
            static t => HashCode.Combine(t.Number, t.Value)),
        ["quantiles of few"] = file => SumAsync(
            file.Scan<Row>().GroupBy(r => r.Few).Select(g => (g.Key, g.Quantile(r => r.Bytes, 0.5))).As<MeasuredFew>().ToRecordsAsync(Ct),
            static t => HashCode.Combine(t.Few, t.Value)),
        ["approximate counts"] = file => SumAsync(
            file.Scan<Row>().GroupBy(r => r.Number).Select(g => (g.Key, g.ApproximateCountDistinct(r => r.Bytes), g.Sum(r => r.Bytes))).As<ByNumber>().ToRecordsAsync(Ct),
            static t => HashCode.Combine(t.Number, t.Count, t.Bytes)),
        ["approximate counts of few"] = file => SumAsync(
            file.Scan<Row>().GroupBy(r => r.Few).Select(g => (g.Key, g.ApproximateCountDistinct(r => r.Text))).As<ByFew>().ToRecordsAsync(Ct),
            static t => HashCode.Combine(t.Few, t.Count)),
        ["variances"] = file => SumAsync(
            file.Scan<Row>().GroupBy(r => r.Number).Select(g => (g.Key, g.Variance(r => r.Bytes))).As<Measured>().ToRecordsAsync(Ct),
            static t => HashCode.Combine(t.Number, t.Value)),
        ["totals of a host's own"] = file => SumAsync(
            file.Scan<Row>().GroupBy(r => r.Number).Select(g => (g.Key, g.Count(), g.Aggregate<long, UnitsTotal, long>(r => r.Rank))).As<ByNumber>().ToRecordsAsync(Ct),
            static t => HashCode.Combine(t.Number, t.Count, t.Bytes)),
        ["three columns"] = file => SumAsync(
            file.Scan<Row>().GroupBy(r => (r.Number, r.Bytes, r.Few)).Select(g => (g.Key.Number, g.Count(), g.Sum(r => r.Bytes))).As<ByNumber>().ToRecordsAsync(Ct),
            static t => HashCode.Combine(t.Number, t.Count, t.Bytes)),
        ["texts of the greatest"] = file => SumAsync(
            file.Scan<Row>().GroupBy(r => r.Number).Select(g => (g.Key, g.MaxBy(r => r.Bytes).Text)).As<Named>().ToRecordsAsync(Ct),
            static t => HashCode.Combine(t.Number, t.Text?.Length, t.Text?[^1])),
        ["last in order"] = file => SumAsync(
            file.Scan<Row>().GroupBy(r => r.Few).Select(g => (g.Key, g.OrderedBy(r => r.Rank).Last(r => r.Number))).As<Grown>().ToRecordsAsync(Ct),
            static t => HashCode.Combine(t.Few, t.Growth)),
        ["last in order of many"] = file => SumAsync(
            file.Scan<Row>().GroupBy(r => r.Place).Select(g => (g.Key, g.OrderedBy(r => r.Rank).Last(r => r.Number))).As<Latest>().ToRecordsAsync(Ct),
            static t => HashCode.Combine(t.Place, t.Number)),
        ["of a result"] = file => SumAsync(
            file.Scan<Row>().GroupBy(r => (r.Few, r.Text)).Select(g => (g.Key.Few, g.Key.Text, g.Count())).As<ByBoth>()
                .GroupBy(t => t.Text).Select(g => (g.Key, g.Sum(t => t.Count))).As<ByText>().ToRecordsAsync(Ct),
            static t => (t.Text.Length * 31L) + (t.Text[^1] * t.Count)),
        ["distinct of each quarter"] = file => SumAsync(
            file.Scan<Row>().Select(r => (r.Quarter, r.Number)).Distinct().As<InQuarter>().ToRecordsAsync(Ct),
            static t => HashCode.Combine(t.Quarter, t.Number)),
        ["distinct ranks"] = file => SumAsync(file.Scan<Row>().Select(r => r.Rank).Distinct().ToValuesAsync(Ct), static rank => HashCode.Combine(rank)),
        ["distinct"] = file => SumAsync(file.Scan<Row>().Select(r => r.Number).Distinct().ToValuesAsync(Ct), static number => number),
    };

    public static TheoryData<string, int, int> Cases
    {
        get
        {
            TheoryData<string, int, int> cases = [];
            foreach (string question in s_questions.Keys)
            {
                cases.Add(question, 1, 1);
                cases.Add(question, 4, 1);
                cases.Add(question, 4, 4);

                // From eight lanes the core holds the groups for its speed.
                cases.Add(question, 8, 1);
            }

            return cases;
        }
    }

    public static TheoryData<string, int, int> CopyCases
    {
        get
        {
            TheoryData<string, int, int> cases = [];
            foreach (string question in s_questions.Keys)
            {
                cases.Add(question, 1, 1);
                cases.Add(question, 4, 1);
                cases.Add(question, 4, 4);
            }

            return cases;
        }
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task TenTimesTheRowsHoldNoMore(string question, int degree, int together)
    {
        long few = await PeakAsync(question, degree, together, Budget, files.FewPath);
        long many = await PeakAsync(question, degree, together, Budget, files.ManyPath);
        Assert.True(
            few <= Budget && many <= Budget,
            $"{question} at {degree}, {together} together: {few >> 10} KiB held at its peak over {Few} rows, {many >> 10} over {Many}, under {Budget >> 10}");
    }

    /// <summary>
    /// The ranges of a stream follow one another while those after them hold the rest of its budget: what following one takes
    /// is asked first. Many streams at once, each under a budget of its own, for their lanes to fall behind one another.
    /// </summary>
    [Theory]
    [InlineData("as they stream")]
    [InlineData("distinct counts of each quarter")]
    public async Task RangesThatFollowOneAnotherHoldNoMore(string question)
    {
        const int Streams = 24;
        const int Degree = 4;
        long[] held = await Task.WhenAll(Enumerable.Range(0, Streams).Select(_ => Task.Run(() => PeakAsync(question, Degree, 1, Budget, files.ManyPath), Ct)));
        Assert.All(held, peak => Assert.True(peak <= Budget, $"{question}: {peak >> 10} KiB held at its peak under {Budget >> 10}"));
    }

    /// <summary>
    /// A stream whose ranges wait for lanes that others hold is none of the work that goes on: the others may be waiting for
    /// memory, and the first of them goes on. Counted as work, four such questions at four lanes held one another up for good.
    /// </summary>
    [Theory]
    [InlineData("as they stream")]
    [InlineData("distinct counts of each quarter")]
    public async Task AStreamThatWaitsForALaneHoldsUpNoOne(string question)
    {
        const int Degree = 4;
        Func<VortexFile, Task<long>> ask = s_questions[question];
        long expected = (await AskAsync(ask, Degree, 1, new QueryMemoryBudget(2L << 30), files.FewPath))[0];
        QueryMemoryBudget budget = new QueryMemoryBudget(Budget);
        await using VortexSession session = VortexSession.Create(options =>
        {
            options.MaxDegreeOfParallelism = Degree;
            options.MemoryBudget = budget;
        });
        await using VortexFile file = await session.OpenAsync(files.FewPath, cancellationToken: Ct);
        long[] held = Lanes.Take(session.Lanes, Degree);
        Assert.Equal(Degree, held.Length);
        Task<long> stream = Task.Run(() => ask(file), Ct);
        while (session.Lanes.Waiting == 0)
        {
            await Task.Yield();
        }

        using (QueryMemory other = new QueryMemory(budget))
        using (MemoryStep step = other.Step())
        {
            Assert.True(await step.HoldAsync(Budget, Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), Ct));
        }

        foreach (long entered in held)
        {
            session.Lanes.Exit(entered);
        }

        Assert.Equal(expected, await stream);
        Assert.Equal(0, budget.ReservedBytes);
    }

    /// <summary>
    /// The same over a file read by copy, as a store's objects are, whose segments the session's cache keeps: they are the
    /// process's to let go of, and no part of what the question holds. Every question alone and beside three others: what
    /// each reads ahead leaves the tables of all four their room, where a quarter of the budget each left them none.
    /// </summary>
    [Theory]
    [MemberData(nameof(CopyCases))]
    public async Task AFileReadByCopyHoldsNoMore(string question, int degree, int together)
    {
        long held = await PeakAsync(question, degree, together, Budget, files.ManyPath, maps: false);
        Assert.True(held <= Budget, $"{question} at {degree}, {together} together: {held >> 10} KiB held at its peak under {Budget >> 10}");
    }

    /// <summary>
    /// A part of the groups weighs several times the budget: it comes back from the scratch in halves, then in halves of
    /// those. A group's points weigh as much: they are sorted in runs on the scratch.
    /// </summary>
    [Theory]
    [InlineData("numbers")]
    [InlineData("texts")]
    [InlineData("composite")]
    [InlineData("greatest texts")]
    [InlineData("first rows")]
    [InlineData("first keys")]
    [InlineData("ordered twice")]
    [InlineData("filtered once taken")]
    [InlineData("passed over")]
    [InlineData("passed over then filtered")]
    [InlineData("distinct counts")]
    [InlineData("distinct counts of each quarter")]
    [InlineData("distinct")]
    [InlineData("distinct of each quarter")]
    [InlineData("growths")]
    [InlineData("growth")]
    public async Task APartLargerThanTheBudgetIsReadInHalves(string question)
    {
        const long Little = 256L << 10;
        long held = await PeakAsync(question, 1, 1, Little, files.ManyPath);
        Assert.True(held <= Little + Floor(1), $"{question}: {held >> 10} KiB held at its peak under {Little >> 10}");
    }

    private static async Task<long> PeakAsync(string question, int degree, int together, long bytes, string path, bool maps = true)
    {
        Func<VortexFile, Task<long>> ask = s_questions[question];
        long expected = (await AskAsync(ask, 4, 1, new QueryMemoryBudget(2L << 30), path))[0];
        QueryMemoryBudget budget = new QueryMemoryBudget(bytes);
        Assert.All(await AskAsync(ask, degree, together, budget, path, maps), answer => Assert.Equal(expected, answer));
        Assert.Equal(0, budget.ReservedBytes);
        return budget.PeakBytes;
    }

    private static async Task<long[]> AskAsync(Func<VortexFile, Task<long>> ask, int degree, int together, QueryMemoryBudget budget, string path, bool maps = true)
    {
        await using VortexSession session = VortexSession.Create(options =>
        {
            options.MaxDegreeOfParallelism = degree;
            options.MemoryBudget = budget;
            options.MapFiles = maps;
        });
        await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
        return await Task.WhenAll(Enumerable.Range(0, together).Select(_ => Task.Run(() => ask(file), Ct)));
    }

    private static async Task<long> SumAsync<T>(IAsyncEnumerable<T> rows, Func<T, long> value)
    {
        long sum = 0;
        await foreach (T row in rows)
        {
            sum += value(row);
            await ReadAsync();
        }

        return sum;
    }

    private static async Task<long> InOrderAsync<T>(IAsyncEnumerable<T> rows, Func<T, long> value)
    {
        long sum = 0;
        await foreach (T row in rows)
        {
            sum = unchecked((sum * 31) + value(row));
            await ReadAsync();
        }

        return sum;
    }

    /// <summary>The same rows, some and ten times as many, written once: nearly each its own number and its own text.</summary>
    public sealed class Files : IAsyncLifetime
    {
        private readonly string _directory = TestScratch.Create("vorticity-wall-");

        internal string FewPath => Path.Combine(_directory, "few.vortex");

        internal string ManyPath => Path.Combine(_directory, "many.vortex");

        public async ValueTask InitializeAsync()
        {
            await WriteAsync(FewPath, Few);
            await WriteAsync(ManyPath, Many);
        }

        private static async Task WriteAsync(string path, int count)
        {
            Random random = new Random(7);
            await using VortexFileWriter writer = VortexSession.Default.CreateWriter<Row>(path, new VortexWriteOptions { BlockRows = 4_096, ChunkTargetBytes = 128 << 10 });
            Row[] rows = new Row[50_000];
            for (int at = 0; at < count; at += rows.Length)
            {
                for (int i = 0; i < rows.Length; i++)
                {
                    rows[i] = new Row(
                        random.NextInt64(1L << 40), $"/items/{random.NextInt64(1L << 40):x}", random.Next(100), random.Next(100_000),
                        at + i, (int)((at + i) * 4L / count), (at + i) * 48_271L % count);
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
    public partial record struct Row(long Number, string Text, int Few, int Bytes, long Rank, int Quarter, long Place);

    [VortexRecord]
    public partial record struct ByNumber(long Number, long Count, long Bytes);

    [VortexRecord]
    public partial record struct ByText(string Text, long Count);

    [VortexRecord]
    public partial record struct ByBoth(int Few, string Text, long Count);

    [VortexRecord]
    public partial record struct Greatest(long Number, string Text);

    [VortexRecord]
    public partial record struct ByFew(int Few, long Count);

    [VortexRecord]
    public partial record struct Measured(long Number, double? Value);

    [VortexRecord]
    public partial record struct MeasuredFew(int Few, double? Value);

    [VortexRecord]
    public partial record struct Named(long Number, string? Text);

    [VortexRecord]
    public partial record struct InQuarter(int Quarter, long Number);

    [VortexRecord]
    public partial record struct Latest(long Place, long? Number);

    [VortexRecord]
    public partial record struct Grown(int Few, long? Growth);
}
