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
/// The chosen rows of a result delivered in parts, its groups in no order of the file: the rows of every part taken in one
/// read of the file a choice, whatever the parts, each group's values its own row's.
/// </summary>
public sealed partial class LateRowsTests(LateRowsTests.Trades trades) : IClassFixture<LateRowsTests.Trades>
{
    private const int Rows = 200_000;
    private const int BlockRows = 4_096;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string, int, long> Cases
    {
        get
        {
            TheoryData<string, int, long> cases = [];
            foreach (string question in s_questions.Keys)
            {
                cases.Add(question, 1, 1L << 20);
                cases.Add(question, 4, 4L << 20);
                cases.Add(question, 4, 1L << 30);
            }

            return cases;
        }
    }

    private static readonly Dictionary<string, (Func<VortexFile, IAsyncEnumerable<Told>> Ask, Func<Trade[], IEnumerable<Told>> Expected, bool Ordered)> s_questions = new()
    {
        ["first"] = (
            static file => file.Scan<Trade>().GroupBy(t => t.Symbol).Select(g => (g.Key, g.Count(), g.First().Note, g.First().Price, g.First().Price)).As<Told>().ToRecordsAsync(Ct),
            static rows => rows.GroupBy(t => t.Symbol).Select(g => new Told(g.Key, g.Count(), g.First().Note, g.First().Price, g.First().Price)),
            false),
        ["first, last and highest"] = (
            static file => file.Scan<Trade>().GroupBy(t => t.Symbol)
                .Select(g => (g.Key, g.Count(), g.MaxBy(t => t.Size).Note, g.First().Price, g.Last().Price)).As<Told>().ToRecordsAsync(Ct),
            static rows => rows.GroupBy(t => t.Symbol).Select(g => new Told(g.Key, g.Count(), g.MaxBy(t => t.Size).Note, g.First().Price, g.Last().Price)),
            false),
        ["none for some"] = (
            static file => file.Scan<Trade>().GroupBy(t => t.Symbol)
                .Select(g => (g.Key, g.Count(), g.Where(t => t.Size > 900_000).First().Note, g.First().Price, g.Where(t => t.Size > 900_000).Last().Price)).As<Told>().ToRecordsAsync(Ct),
            static rows => rows.GroupBy(t => t.Symbol).Select(g => new Told(
                g.Key, g.Count(), g.Where(t => t.Size > 900_000).Select(t => t.Note).FirstOrDefault(), g.First().Price,
                g.Where(t => t.Size > 900_000).Select(t => (double?)t.Price).LastOrDefault())),
            false),
        ["by key"] = (
            static file => file.Scan<Trade>().GroupBy(t => t.Symbol).Where(g => g.Count() > 1).OrderByDescending(g => g.Key).Skip(100).Take(20_000)
                .Select(g => (g.Key, g.Count(), g.Last().Note, g.First().Price, g.Last().Price)).As<Told>().ToRecordsAsync(Ct),
            static rows => rows.GroupBy(t => t.Symbol).Where(g => g.Count() > 1).OrderByDescending(g => g.Key).Skip(100).Take(20_000)
                .Select(g => new Told(g.Key, g.Count(), g.Last().Note, g.First().Price, g.Last().Price)),
            true),
        ["by a column of its last row"] = (
            static file => file.Scan<Trade>().GroupBy(t => t.Symbol).OrderByDescending(g => g.Last().Price).ThenBy(g => g.Key)
                .Select(g => (g.Key, g.Count(), g.Last().Note, g.First().Price, g.Last().Price)).As<Told>().ToRecordsAsync(Ct),
            static rows => rows.GroupBy(t => t.Symbol).OrderByDescending(g => g.Last().Price).ThenBy(g => g.Key)
                .Select(g => new Told(g.Key, g.Count(), g.Last().Note, g.First().Price, g.Last().Price)),
            true),
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task EachGroupReadsItsOwnRow(string question, int degree, long bytes)
    {
        (Func<VortexFile, IAsyncEnumerable<Told>> ask, Func<Trade[], IEnumerable<Told>> expected, bool ordered) = s_questions[question];
        QueryMemoryBudget budget = new QueryMemoryBudget(bytes);
        await using VortexSession session = Session(degree, budget);
        await using VortexFile file = await session.OpenAsync(trades.Path, cancellationToken: Ct);
        List<Told> told = [];
        await foreach (Told group in ask(file))
        {
            told.Add(group);
        }

        IEnumerable<Told> given = ordered ? told : told.OrderBy(static t => t.Symbol);
        Assert.Equal(ordered ? expected(trades.All) : expected(trades.All).OrderBy(static t => t.Symbol), given);
        Assert.Equal(0, budget.ReservedBytes);
    }

    /// <summary>A core's workers build parts as its pass ends, before anyone reads the result: they take the form the reader gathers.</summary>
    [Fact]
    public async Task APartBuiltBeforeTheResultIsReadTakesItsForm()
    {
        await using VortexSession session = Session(4, new QueryMemoryBudget(1L << 30));
        await using VortexFile file = await session.OpenAsync(trades.Path, cancellationToken: Ct);
        Vorticity.Aggregation firsts = file.Scan<Trade>().GroupBy(t => t.Symbol).Select(g => (g.Key, g.First().Note, g.First().Price));
        firsts.Plan.Core = true;
        firsts.Plan.CoreLanes = 2;
        AggregationQuery query = (AggregationQuery)firsts.Query;
        PartBuilder builder = new PartBuilder(query, 8_192);
        (AggregationOutcome outcome, _, _) = await query.Host.RunAsync(query, builder, Ct);
        PartResult part = (await outcome.Parts!.NextAsync(Ct))!;
        PartSlate slate = part.Slates[0];
        int columns = slate.Arena.GetNode(slate.Root).FieldCount;
        builder.Give(part);
        await outcome.Parts.StopAsync();
        outcome.Delivered();

        // The key, and the place of the row both columns are read from.
        Assert.Equal(2, columns);
        Assert.Equal(2, builder.Rows()!.PartSchema.Count);
        builder.Release();
    }

    /// <summary>A window without an order takes as many groups, whichever, each with its own row; the parts past it are not built.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task AWindowWithoutAnOrderReadsTheRowsOfItsGroups(int degree)
    {
        QueryMemoryBudget budget = new QueryMemoryBudget(1L << 20);
        await using VortexSession session = Session(degree, budget);
        await using VortexFile file = await session.OpenAsync(trades.Path, cancellationToken: Ct);
        Dictionary<int, (string? First, string? Last)> expected = trades.All.GroupBy(t => t.Symbol).ToDictionary(g => g.Key, g => (g.First().Note, g.Last().Note));
        List<Told> told = [];
        await foreach (Told group in file.Scan<Trade>().GroupBy(t => t.Symbol)
            .Select(g => (g.Key, g.Count(), g.Last().Note, g.First().Price, g.Last().Price)).Skip(10).Take(3_000).As<Told>().ToRecordsAsync(Ct))
        {
            told.Add(group);
        }

        Assert.Equal(3_000, told.Select(static t => t.Symbol).Distinct().Count());
        Assert.All(told, t => Assert.Equal(expected[t.Symbol].Last, t.Note));
        Assert.Equal(0, budget.ReservedBytes);
    }

    [Theory]
    [InlineData(1, 1L << 20)]
    [InlineData(4, 4L << 20)]
    [InlineData(4, 1L << 30)]
    public async Task ThePartsReadTheFileOnceAChoice(int degree, long bytes)
    {
        await using VortexSession session = Session(degree, new QueryMemoryBudget(bytes));
        await using VortexFile file = await session.OpenAsync(trades.Path, cancellationToken: Ct);
        Aggregation<long> counts = file.Scan<Trade>().GroupBy(t => t.Symbol).Select(g => g.Count());
        await counts.ToListAsync(Ct);
        long none = counts.Metrics.BlocksDecoded;
        Aggregation<string?> firsts = file.Scan<Trade>().GroupBy(t => t.Symbol).Select(g => g.First().Note);
        await firsts.ToListAsync(Ct);
        long first = firsts.Metrics.BlocksDecoded - none;
        Vorticity.Aggregation ends = file.Scan<Trade>().GroupBy(t => t.Symbol).Select(g => (g.First().Note, g.Last().Note));
        await foreach (Ends _ in ends.As<Ends>().ToRecordsAsync(Ct))
        {
        }

        long both = ends.Metrics.BlocksDecoded - none;

        // Each batch of the take may decode again the block the one before it ended in.
        const int Blocks = (Rows / BlockRows) + 1;
        Assert.True(first <= 8 * Blocks && both <= 16 * Blocks, $"{first} blocks for the first rows and {both} for the last too, of {Blocks}");
    }

    private static VortexSession Session(int degree, QueryMemoryBudget budget) => VortexSession.Create(options =>
    {
        options.MaxDegreeOfParallelism = degree;
        options.MemoryBudget = budget;
    });

    /// <summary>Two hundred thousand trades of about eighty thousand symbols, in no order, written once.</summary>
    public sealed class Trades : IAsyncLifetime
    {
        private readonly string _directory = TestScratch.Create("vorticity-late-");

        internal string Path => System.IO.Path.Combine(_directory, "trades.vortex");

        internal Trade[] All { get; private set; } = [];

        public async ValueTask InitializeAsync()
        {
            Random random = new Random(11);
            All = [.. Enumerable.Range(0, Rows).Select(i => new Trade(random.Next(80_000), random.Next(1_000_000), i % 7 == 0 ? null : $"note {i:x} of {random.Next(1_000)}", random.Next(100_000) / 8.0))];
            await using VortexFileWriter writer = VortexSession.Default.CreateWriter<Trade>(Path, new VortexWriteOptions { BlockRows = BlockRows, ChunkTargetBytes = 64 << 10 });
            await writer.WriteAsync<Trade>(All, Ct);
            await writer.CompleteAsync(Ct);
        }

        public ValueTask DisposeAsync()
        {
            Refusals.DeleteDirectory(_directory);
            return ValueTask.CompletedTask;
        }
    }

    [VortexRecord]
    public partial record struct Trade(int Symbol, int Size, string? Note, double Price);

    [VortexRecord]
    public partial record struct Ends(string? First, string? Last);

    [VortexRecord]
    public partial record struct Told(int Symbol, long Count, string? Note, double? First, double? Last);
}
