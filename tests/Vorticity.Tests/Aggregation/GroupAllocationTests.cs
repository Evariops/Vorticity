// What a group by allocates once its process is warm, held against a ratchet: a whole query, from its
// plan to its last result, on every thread.
//
// WHY EVERY THREAD. A group by folds on lanes the pool schedules and merges its packets on any
// of them: the bytes the caller's thread allocates are a fraction of what the query costs. And what
// the rest allocates is what stops every lane: a collection of the workstation collector suspends
// every thread and collects on one. At fourteen lanes the stops took a fifth of the time of a group
// by 10⁷ hashed keys and of db-benchmark's q10 on 4·10⁶ rows, measured on 2026-10-09. So the figure
// is the process's, measured in AllocationCollection, which runs alone, and the aim is every axis at
// zero.
//
// WHY THE FLOOR OF SEVERAL QUERIES. The lanes take ranges from a queue in the order the pool runs
// them: the tables each grows and the pages its packets fill move a little from one query to the next. The floor of several queries is what a query cannot avoid; a
// cost paid on every one still raises it.
//
// THE CEILINGS sit just above the floor measured. LOWER ONE BY HAND in the commit that earns it, and
// never raise one without saying in the commit what grew and why.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Aggregating;
using Vorticity.Tests.Scan;
using Xunit;

namespace Vorticity.Tests.Aggregation;

[Collection(nameof(AllocationCollection))]
[Trait("Category", "RunsAlone")]
public sealed partial class GroupAllocationTests
{
    /// <summary>The rows of the file: enough for four lanes to judge their first rows (<see cref="AggregationPartition.JudgedRows"/>).</summary>
    private const int Rows = 1_000_000;

    /// <summary>Queries before any measurement: the JIT, its tiers and the pools' first rents.</summary>
    private const int WarmUp = 4;

    /// <summary>Queries measured, of which the floor is the answer.</summary>
    private const int Runs = 5;

    /// <summary>
    /// The queries measured at most, those past <see cref="Runs"/> while the floor is above the ceiling: the lanes of a query in three
    /// need at once a block more than the pool holds yet, and such queries follow each other. What every query pays, no number of them hides.
    /// </summary>
    private const int MostRuns = 40;

    private static readonly string[] Names = Texts("name", 1_000);

    private static readonly string[] Labels = Texts("label", 13);

    private static readonly Lazy<Task<string>> Written = new Lazy<Task<string>>(WriteAsync);

    /// <summary>
    /// The axes: a kind of key or of state each, at one lane and at four. The ceiling is a warm query's bytes on every thread.
    /// </summary>
    /// <remarks>
    /// Measured without the shuffle of every result's order the tests make. A lane's arrays come from the pool and go back to
    /// it, as they grow and when its tables die, and so does all a merge borrows and all a result holds until it is delivered:
    /// what is left is a query's own objects. At one lane, a ceiling is the highest floor seen and 512 bytes, rounded up to 512
    /// bytes: what the pool holds moves it by a hundred bytes or so; at four, whose schedule moves it more, the highest floor
    /// seen and 16 KiB, rounded up to 4 KiB.
    /// </remarks>
    private static readonly (string Axis, int Lanes, long Ceiling, Func<VortexFile, Task<long>> Query)[] Axes =
    [
        // A thousand integers numbered by their value, a table a lane.
        ("small integers", 1, 36_864, SmallAsync),
        ("small integers", 4, 126_976, SmallAsync),

        // A thousand short texts, hashed as their words.
        ("short texts", 1, 37_376, NamesAsync),
        ("short texts", 4, 143_360, NamesAsync),

        // A long integer a row, hashed.
        ("hashed integers", 1, 101_376, WideAsync),
        ("hashed integers", 4, 557_056, WideAsync),

        // Integers in no order over a span of 2·10⁶, the one the statistics bound them to.
        ("spread integers", 1, 107_008, DenseAsync),
        ("spread integers", 4, 385_024, DenseAsync),

        // Six keys, three texts and three integers, nearly a group a row: tuples of their values.
        ("six keys", 1, 108_032, SixAsync),
        ("six keys", 4, 884_736, SixAsync),

        // The hashed integers' groups, with an extreme of each type a group's state turns into from its
        // storage: an instant, a decimal, a uuid and a date. Each answer is built without a box, from
        // its storage and not through a literal, and the instant's zone is no longer decoded to learn
        // whether it has one: 154 MB to 2.2 MB at one lane, 170 MB to 18 MB at four. The decimal's and
        // the uuid's batches, widened to 128 bits, are copied into buffers each slot and each key now
        // gives back to the pool with the rest of its scratch, where every query took them
        // new, 1 MiB a reader: 2.2 MB to 109 KB at one lane, 18 MB to 1.35 MB at four.
        ("typed extremes", 1, 109_568, ExtremesAsync),
        ("typed extremes", 4, 929_792, ExtremesAsync),

        // The hashed integers' groups, with the price of the row of each group's largest value and the
        // day of its first row: the rows chosen are read after the pass, in one take of the file. The
        // fetch's positions and the values it reads come from the pool and go back to it, the
        // take reads the sorted positions where they lie rather than two copies of them, and a column of
        // chosen values gives its scratch back: 89 MB to 117 KB at one lane. At four lanes, 97 MB to 9 to
        // 12 MB, most of it the merge's key tables, which the pool hands back or not depending on what the
        // tests before it left: not held to a ceiling until it does.
        ("chosen rows", 1, 117_248, ChosenAsync),

        // The hashed integers' groups ordered by their count: the groups in their order, and the copies a filter or a
        // window of them makes, are arrays of the pool the result holds until it is delivered, where every
        // query made them new, four bytes a group.
        ("ordered integers", 1, 101_376, OrderedAsync),

        // The hashed integers' distinct values, a million.
        ("distinct integers", 4, 720_896, DistinctAsync),
    ];

    [Fact]
    public async Task EveryWarmGroupByAllocatesWithinItsCeiling()
    {
        ReleaseOnlyCeilings.Require();
        string path = await Written.Value;
        StringBuilder report = new StringBuilder("GROUP BY ALLOCATIONS: a warm query on every thread, floor of ")
            .Append(Runs.ToString(CultureInfo.InvariantCulture))
            .Append(" after ")
            .Append(WarmUp.ToString(CultureInfo.InvariantCulture))
            .Append('\n');

        // The tests shuffle every result's order (ShuffledOrder), a copy of it a part, which a query
        // outside them never makes: measured without, as alone in its collection nothing else runs.
        bool shuffled = AggregationPlan.ShuffledOrder;
        AggregationPlan.ShuffledOrder = false;
        try
        {
            await MeasureAsync(path, report);
        }
        finally
        {
            AggregationPlan.ShuffledOrder = shuffled;
        }
    }

    private static async Task MeasureAsync(string path, StringBuilder report)
    {
        List<string> failures = [];
        foreach ((string axis, int lanes, long ceiling, Func<VortexFile, Task<long>> query) in Axes)
        {
            await using VortexSession session = VortexSession.Create(options => options.MaxDegreeOfParallelism = lanes);
            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            for (int i = 0; i < WarmUp; i++)
            {
                await query(file);
            }

            long floor = long.MaxValue;
            for (int i = 0; i < Runs || (floor > ceiling && i < MostRuns); i++)
            {
                long before = GC.GetTotalAllocatedBytes(precise: true);
                long rows = await query(file);
                long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
                Assert.Equal((long)Rows, rows);
                floor = Math.Min(floor, allocated);
            }

            string name = string.Create(CultureInfo.InvariantCulture, $"{axis}, {lanes} lane{(lanes > 1 ? "s" : "")}");
            report.Append("    ")
                .Append(name.PadRight(28))
                .Append(floor.ToString("N0", CultureInfo.InvariantCulture).PadLeft(14))
                .Append(" B   ceiling ")
                .Append(ceiling.ToString("N0", CultureInfo.InvariantCulture).PadLeft(14))
                .Append("   headroom ")
                .Append((ceiling - floor).ToString("N0", CultureInfo.InvariantCulture).PadLeft(12))
                .Append('\n');
            if (floor > ceiling)
            {
                failures.Add(string.Create(CultureInfo.InvariantCulture, $"{name} allocated {floor:N0} B against a ceiling of {ceiling:N0} B"));
            }
        }

        Console.Out.Write(report.ToString());

        // Reported together, as the read paths are: a change that moves one axis usually moves several.
        Assert.True(failures.Count == 0, string.Join("\n", failures) + "\n" + report);
    }

    private static Task<long> SmallAsync(VortexFile file) =>
        CountAsync<IntTotal>(file.Scan<Row>().GroupBy(r => r.Small).Select(g => (g.Key, g.Count(), g.Sum(r => r.Value))), 1);

    private static Task<long> NamesAsync(VortexFile file) =>
        CountAsync<NameTotal>(file.Scan<Row>().GroupBy(r => r.Name).Select(g => (g.Key, g.Count(), g.Sum(r => r.Value))), 1);

    private static Task<long> WideAsync(VortexFile file) =>
        CountAsync<WideTotal>(file.Scan<Row>().GroupBy(r => r.Wide).Select(g => (g.Key, g.Count(), g.Sum(r => r.Value))), 1);

    private static Task<long> OrderedAsync(VortexFile file) =>
        CountAsync<WideTotal>(file.Scan<Row>().GroupBy(r => r.Wide).OrderByDescending(g => g.Count()).Select(g => (g.Key, g.Count(), g.Sum(r => r.Value))), 1);

    private static Task<long> DenseAsync(VortexFile file) =>
        CountAsync<IntTotal>(file.Scan<Row>().GroupBy(r => r.Dense).Select(g => (g.Key, g.Count(), g.Sum(r => r.Value))), 1);

    private static Task<long> SixAsync(VortexFile file) =>
        CountAsync<SixTotal>(
            file.Scan<Row>().GroupBy(r => (r.Name, r.Label, r.City, r.Small, r.Dense, r.Other))
                .Select(g => (g.Key.Item1, g.Key.Item2, g.Key.Item3, g.Key.Item4, g.Key.Item5, g.Key.Item6, g.Count(), g.Sum(r => r.Value))),
            6);

    private static Task<long> ExtremesAsync(VortexFile file) =>
        CountAsync<WideExtremes>(
            file.Scan<Row>().GroupBy(r => r.Wide).Select(g => (g.Key, g.Count(), g.Max(r => r.At), g.Min(r => r.Price), g.Max(r => r.Id), g.Min(r => r.Day))),
            1);

    private static Task<long> ChosenAsync(VortexFile file) =>
        CountAsync<WideChosen>(
            file.Scan<Row>().GroupBy(r => r.Wide).Select(g => (g.Key, g.Count(), g.MaxBy(r => r.Value).Price, g.First().Day)),
            1);

    /// <summary>The distinct values of the hashed integers, one a row, counted.</summary>
    private static async Task<long> DistinctAsync(VortexFile file)
    {
        Aggregation<long> values = file.Scan<Row>().Select(r => r.Wide).Distinct();
        long rows = 0;
        await foreach (long value in values)
        {
            rows += value >= 0 ? 1 : 0;
        }

        return rows;
    }

    /// <summary>
    /// Runs <paramref name="query"/> and reads its result as the batches it is, its counts summed: the rows the groups hold.
    /// </summary>
    /// <param name="query">The query to run.</param>
    /// <param name="counted">The column of the counts.</param>
    private static async Task<long> CountAsync<TRecord>(Vorticity.Aggregation query, int counted)
        where TRecord : IVortexRecord<TRecord>
    {
        long rows = 0;
        await foreach (Columns<TRecord> batch in query.As<TRecord>())
        {
            rows += Sum(batch.Column<long>(counted).Values);
        }

        return rows;
    }

    private static long Sum(ReadOnlySpan<long> values)
    {
        long sum = 0;
        foreach (long value in values)
        {
            sum += value;
        }

        return sum;
    }

    private static async Task<string> WriteAsync()
    {
        // One per run, named by the process, gone when the run ends.
        string directory = Path.Combine(AppContext.BaseDirectory, "group-allocations");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, $"rows-{Environment.ProcessId}.vortex");
        AppDomain.CurrentDomain.ProcessExit += (_, _) => System.IO.File.Delete(path);

        Row[] rows = new Row[Rows];
        for (int row = 0; row < Rows; row++)
        {
            ulong mixed = (ulong)row * 0x9E37_79B9_7F4A_7C15UL;
            rows[row] = new Row(
                row % 1_000,
                Names[(int)((mixed >> 40) % 1_000)],
                (long)(mixed & long.MaxValue),
                (int)((mixed >> 24) % (2 * Rows)),
                row % 7,
                Labels[row % 13],
                Names[row % 97],
                row,
                Epoch.AddSeconds(row),
                (row % 100_000) / 100m,
                new Guid((int)(mixed >> 32), (short)mixed, (short)(mixed >> 16), (byte)row, 1, 2, 3, 4, 5, 6, 7),
                DateOnly.FromDayNumber(738_000 + (row % 3_000)));
        }

        await using VortexFileWriter writer = VortexSession.Default.CreateWriter<Row>(path);
        await writer.WriteAsync<Row>(rows, CancellationToken.None);
        await writer.CompleteAsync(CancellationToken.None);
        return path;
    }

    private static string[] Texts(string prefix, int count)
    {
        string[] texts = new string[count];
        for (int i = 0; i < count; i++)
        {
            texts[i] = string.Create(CultureInfo.InvariantCulture, $"{prefix}-{i}");
        }

        return texts;
    }

    private static readonly DateTime Epoch = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [VortexRecord]
    public partial record struct Row(
        int Small,
        string Name,
        long Wide,
        int Dense,
        int Other,
        string Label,
        string City,
        long Value,
        [VortexColumn(TimeZone = "UTC")] DateTime At,
        [VortexColumn(Precision = 18, Scale = 2)] decimal Price,
        Guid Id,
        DateOnly Day);

    [VortexRecord]
    public partial record struct WideChosen(long Key, long Count, decimal? Richest, DateOnly? First);

    [VortexRecord]
    public partial record struct WideExtremes(long Key, long Count, DateTime? Latest, decimal? Cheapest, Guid? Highest, DateOnly? First);

    [VortexRecord]
    public partial record struct IntTotal(int Key, long Count, long Sum);

    [VortexRecord]
    public partial record struct NameTotal(string Key, long Count, long Sum);

    [VortexRecord]
    public partial record struct WideTotal(long Key, long Count, long Sum);

    [VortexRecord]
    public partial record struct SixTotal(string Name, string Label, string City, int Small, int Dense, int Other, long Count, long Sum);
}
