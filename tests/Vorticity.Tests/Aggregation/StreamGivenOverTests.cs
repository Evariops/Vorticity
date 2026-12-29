// A group by that streams holds the groups of one value of its sorted key. When its budget does not hold them, the groups not
// delivered go through the scratch: the result is the one a budget with room gives, in the same order.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Aggregating;
using Xunit;

namespace Vorticity.Tests.Aggregation;

public sealed partial class StreamGivenOverTests(StreamGivenOverTests.Written written) : IClassFixture<StreamGivenOverTests.Written>
{
    private const int Rows = 160_000;

    // The steps on both sides of one that holds most of the rows, each of a few, and the rows of no step.
    private const int Nulls = 500;
    private const int Small = 40;
    private const int Before = 100;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly Dictionary<string, Question> s_questions = new Dictionary<string, Question>
    {
        ["a window and an order"] = new Question<Stepped>(file => file.Scan<Row>().GroupBy(r => (r.Step, r.Number))
            .OrderBy(g => g.Key.Step).ThenBy(g => g.Key.Number).Skip(500).Take(90_000).Select(g => (g.Key.Step, g.Key.Number, g.Count(), g.Sum(r => r.Value)))),
        ["every group, the null ones last"] = new Question<Stepped>(file => file.Scan<Row>().GroupBy(r => (r.Step, r.Number))
            .OrderBy(g => g.Key.Step).ThenBy(g => g.Key.Number).Select(g => (g.Key.Step, g.Key.Number, g.Count(), g.Sum(r => r.Value)))),
        ["backwards"] = new Question<Stepped>(file => file.Scan<Row>().GroupBy(r => (r.Step, r.Number))
            .OrderByDescending(g => g.Key.Step).ThenBy(g => g.Key.Number).Take(50_000).Select(g => (g.Key.Step, g.Key.Number, g.Count(), g.Sum(r => r.Value)))),
        ["filtered, on a text"] = new Question<Named>(file => file.Scan<Row>().Where(r => r.Value != 3).GroupBy(r => (r.Name, r.Number))
            .Where(g => g.Sum(r => r.Value) > 100).OrderBy(g => g.Key.Name).ThenBy(g => g.Key.Number).Skip(7).Select(g => (g.Key.Name, g.Key.Number, g.Count(), g.Sum(r => r.Value)))),
        ["on a day of a time"] = new Question<Dated>(file => file.Scan<Row>().GroupBy(r => (Day: r.At.Truncate(CalendarUnit.Day), r.Number))
            .OrderBy(g => g.Key.Day).ThenBy(g => g.Key.Number).Select(g => (g.Key.Day, g.Key.Number, g.Count(), g.Sum(r => r.Value)))),
        ["counts of distinct values"] = new Question<Distincts>(file => file.Scan<Row>().GroupBy(r => r.Step)
            .Select(g => (g.Key, g.CountDistinct(r => r.Number), g.Count(), g.Sum(r => r.Value)))),
    };

    public static TheoryData<string, int> Cases
    {
        get
        {
            TheoryData<string, int> cases = [];
            foreach (string question in s_questions.Keys)
            {
                cases.Add(question, 1);
                cases.Add(question, 4);
            }

            return cases;
        }
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task TheGroupsNoBudgetHoldsComeFromTheScratchInTheStreamsOrder(string question, int degree)
    {
        (string[] expected, long groups, _) = await AnswerAsync(s_questions[question], degree, 1L << 30);
        (string[] rows, long given, bool spilled) = await AnswerAsync(s_questions[question], degree, 1L << 20);
        Assert.True(spilled, "every group fit the budget: the stream gave nothing over");
        Assert.Equal(expected, rows);
        Assert.True(given >= rows.Length && given <= groups + rows.Length, $"{given} groups counted for {groups}");
    }

    /// <summary>With no order asked, the groups of a value of the key come after those of the values before it all the same.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task WithNoOrderTheGroupsStillComeInTheKeysOrder(int degree)
    {
        await using VortexSession session = Session(degree, 1L << 20);
        await using VortexFile file = await session.OpenAsync(written.Path, cancellationToken: Ct);
        List<(int Step, long Number)> met = [];
        long at = 0;
        Vorticity.Aggregation query = Query();
        await foreach (Counted counted in query.As<Counted>().ToRecordsAsync(Ct))
        {
            met.Add((counted.Step ?? int.MaxValue, counted.Number));
            at += counted.Count;
        }

        Assert.Equal(Rows, at);
        Assert.Equal(met.Count, met.Distinct().Count());
        Assert.Equal(met.Select(m => m.Step).Order(), met.Select(m => m.Step));
        Assert.True(Spilled(query));

        // The batches of the rest go on from the row the stream's ended at.
        long next = 0;
        await foreach (RecordBatch batch in Query().As<Counted>().ToBatchesAsync(Ct))
        {
            using (batch)
            {
                Assert.Equal(next, batch.StartRow);
                next += batch.RowCount;
            }
        }

        Assert.Equal(met.Count, next);

        Vorticity.Aggregation Query() => file.Scan<Row>().GroupBy(r => (r.Step, r.Number)).Select(g => (g.Key.Step, g.Key.Number, g.Count()));
    }

    private static bool Spilled(Vorticity.Aggregation query) =>
        ((AggregationQuery)query.Query).Plan.LastRun is { } run && run.SpilledRuns + (run.Core?.SpilledParts ?? 0) > 0;

    private static VortexSession Session(int degree, long budget) => VortexSession.Create(options =>
    {
        options.MaxDegreeOfParallelism = degree;
        options.MemoryBudget = new QueryMemoryBudget(budget);
    });

    private async Task<(string[] Rows, long Groups, bool Spilled)> AnswerAsync(Question question, int degree, long budget)
    {
        await using VortexSession session = Session(degree, budget);
        await using VortexFile file = await session.OpenAsync(written.Path, cancellationToken: Ct);
        Vorticity.Aggregation query = question.Of(file);
        Assert.True(StreamingGroupBatches.Streaming((AggregationQuery)query.Query) >= 0);
        List<string> rows = await question.RowsAsync(query);
        Assert.Equal(0, session.Options.MemoryBudget!.ReservedBytes);
        return ([.. rows], ((AggregationQuery)query.Query).Plan.LastGroups, Spilled(query));
    }

    /// <summary>A query on the rows, and its result as text.</summary>
    private abstract class Question(Func<VortexFile, Vorticity.Aggregation> of)
    {
        internal Func<VortexFile, Vorticity.Aggregation> Of { get; } = of;

        internal abstract Task<List<string>> RowsAsync(Vorticity.Aggregation query);
    }

    private sealed class Question<TRecord>(Func<VortexFile, Vorticity.Aggregation> of) : Question(of)
        where TRecord : struct, IVortexRecord<TRecord>
    {
        internal override async Task<List<string>> RowsAsync(Vorticity.Aggregation query)
        {
            List<string> rows = [];
            await foreach (TRecord record in query.As<TRecord>().ToRecordsAsync(Ct))
            {
                rows.Add(record.ToString()!);
            }

            return rows;
        }
    }

    public sealed class Written : IAsyncLifetime
    {
        public string Path { get; private set; } = "";

        public async ValueTask InitializeAsync()
        {
            string directory = System.IO.Path.Combine(AppContext.BaseDirectory, "stream-given-over");
            Directory.CreateDirectory(directory);
            Path = System.IO.Path.Combine(directory, $"{Environment.ProcessId}-{Guid.NewGuid():N}.vortex");
            Random random = new Random(11);
            DateTime start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            Row[] rows = new Row[Rows];
            for (int i = 0; i < Rows; i++)
            {
                int step = i < Before * Small ? i / Small : i < Rows - (Before * Small) ? Before : Before + 1 + ((i - (Rows - (Before * Small))) / Small);
                rows[i] = new Row(
                    i < Nulls ? null : step, $"step-{step:D5}", start.AddDays(step).AddTicks(i), random.NextInt64(1L << 40), random.Next(1_000));
            }

            await using VortexFileWriter writer = VortexSession.Default.CreateWriter<Row>(Path);
            await writer.WriteAsync<Row>(rows, Ct);
            await writer.CompleteAsync(Ct);
        }

        public ValueTask DisposeAsync()
        {
            System.IO.File.Delete(Path);
            return ValueTask.CompletedTask;
        }
    }

    [VortexRecord]
    public partial record struct Row(int? Step, string Name, DateTime At, long Number, int Value);

    [VortexRecord]
    public partial record struct Stepped(int? Step, long Number, long Count, long Sum);

    [VortexRecord]
    public partial record struct Named(string Name, long Number, long Count, long Sum);

    [VortexRecord]
    public partial record struct Dated(DateTime Day, long Number, long Count, long Sum);

    [VortexRecord]
    public partial record struct Distincts(int? Step, long Distinct, long Count, long Sum);

    [VortexRecord]
    public partial record struct Counted(int? Step, long Number, long Count);
}
