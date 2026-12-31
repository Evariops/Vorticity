using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Aggregating;
using Xunit;

namespace Vorticity.Tests.Aggregation;

/// <summary>
/// The work a group by does, counted, not timed: on files cut from the high-cardinality bench's, each
/// query's rows by lane, groups, the arrays its tables took as they grew and the bytes they copied, the
/// key blocks by how they were grouped, the merge's entries, the most it reserved, and the core's
/// counts. At one lane every count is exact and written below; at four, where the queue hands out its
/// ranges as the lanes come, bounded. A change that moves a count fails here until the line is written
/// again, in the commit that moved it, with the reason in its message: a ratchet on the work, which a
/// shared machine's clock cannot resolve.
/// </summary>
public sealed partial class WorkCounterTests
{
    private const int SpreadRows = 300_000;
    private const int PageRows = 200_000;
    private const int VisitRows = 300_000;
    private const int NameRows = 200_000;

    /// <summary>The counts at one lane, a line a query, as <see cref="Line"/> writes them.</summary>
    private static readonly string[] Expected =
    [
        "count and sum by 10^3 values: result 1501672601, rows 300000, lanes 1, lane groups 1000, arrays 3 of 53248 B, copied 0 B, blocks 0/0/4, merge 0 parts 0 entries, peak 3145728 B",
        "count and sum by 10^5 values: result 1501672601, rows 300000, lanes 1, lane groups 95013, arrays 23 of 6062016 B, copied 0 B, blocks 0/0/4, merge 0 parts 0 entries, peak 8388608 B",
        "count and sum by 10^6 values: result 1501672601, rows 300000, lanes 1, lane groups 259343, arrays 36 of 13352896 B, copied 0 B, blocks 0/0/4, merge 0 parts 0 entries, peak 14680064 B",
        "count and sum by an ordered key: result 1501672601, rows 300000, lanes 1, lane groups 1, arrays 38 of 2637888 B, copied 0 B, blocks 4/0/0, merge 0 parts 0 entries, peak 6291456 B",
        "count and sum by a strided long: result 1501672601, rows 300000, lanes 1, lane groups 259147, arrays 78 of 42059728 B, copied 0 B, blocks 0/0/4, merge 0 parts 0 entries, peak 31457280 B",
        "distinct count by 10^5 values: result 299955, rows 300000, lanes 1, lane groups 95013, arrays 69 of 30391840 B, copied 8388352 B, blocks 0/0/4, merge 0 parts 0 entries, peak 22020096 B",
        "distinct values of 10^6: result 129508936719, rows 300000, lanes 1, lane groups 259343, arrays 34 of 6275008 B, copied 0 B, blocks 0/0/4, merge 0 parts 0 entries, peak 7340032 B",
        "count by a text: result 200000, rows 200000, lanes 1, lane groups 49081, arrays 54 of 7846464 B, copied 1833792 B, blocks 0/12/1, merge 0 parts 0 entries, peak 8388608 B",
        "count by a text and an int: result 200000, rows 200000, lanes 1, lane groups 196058, arrays 92 of 19791168 B, copied 3930816 B, blocks 0/0/0, merge 0 parts 0 entries, peak 14680064 B",
        "count by a name, each once then all again: result 200000, rows 200000, lanes 1, lane groups 100000, arrays 72 of 15626176 B, copied 0 B, blocks 0/0/4, merge 0 parts 0 entries, peak 12582912 B",
        "least and greatest text by 10^3 values: result 56000, rows 200000, lanes 1, lane groups 1000, arrays 22 of 172032 B, copied 0 B, blocks 0/0/13, merge 0 parts 0 entries, peak 2097152 B",
        "distinct users by day: result 299552, rows 300000, lanes 1, lane groups 1, arrays 919 of 6633152 B, copied 24 B, blocks 4/0/0, merge 0 parts 0 entries, peak 5242880 B",
    ];

    [Fact]
    public async Task EveryQueryDoesTheWorkItDidAtOneLane()
    {
        Assert.SkipUnless(Environment.Is64BitProcess, "the arrays that hold references are shorter in a 32-bit process");
        List<string> lines = [];
        foreach ((string name, Func<VortexFile, Task<(long Result, AggregationPlan Plan)>> run, Func<Task<string>> path) in Queries())
        {
            // A memory of its own, whose pages no other test's lack of room has given back.
            await using VortexSession session = VortexSession.Create(options =>
            {
                options.MaxDegreeOfParallelism = 1;
                options.MemoryBudget = Budgets.Of(1L << 30);
            });
            await using VortexFile file = await HostProcess.OpenMappedAsync(session, await path(), Ct);
            (long result, AggregationPlan plan) = await run(file);
            lines.Add(Line(name, result, plan));
        }

        // Every line printed when one differs, to be written again above once the change is meant.
        List<string> differ = [.. lines.Where((line, i) => i >= Expected.Length || Expected[i] != line)];
        Assert.True(differ.Count == 0 && lines.Count == Expected.Length, $"{differ.Count} of {lines.Count} lines differ; the counts now:\n{string.Join('\n', lines)}");
    }

    [Fact]
    public async Task AtFourLanesTheWorkStaysWithinItsBounds()
    {
        foreach ((string name, Func<VortexFile, Task<(long Result, AggregationPlan Plan)>> run, Func<Task<string>> path) in Queries())
        {
            await using VortexSession one = VortexSession.Create(options => options.MaxDegreeOfParallelism = 1);
            await using VortexFile alone = await one.OpenAsync(await path(), cancellationToken: Ct);
            (long result, AggregationPlan plan) = await run(alone);
            Counts single = Counts.Of(plan);
            Counts lone = await LoneOfFourAsync(run, await path());

            await using VortexSession four = VortexSession.Create(options => options.MaxDegreeOfParallelism = 4);
            await using VortexFile file = await four.OpenAsync(await path(), cancellationToken: Ct);
            (long fourResult, AggregationPlan fourPlan) = await run(file);
            Counts counts = Counts.Of(fourPlan);
            string line = Line(name, fourResult, fourPlan);

            // The same answer, every row folded once, by four lanes at most; each lane's table takes at most
            // the arrays the one lane's took, and four more for each part the lanes cut their groups into; it
            // copies at most what a lane of four that meets every row does, its tables sized for a quarter of
            // them; the merge puts no more groups into a table than the lanes hold.
            Assert.True(fourResult == result, line);
            Assert.True(counts.Rows == single.Rows, line);
            Assert.True(counts.Lanes is >= 1 and <= 4 || (counts.Lanes == 0 && single.Lanes == 0), line);
            Assert.True(counts.Arrays <= (counts.Lanes * single.Arrays) + (4 * counts.Parts) + 64, line);
            Assert.True(counts.Copied <= counts.Lanes * Math.Max(lone.Copied, 1L << 20), line);
            Assert.True(counts.MergeEntries <= counts.LaneGroups, line);
        }
    }

    /// <summary>What a query's run counts when one lane of four meets every row, the others held by other work.</summary>
    private static async Task<Counts> LoneOfFourAsync(Func<VortexFile, Task<(long Result, AggregationPlan Plan)>> run, string path)
    {
        await using VortexSession session = VortexSession.Create(options => options.MaxDegreeOfParallelism = 4);
        await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
        List<long> held = [];
        try
        {
            while (held.Count < 3 && session.Lanes.TryEnter(out long entered))
            {
                held.Add(entered);
            }

            (_, AggregationPlan plan) = await run(file);
            return Counts.Of(plan);
        }
        finally
        {
            foreach (long entered in held)
            {
                session.Lanes.Exit(entered);
            }
        }
    }

    /// <summary>The queries, each with the file it reads.</summary>
    private static IEnumerable<(string Name, Func<VortexFile, Task<(long Result, AggregationPlan Plan)>> Run, Func<Task<string>> Path)> Queries()
    {
        yield return ("count and sum by 10^3 values", file => TotalAsync(file, s => s.K3), SpreadAsync);
        yield return ("count and sum by 10^5 values", file => TotalAsync(file, s => s.K5), SpreadAsync);
        yield return ("count and sum by 10^6 values", file => TotalAsync(file, s => s.K6), SpreadAsync);
        yield return ("count and sum by an ordered key", file => TotalAsync(file, s => s.Ordered), SpreadAsync);
        yield return ("count and sum by a strided long", StridedAsync, SpreadAsync);
        yield return ("distinct count by 10^5 values", DistinctByKeyAsync, SpreadAsync);
        yield return ("distinct values of 10^6", DistinctAsync, SpreadAsync);
        yield return ("count by a text", UrlsAsync, PagesAsync);
        yield return ("count by a text and an int", UrlSmallsAsync, PagesAsync);
        yield return ("count by a name, each once then all again", NamesAsync, NamesTwiceAsync);
        yield return ("least and greatest text by 10^3 values", TextExtremesAsync, PagesAsync);
        yield return ("distinct users by day", UsersByDayAsync, VisitsAsync);
    }

    private static async Task<(long, AggregationPlan)> TotalAsync(VortexFile file, Func<Probe<Spread>, Sym<int>> key)
    {
        Vorticity.Aggregation query = file.Scan<Spread>().GroupBy(key).Select(g => (g.Key, g.Count(), g.Sum(s => s.Value)));
        long rows = 0;
        await foreach (KeyTotal total in query.As<KeyTotal>().ToRecordsAsync(Ct))
        {
            rows += total.Count + total.Total;
        }

        return (rows, query.Plan);
    }

    private static async Task<(long, AggregationPlan)> StridedAsync(VortexFile file)
    {
        Vorticity.Aggregation query = file.Scan<Spread>().GroupBy(s => s.Strided).Select(g => (g.Key, g.Count(), g.Sum(s => s.Value)));
        long rows = 0;
        await foreach (LongTotal total in query.As<LongTotal>().ToRecordsAsync(Ct))
        {
            rows += total.Count + total.Total;
        }

        return (rows, query.Plan);
    }

    private static async Task<(long, AggregationPlan)> DistinctByKeyAsync(VortexFile file)
    {
        Vorticity.Aggregation query = file.Scan<Spread>().GroupBy(s => s.K5).Select(g => (g.Key, g.CountDistinct(s => s.Value)));
        long values = 0;
        await foreach (KeyCount count in query.As<KeyCount>().ToRecordsAsync(Ct))
        {
            values += count.Count;
        }

        return (values, query.Plan);
    }

    private static async Task<(long, AggregationPlan)> DistinctAsync(VortexFile file)
    {
        Aggregation<int> distinct = file.Scan<Spread>().Select(s => s.K6).Distinct();
        long values = 0;
        await foreach (int value in distinct.WithCancellation(Ct))
        {
            values += value;
        }

        return (values, ((DistinctQuery)distinct.Query).Plan);
    }

    private static async Task<(long, AggregationPlan)> UrlsAsync(VortexFile file)
    {
        Vorticity.Aggregation query = file.Scan<Page>().GroupBy(p => p.Url).Select(g => (g.Key, g.Count()));
        long rows = 0;
        await foreach (TextCount count in query.As<TextCount>().ToRecordsAsync(Ct))
        {
            rows += count.Count;
        }

        return (rows, query.Plan);
    }

    private static async Task<(long, AggregationPlan)> NamesAsync(VortexFile file)
    {
        Vorticity.Aggregation query = file.Scan<Named>().GroupBy(n => n.Name).Select(g => (g.Key, g.Count()));
        long rows = 0;
        await foreach (TextCount count in query.As<TextCount>().ToRecordsAsync(Ct))
        {
            rows += count.Count;
        }

        return (rows, query.Plan);
    }

    private static async Task<(long, AggregationPlan)> UrlSmallsAsync(VortexFile file)
    {
        Vorticity.Aggregation query = file.Scan<Page>().GroupBy(p => (p.Url, p.Small)).Select(g => (g.Key.Item1, g.Key.Item2, g.Count()));
        long rows = 0;
        await foreach (TextSmallCount count in query.As<TextSmallCount>().ToRecordsAsync(Ct))
        {
            rows += count.Count;
        }

        return (rows, query.Plan);
    }

    private static async Task<(long, AggregationPlan)> TextExtremesAsync(VortexFile file)
    {
        Vorticity.Aggregation query = file.Scan<Page>().GroupBy(p => p.Key).Select(g => (g.Key, g.Min(p => p.Url), g.Max(p => p.Url)));
        long length = 0;
        await foreach (KeyTexts texts in query.As<KeyTexts>().ToRecordsAsync(Ct))
        {
            length += (texts.Least?.Length ?? 0) + (texts.Greatest?.Length ?? 0);
        }

        return (length, query.Plan);
    }

    private static async Task<(long, AggregationPlan)> UsersByDayAsync(VortexFile file)
    {
        Vorticity.Aggregation query = file.Scan<Visit>().GroupBy(v => v.Day).Select(g => (g.Key, g.CountDistinct(v => v.User)));
        long users = 0;
        await foreach (KeyCount count in query.As<KeyCount>().ToRecordsAsync(Ct))
        {
            users += count.Count;
        }

        return (users, query.Plan);
    }

    /// <summary>A query's counts on a line: what it gave, then what its run did.</summary>
    private static string Line(string name, long result, AggregationPlan plan)
    {
        Counts counts = Counts.Of(plan);
        (long range, long code, long hashed) = plan.LastKeyBlocks;
        StringBuilder line = new StringBuilder();
        line.Append(CultureInfo.InvariantCulture, $"{name}: result {result}, rows {counts.Rows}, lanes {counts.Lanes}, lane groups {counts.LaneGroups}, ");
        line.Append(CultureInfo.InvariantCulture, $"arrays {counts.Arrays} of {counts.ArrayBytes} B, copied {counts.Copied} B, blocks {range}/{code}/{hashed}, ");
        line.Append(CultureInfo.InvariantCulture, $"merge {plan.LastRun?.MergeParts} parts {counts.MergeEntries} entries");
        line.Append(CultureInfo.InvariantCulture, $", peak {plan.LastPeakBytes} B");
        return line.ToString();
    }

    /// <summary>A run's counts summed over its lanes.</summary>
    private readonly record struct Counts(long Rows, int Lanes, long LaneGroups, long Arrays, long ArrayBytes, long Copied, long MergeEntries, long Parts)
    {
        internal static Counts Of(AggregationPlan plan)
        {
            if (plan.LastRun is not { } run)
            {
                return default;
            }

            (long rows, long groups, long arrays, long bytes, long copied) = (0, 0, 0, 0, 0);
            foreach (AggregationRun.Lane lane in run.Lanes)
            {
                rows += lane.Rows;
                groups += lane.Groups;
                arrays += lane.Arrays;
                bytes += lane.ArrayBytes;
                copied += lane.CopiedBytes;
            }

            return new Counts(rows, run.Lanes.Length, groups, arrays, bytes, copied, run.MergeEntries, run.MergeParts);
        }
    }

    /// <summary>
    /// Keys of 10³, 10⁵ and 10⁶ values in no order, a key in the order of the rows four rows a value, a
    /// long at a stride of 2^22 over 10⁶ values, and a value: the bench's spread files, cut short.
    /// </summary>
    private static Task<string> SpreadAsync() => SharedFiles.GetAsync($"{nameof(WorkCounterTests)}-spread-{SpreadRows}", path => WriteAsync(path, SpreadRows, row =>
    {
        ulong a = Mix((ulong)row);
        ulong b = Mix(a);
        return new Spread((int)(a % 1_000), (int)((a >> 32) % 100_000), (int)(b % 1_000_000), row / 4, (long)((b >> 32) % 1_000_000) << 22, (long)(Mix(b) % 10_000));
    }));

    /// <summary>A text of about thirty bytes among fifty thousand, a small integer, and a key of 10³ values: the bench's pages, cut short.</summary>
    private static Task<string> PagesAsync() => SharedFiles.GetAsync($"{nameof(WorkCounterTests)}-pages-{PageRows}", path => WriteAsync(path, PageRows, row =>
    {
        ulong a = Mix((ulong)row);
        return new Page(string.Create(CultureInfo.InvariantCulture, $"https://example.org/p/{a % 50_000:D6}"), (int)((a >> 20) % 100), (int)((a >> 40) % 1_000));
    }));

    /// <summary>
    /// 10⁵ names of eleven bytes, each once in a scattered order, then all again in the same order: the
    /// bench's names, cut short. The first rows are all new, as a key whose every row is new.
    /// </summary>
    private static Task<string> NamesTwiceAsync() => SharedFiles.GetAsync($"{nameof(WorkCounterTests)}-names-{NameRows}", path => WriteAsync(path, NameRows, row =>
        new Named(string.Create(CultureInfo.InvariantCulture, $"user-{(long)row * 7_919 % (NameRows / 2):D6}"))));

    /// <summary>A hundred days in order, a user among a million drawn for each visit: the bench's visits, cut short.</summary>
    private static Task<string> VisitsAsync() => SharedFiles.GetAsync($"{nameof(WorkCounterTests)}-visits-{VisitRows}", path => WriteAsync(path, VisitRows, row =>
        new Visit((int)((long)row * 100 / VisitRows), (int)(Mix((ulong)row) % 1_000_000))));

    private static async Task WriteAsync<T>(string path, int rows, Func<int, T> make)
        where T : IVortexRecord<T>
    {
        T[] data = new T[rows];
        for (int row = 0; row < rows; row++)
        {
            data[row] = make(row);
        }

        await using VortexFileWriter writer = VortexSession.Default.CreateWriter<T>(path);
        await writer.WriteAsync<T>(data, Ct);
        await writer.CompleteAsync(Ct);
    }

    private static ulong Mix(ulong x)
    {
        x += 0x9E37_79B9_7F4A_7C15UL;
        x = (x ^ (x >> 30)) * 0xBF58_476D_1CE4_E5B9UL;
        x = (x ^ (x >> 27)) * 0x94D0_49BB_1331_11EBUL;
        return x ^ (x >> 31);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [VortexRecord]
    public partial record struct Spread(int K3, int K5, int K6, int Ordered, long Strided, long Value);

    [VortexRecord]
    public partial record struct Page(string Url, int Small, int Key);

    [VortexRecord]
    public partial record struct Visit(int Day, int User);

    [VortexRecord]
    public partial record struct Named(string Name);

    [VortexRecord]
    public partial record struct KeyTotal(int Key, long Count, long Total);

    [VortexRecord]
    public partial record struct LongTotal(long Key, long Count, long Total);

    [VortexRecord]
    public partial record struct KeyCount(int Key, long Count);

    [VortexRecord]
    public partial record struct TextCount(string Url, long Count);

    [VortexRecord]
    public partial record struct TextSmallCount(string Url, int Small, long Count);

    [VortexRecord]
    public partial record struct KeyTexts(int Key, string? Least, string? Greatest);
}
