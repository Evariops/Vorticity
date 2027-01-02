// The counts of a table of many number columns: those of a column carry the first of them alone, or a wide table's counts would
// take the square of its columns, and a question of another reads the rows.
//
// THE ORACLE: the rows, added up here.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Dataset;
using Vorticity.Indexes;
using Vorticity.Writing;
using Xunit;

namespace Vorticity.Tests.Dataset;

public sealed partial class WideTableCountsTests
{
    private const int Rows = 60_000;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [VortexRecord]
    public readonly partial record struct Wide(
        int Day, string Key, string Route,
        long N0, long N1, long N2, long N3, long N4, long N5, long N6, long N7, long N8, long N9, long N10, long N11, long N12, long N13, long N14,
        long N15, long N16, long N17, long N18, long N19, long N20, long N21, long N22, long N23, long N24, long N25, long N26, long N27, long N28,
        long N29, long N30, long N31, long N32, long N33, long N34, long N35, long N36, long N37, long N38, long N39, long N40, long N41, long N42,
        long N43, long N44, long N45, long N46, long N47, long N48, long N49, long N50, long N51, long N52, long N53, long N54, long N55, long N56,
        long N57, long N58, long N59, long N60, long N61, long N62, long N63, long N64, long N65, long N66, long N67, long N68, long N69);

    [VortexRecord]
    public readonly partial record struct Sums(string Key, long Count, long First, long Last);

    // More values than a number column counted as a column of its own has.
    private static long N(int row, int column) => (row * (column + 3L)) % 10_007;

    private static Wide Made(int row) => new Wide(
        row % 2, $"key-{row % 5}", $"/route/{row % 97}",
        N(row, 0), N(row, 1), N(row, 2), N(row, 3), N(row, 4), N(row, 5), N(row, 6), N(row, 7), N(row, 8), N(row, 9), N(row, 10), N(row, 11), N(row,
        12), N(row, 13), N(row, 14), N(row, 15), N(row, 16), N(row, 17), N(row, 18), N(row, 19), N(row, 20), N(row, 21), N(row, 22), N(row, 23),
        N(row, 24), N(row, 25), N(row, 26), N(row, 27), N(row, 28), N(row, 29), N(row, 30), N(row, 31), N(row, 32), N(row, 33), N(row, 34), N(row,
        35), N(row, 36), N(row, 37), N(row, 38), N(row, 39), N(row, 40), N(row, 41), N(row, 42), N(row, 43), N(row, 44), N(row, 45), N(row, 46),
        N(row, 47), N(row, 48), N(row, 49), N(row, 50), N(row, 51), N(row, 52), N(row, 53), N(row, 54), N(row, 55), N(row, 56), N(row, 57), N(row,
        58), N(row, 59), N(row, 60), N(row, 61), N(row, 62), N(row, 63), N(row, 64), N(row, 65), N(row, 66), N(row, 67), N(row, 68), N(row, 69));

    [Fact]
    public async Task AColumnCarriesTheFirstNumbersAndTheOthersAreReadOfTheRows()
    {
        Assert.True(70 > CountsPlan.MostCarried, "The table has no number past those carried.");
        Wide[] rows = [.. Enumerable.Range(0, Rows).Select(Made)];
        await using MemoryObjectStore store = new MemoryObjectStore();
        await using VortexDataset dataset = await WriteAsync(store, rows);
        int counted = 0;
        await foreach (PositionedObject held in dataset.ScanBuilder().ObjectsAsync(Ct))
        {
            (ColumnCounts? counts, _) = await dataset.ReadCountsAsync(held.Entry, 1, sketches: false, Ct);
            if (counts is not null)
            {
                // The day is the first of them, and of so few values that it is counted as a column instead.
                Assert.Equal(Enumerable.Range(3, CountsPlan.MostCarried - 1), counts.MeasureFields);
                counted++;
            }
        }

        Assert.True(counted > 0, "No object kept the counts of its keys.");
        List<Sums> sums = await dataset.Scan<Wide>().GroupBy(static w => w.Key)
            .Select(static g => (g.Key, g.Count(), g.Sum(static w => w.N0), g.Sum(static w => w.N69))).As<Sums>().ToRecordsAsync(Ct).ToListAsync(Ct);
        Assert.Equal(
            rows.GroupBy(static w => w.Key).Select(static g => new Sums(g.Key, g.Count(), g.Sum(static w => w.N0), g.Sum(static w => w.N69))).OrderBy(static s => s.Key, StringComparer.Ordinal),
            sums.OrderBy(static s => s.Key, StringComparer.Ordinal));
    }

    /// <summary>
    /// The sketches of a column of five values take a third of a mebibyte an object, and those of one of ninety-seven six, past a
    /// quarter of the object's data: the first keeps them, the second its counts alone, and a quantile by either is that of the rows.
    /// </summary>
    [Fact]
    public async Task TheSketchesOfAnObjectTakeAShareOfItsData()
    {
        Wide[] rows = [.. Enumerable.Range(0, Rows).Select(Made)];
        await using MemoryObjectStore store = new MemoryObjectStore();
        await using VortexDataset dataset = await WriteAsync(store, rows);
        int seen = 0;
        await foreach (PositionedObject held in dataset.ScanBuilder().ObjectsAsync(Ct))
        {
            (ColumnCounts? keys, ColumnSketches? keySketches) = await dataset.ReadCountsAsync(held.Entry, 1, sketches: true, Ct);
            (ColumnCounts? routes, ColumnSketches? routeSketches) = await dataset.ReadCountsAsync(held.Entry, 2, sketches: true, Ct);
            Assert.NotNull(keys);
            Assert.NotNull(routes);
            Assert.NotNull(keySketches);
            Assert.Null(routeSketches);
            seen++;
        }

        Assert.True(seen > 0, "The dataset holds no object.");
        List<Medians> medians = await dataset.Scan<Wide>().GroupBy(static w => w.Route)
            .Select(static g => (g.Key, g.Quantile(static w => w.N0, 0.5))).As<Medians>().ToRecordsAsync(Ct).ToListAsync(Ct);
        Assert.Equal(97, medians.Count);
        foreach (Medians median in medians)
        {
            long[] values = [.. rows.Where(w => w.Route == median.Route).Select(static w => w.N0).Order()];
            Assert.InRange(median.Median!.Value, (values[(values.Length / 2) - 2] * 0.98) - 1, (values[(values.Length / 2) + 1] * 1.02) + 1);
        }
    }

    /// <summary>
    /// A consolidation whose budget is under what a block of its rows weighs holds few copies of them, and nothing idle, and writes
    /// the rows it read: its writer kept each block's copies, one it put in order beside the one it copied, and the blocks of the
    /// arenas it had emptied.
    /// </summary>
    [Fact]
    public async Task AConsolidationShortOfRoomHoldsFewCopiesOfItsRows()
    {
        Wide[] rows = [.. Enumerable.Range(0, Rows).Select(Made)];
        await using MemoryObjectStore store = new MemoryObjectStore();
        QueryMemoryBudget jobs = Budgets.Of(QueryMemoryBudget.LeastBytes);
        await using VortexSession session = VortexSession.Create(options =>
        {
            options.JobMemoryBudget = jobs;
            options.MaxDegreeOfParallelism = 4;
        });
        List<CompactionResult> consolidated = [];
        await using VortexDataset dataset = await WriteAsync(store, rows, session, parts: 8, consolidated);

        // Row by row: a list of them all is one array, which a 32-bit process does not always have the room for.
        Dictionary<Wide, int> left = [];
        foreach (Wide row in rows)
        {
            left[row] = left.GetValueOrDefault(row) + 1;
        }

        int read = 0;
        await foreach (Wide row in dataset.Scan<Wide>().ToRecordsAsync(Ct))
        {
            Assert.True(left.TryGetValue(row, out int times) && times > 0, "A row was read that was not written, or once more than it was.");
            left[row] = times - 1;
            read++;
        }

        Assert.Equal(rows.Length, read);

        // 43 MB, and 70 before: a block of 8 192 of the rows weighs 5, its columns' states and its inputs the rest.
        long most = consolidated.Max(static made => made.MemoryReserved);
        Assert.True(most <= 56_000_000, $"A consolidation held {most:N0} bytes at once.");
    }

    /// <summary>
    /// A consolidation of texts of two thousand values beside numbers, whose counts alone weigh more than its budget: it keeps to
    /// it, and ends where another work holds half of it; and the questions of the columns that kept no counts read the rows.
    /// </summary>
    [Theory]
    [InlineData(24, 0)]
    [InlineData(24, 12)]
    [InlineData(48, 24)]
    public async Task AConsolidationOfManyCountedValuesKeepsToItsBudget(int mebibytes, int held)
    {
        long budget = (long)mebibytes << 20;
        Counted[] rows = [.. Enumerable.Range(0, Rows).Select(CountedOf)];
        QueryMemoryBudget jobs = Budgets.Of(budget);
        await using MemoryObjectStore store = new MemoryObjectStore();
        await using VortexSession session = VortexSession.Create(options =>
        {
            options.JobMemoryBudget = jobs;
            options.MaxDegreeOfParallelism = 4;
        });
        await using VortexDataset dataset = await VortexDataset.CreateAsync(store, Counted.Schema, new DatasetOptions
        {
            Layout = new DatasetLayout { Partition = LayoutValue.Column(nameof(Counted.Day)), SortKey = [LayoutValue.Column(nameof(Counted.Key))] },
            Session = session,
            ContentsObjectBytes = 0,
            SheetObjectBytes = 0,
        }, Ct);
        const int Parts = 4;
        for (int part = 0; part < Parts; part++)
        {
            await using ObjectDraft draft = dataset.StartObject();
            await draft.Writer.WriteAsync<Counted>(rows.AsSpan(part * Rows / Parts, Rows / Parts), Ct);
            await dataset.AppendAsync(draft, Ct);
        }

        // A consolidation that waits for memory nobody gives back waits for good.
        using IDisposable other = Budgets.Press(jobs, (long)held << 20);
        IReadOnlyList<CompactionResult> made = await dataset.ConsolidateAsync(Ct).AsTask().WaitAsync(TimeSpan.FromMinutes(1), Ct);
        long most = made.Max(static one => one.MemoryReserved);

        // 36 MB under 24 MiB before, and more that nobody counted.
        Assert.True(most <= budget + (budget / 10), $"A consolidation held {most:N0} bytes at once.");

        List<Totals> totals = await dataset.Scan<Counted>().GroupBy(static r => r.T7)
            .Select(static g => (g.Key, g.Count(), g.Sum(static r => r.N19))).As<Totals>().ToRecordsAsync(Ct).ToListAsync(Ct);
        Assert.Equal(
            rows.GroupBy(static r => r.T7).Select(static g => new Totals(g.Key, g.Count(), g.Sum(static r => r.N19))).OrderBy(static s => s.Text, StringComparer.Ordinal),
            totals.OrderBy(static s => s.Text, StringComparer.Ordinal));
    }

    private static Counted CountedOf(int row) => new Counted(
        row % 2, N(row, 1), T(row, 0), T(row, 1), T(row, 2), T(row, 3), T(row, 4), T(row, 5), T(row, 6), T(row, 7),
        N(row, 0), N(row, 1), N(row, 2), N(row, 3), N(row, 4), N(row, 5), N(row, 6), N(row, 7), N(row, 8), N(row, 9),
        N(row, 10), N(row, 11), N(row, 12), N(row, 13), N(row, 14), N(row, 15), N(row, 16), N(row, 17), N(row, 18), N(row, 19));

    private static string T(int row, int column) => $"value {(row * (column + 7L)) % 1_999:D5}";

    [VortexRecord]
    public readonly partial record struct Counted(
        int Day, long Key, string T0, string T1, string T2, string T3, string T4, string T5, string T6, string T7,
        long N0, long N1, long N2, long N3, long N4, long N5, long N6, long N7, long N8, long N9,
        long N10, long N11, long N12, long N13, long N14, long N15, long N16, long N17, long N18, long N19);

    [VortexRecord]
    public readonly partial record struct Totals(string Text, long Count, long Sum);

    [VortexRecord]
    public readonly partial record struct Medians(string Route, double? Median);

    /// <summary>A dataset of <paramref name="rows"/> by day, appended in <paramref name="parts"/>, in the objects a merge writes, which keep their counts.</summary>
    private static async Task<VortexDataset> WriteAsync(MemoryObjectStore store, Wide[] rows, VortexSession? session = null, int parts = 2, List<CompactionResult>? consolidated = null)
    {
        VortexDataset dataset = await VortexDataset.CreateAsync(store, Wide.Schema, new DatasetOptions
        {
            Layout = new DatasetLayout { Partition = LayoutValue.Column(nameof(Wide.Day)), SortKey = [LayoutValue.Column(nameof(Wide.Key))] },
            Session = session ?? VortexSession.Default,
            ContentsObjectBytes = 0,
            SheetObjectBytes = 0,
        }, Ct);
        for (int part = 0; part < parts; part++)
        {
            await using ObjectDraft draft = dataset.StartObject();
            await draft.Writer.WriteAsync<Wide>(rows.AsSpan(part * Rows / parts, Rows / parts), Ct);
            await dataset.AppendAsync(draft, Ct);
        }

        IReadOnlyList<CompactionResult> made = await dataset.ConsolidateAsync(Ct);
        Assert.NotEmpty(made);
        consolidated?.AddRange(made);
        return dataset;
    }
}
