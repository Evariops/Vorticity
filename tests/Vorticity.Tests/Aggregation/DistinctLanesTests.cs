using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Aggregating;
using Vorticity.Parquet;
using Xunit;

namespace Vorticity.Tests.Aggregation;

/// <summary>
/// A <c>Distinct</c> whose rows are met on several lanes, each with an index of its own (<see cref="DistinctLanes"/>): the
/// values, their order and the window over them those of the rows read in order on one thread, whatever the degree, the key
/// and the file; the lanes taken only where they spare the reader its rows; every reservation and every file given back.
/// </summary>
public sealed partial class DistinctLanesTests
{
    private const int Count = 120_000;

    // The rows from which lanes are asked for here: the first 2 500 rows say whether they are.
    private const int LanesFrom = 20_000;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [VortexRecord]
    public partial record struct Row(string? City, long? Sparse, string Url, int Small, int? Late, decimal Amount, long Wide, bool Flag, long Key, string Name, string LateName, long Id);

    [VortexRecord]
    public partial record struct CitySmall(string? City, int Small);

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(4, false)]
    [InlineData(9, false)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(4, true)]
    public async Task TheValuesComeInTheOrderOfTheirRowsWhateverTheDegree(int degree, bool parquet)
    {
        Row[] rows = Rows();
        await using Files files = await Files.WriteAsync(rows, parquet, degree);
        Func<Scan<Row>> scan = files.Scan;
        bool lanes = degree > 1;
        await SameAsync(rows.Select(r => r.City), scan().Select(r => r.City).Distinct(), lanes);
        await SameAsync(rows.Select(r => r.Sparse), scan().Select(r => r.Sparse).Distinct(), lanes);
        await SameAsync(rows.Select(r => r.Url), scan().Select(r => r.Url).Distinct(), lanes);
        await SameAsync(rows.Select(r => r.Small), scan().Select(r => r.Small).Distinct(), lanes);
        await SameAsync(rows.Select(r => r.Amount), scan().Select(r => r.Amount).Distinct(), lanes);
        await SameAsync(rows.Select(r => r.Wide), scan().Select(r => r.Wide).Distinct(), lanes);
        await SameAsync(rows.Select(r => r.Flag), scan().Select(r => r.Flag).Distinct(), lanes);

        // A column whose first rows hold few values and whose last hold a new one each: the order holds all the same.
        await SameAsync(rows.Select(r => r.Late), scan().Select(r => r.Late).Distinct(), lanes);

        // The rows a filter keeps, and a value no kept row holds left out.
        await SameAsync(rows.Where(r => r.Small != 3 && r.Id % 2 == 0).Select(r => r.City), scan().Where(r => r.Small != 3 && r.Flag == false).Select(r => r.City).Distinct(), lanes);
        await SameAsync(rows.Where(r => r.Small == 3).Select(r => r.Sparse), scan().Where(r => r.Small == 3).Select(r => r.Sparse).Distinct(), lanes);

        Scan<CitySmall> pairs = scan().Select(r => (r.City, r.Small)).Distinct().As<CitySmall>();
        List<CitySmall> read = [];
        await foreach (CitySmall pair in pairs.ToRecordsAsync(Ct))
        {
            read.Add(pair);
        }

        Assert.Equal(rows.Select(r => new CitySmall(r.City, r.Small)).Distinct(), read);
    }

    [Theory]
    [InlineData(0, 10)]
    [InlineData(1_000, 5_000)]
    [InlineData(2_999, 1)]
    [InlineData(2_990, 100)]
    [InlineData(5_000, 10)]
    public async Task AWindowTakesTheValuesItsPlaceHolds(int skip, int take)
    {
        Row[] rows = Rows();
        await using Files files = await Files.WriteAsync(rows, parquet: false, degree: 4);
        List<string> urls = [.. rows.Select(r => r.Url).Distinct()];
        Aggregation<string> window = files.Scan().Select(r => r.Url).Distinct().Skip(skip).Take(take);
        ((DistinctQuery)window.Query).Plan.DistinctLanesFrom = LanesFrom;
        Assert.Equal(urls.Skip(skip).Take(take), await window.ToListAsync(Ct));

        Aggregation<string> tail = files.Scan().Select(r => r.Url).Distinct().Skip(skip);
        ((DistinctQuery)tail.Query).Plan.DistinctLanesFrom = LanesFrom;
        Assert.Equal(urls.Skip(skip), await tail.ToListAsync(Ct));
    }

    /// <summary>
    /// Rows that start past the file's first, asked for or left by a filter whose first zones hold none: the filter is judged
    /// by the first rows read, not by those before them, and the lanes are taken as over a whole file.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RowsThatStartPastTheFirstTakeTheLanes(bool parquet)
    {
        Row[] rows = Rows();
        await using Files files = await Files.WriteAsync(rows, parquet, degree: 4);
        await SameAsync(rows[40_000..].Select(r => r.City), files.Scan().Rows(new RowRange(40_000, Count)).Select(r => r.City).Distinct(), lanes: true);
        await SameAsync(rows[90_001..].Select(r => r.City), files.Scan().Rows(new RowRange(90_001, Count)).Select(r => r.City).Distinct(), lanes: true);

        // The row groups a Parquet file leaves out are rows of its first range, which show nothing: the reader's thread reads on.
        await SameAsync(rows[50_000..].Select(r => r.City), files.Scan().Where(r => r.Id >= 50_000).Select(r => r.City).Distinct(), lanes: !parquet);
        await SameAsync(rows[50_000..90_000].Select(r => r.City), files.Scan().Where(r => r.Id >= 50_000 && r.Id < 90_000).Select(r => r.City).Distinct(), lanes: !parquet);

        // No row left, and too few: read by the reader's thread.
        await SameAsync([], files.Scan().Where(r => r.Id >= Count).Select(r => r.City).Distinct(), lanes: false);
        await SameAsync(rows[(Count - 3_000)..].Select(r => r.City), files.Scan().Where(r => r.Id >= Count - 3_000).Select(r => r.City).Distinct(), lanes: false);
    }

    /// <summary>A new value a row spares the reader nothing: read on its thread, or by the core when the key is one it takes.</summary>
    [Fact]
    public async Task AColumnOfNewValuesTakesNoLanes()
    {
        Row[] rows = Rows();
        await using Files files = await Files.WriteAsync(rows, parquet: false, degree: 4);
        await SameAsync(rows.Select(r => r.Name), files.Scan().Select(r => r.Name).Distinct(), lanes: false);
        Aggregation<long> keys = files.Scan().Select(r => r.Key).Distinct();
        DistinctQuery query = (DistinctQuery)keys.Query;
        query.Plan.DistinctLanesFrom = LanesFrom;
        List<long> read = await keys.ToListAsync(Ct);
        Assert.Equal(0, query.LastLanes);
        Assert.NotNull(query.LastCore);
        Assert.Equal(rows.Length, read.Count);
        Assert.True(rows.Select(r => r.Key).ToHashSet().SetEquals(read));
    }

    /// <summary>Under budgets from what the values take down to what one lane does: the same values, and nothing held at the end.</summary>
    [Theory]
    [InlineData(1L << 20)]
    [InlineData(3L << 20)]
    [InlineData(6L << 20)]
    [InlineData(12L << 20)]
    [InlineData(24L << 20)]
    [InlineData(1L << 30)]
    public async Task ABudgetTheLanesPassLeavesTheRowsToTheReader(long bytes)
    {
        Row[] rows = Rows();
        string scratch = TestScratch.Create("vorticity-distinct-lanes-");
        QueryMemoryBudget budget = new QueryMemoryBudget(bytes);
        try
        {
            await using Files files = await Files.WriteAsync(rows, parquet: false, degree: 4, budget, scratch);
            Aggregation<string> urls = files.Scan().With(new ScanOptions { BatchRows = 1_024 }).Select(r => r.Url).Distinct();
            ((DistinctQuery)urls.Query).Plan.DistinctLanesFrom = LanesFrom;
            List<string> read = await urls.ToListAsync(Ct);
            Assert.Equal(rows.Select(r => r.Url).Distinct().Count(), read.Count);
            Assert.True(rows.Select(r => r.Url).ToHashSet().SetEquals(read));

            Aggregation<int?> late = files.Scan().With(new ScanOptions { BatchRows = 1_024 }).Select(r => r.Late).Distinct();
            ((DistinctQuery)late.Query).Plan.DistinctLanesFrom = LanesFrom;
            List<int?> lates = await late.ToListAsync(Ct);
            Assert.Equal(rows.Select(r => r.Late).Distinct().Count(), lates.Count);
            Assert.True(rows.Select(r => r.Late).ToHashSet().SetEquals(lates));
            Assert.Equal(0, budget.ReservedBytes);
            Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }
    }

    /// <summary>
    /// First rows of a few short values, then 40 000 long ones, more than the budget holds: the lanes the first rows call for
    /// are let go once the values pass it, and the reader's thread reads the rest, its index going to the scratch.
    /// </summary>
    [Theory]
    [InlineData(4L << 20)]
    [InlineData(6L << 20)]
    public async Task LanesTheBudgetEndsLeaveTheRestToTheReader(long bytes)
    {
        Row[] rows = Rows();
        string scratch = TestScratch.Create("vorticity-distinct-lanes-");
        QueryMemoryBudget budget = new QueryMemoryBudget(bytes);
        try
        {
            await using Files files = await Files.WriteAsync(rows, parquet: false, degree: 4, budget, scratch);
            Aggregation<string> names = files.Scan().With(new ScanOptions { BatchRows = 1_024 }).Select(r => r.LateName).Distinct();
            DistinctQuery query = (DistinctQuery)names.Query;
            query.Plan.DistinctLanesFrom = LanesFrom;
            AggregationPartition[] watched = [];
            query.Plan.Watch = partitions => watched = partitions;
            List<string> read = await names.ToListAsync(Ct);
            Assert.True(query.LastLanes > 1, "no lanes taken");
            Assert.True(Assert.Single(watched).Evicted, "nothing spilled");
            Assert.Equal(rows.Select(r => r.LateName).Distinct().Count(), read.Count);
            Assert.True(rows.Select(r => r.LateName).ToHashSet().SetEquals(read));
            Assert.Equal(0, budget.ReservedBytes);
            Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2_000)]
    public async Task AReaderThatStopsStopsTheLanes(int after)
    {
        QueryMemoryBudget budget = new QueryMemoryBudget(1L << 30);
        await using Files files = await Files.WriteAsync(Rows(), parquet: false, degree: 4, budget);
        Aggregation<string> urls = files.Scan().Select(r => r.Url).Distinct();
        ((DistinctQuery)urls.Query).Plan.DistinctLanesFrom = LanesFrom;
        int read = 0;
        await foreach (string _ in urls.WithCancellation(Ct))
        {
            if (++read == after)
            {
                break;
            }
        }

        Assert.Equal(0, budget.ReservedBytes);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(100)]
    [InlineData(10_000)]
    [InlineData(200_000)]
    public void TheValuesOfAColumnAreJudgedFromItsFirstRows(int values)
    {
        const int Read = 65_536;
        Random random = new Random(values);
        HashSet<int> met = [];
        for (int row = 0; row < Read; row++)
        {
            met.Add(random.Next(values));
        }

        double judged = DistinctLanes.Values(Read, met.Count);
        Assert.InRange(judged, values * 0.95, (values * 1.05) + 1);
        Assert.Equal(double.PositiveInfinity, DistinctLanes.RowsBefore(judged, (2 * values) + 2));
        if (values > 100)
        {
            Assert.InRange(DistinctLanes.RowsBefore(judged, met.Count), Read * 0.95, Read * 1.05);
        }

        Assert.True(DistinctLanes.Values(Read, Read) > 1e15);
    }

    private static async Task SameAsync<T>(IEnumerable<T> expected, Aggregation<T> values, bool lanes)
    {
        DistinctQuery query = (DistinctQuery)values.Query;
        query.Plan.DistinctLanesFrom = LanesFrom;
        Assert.Equal(expected.Distinct(), await values.ToListAsync(Ct));
        Assert.Equal(lanes, query.LastLanes > 1);
    }

    /// <summary>
    /// Rows in no order of any column but the last: 40 cities at a time, one of them null, ten new ones every 30 000 rows; as
    /// many numbers far apart; 3 000 addresses of 30 to 45 bytes; seven small
    /// numbers; a number of ten over the first two thirds, then a new one a row; 900 amounts; 1 500 wide numbers no bounds
    /// keep in pages; a number and a name no two rows share; a name of ten over the first two thirds, then one of 200 bytes a row.
    /// </summary>
    private static Row[] Rows()
    {
        Random random = new Random(7);
        Row[] rows = new Row[Count];
        for (int row = 0; row < rows.Length; row++)
        {
            int city = random.Next(40);
            int url = random.Next(3_000);
            rows[row] = new Row(
                city == 0 ? null : $"City {city + (row / 30_000 * 10)}",
                city == 1 ? null : (city + (row / 50_000)) * 123_456_789_123L,
                $"https://example.com/page/{url}?from={url * 7}",
                random.Next(7),
                row < rows.Length * 2 / 3 ? random.Next(10) : row % 5 == 0 ? null : row,
                random.Next(900) / 100m,
                random.Next(1_500) * 1_000_000_007_003L,
                row % 2 != 0,
                (long)((ulong)row * 0x9E37_79B9_7F4A_7C15UL >> 1),
                $"name {(ulong)row * 0x9E37_79B9_7F4A_7C15UL}",
                row < rows.Length * 2 / 3 ? $"early {random.Next(10)}" : $"late {row}".PadRight(200, '.'),
                row);
        }

        return rows;
    }

    /// <summary>The rows in a file of either format, opened by a session of its degree and its budget.</summary>
    private sealed class Files : IAsyncDisposable
    {
        private readonly string _path;
        private readonly VortexSession _session;
        private readonly VortexFile? _file;
        private readonly ParquetFile? _parquet;

        private Files(string path, VortexSession session, VortexFile? file, ParquetFile? parquet)
        {
            _path = path;
            _session = session;
            _file = file;
            _parquet = parquet;
        }

        internal Scan<Row> Scan() => _file?.Scan<Row>() ?? _parquet!.Scan<Row>();

        internal static async Task<Files> WriteAsync(Row[] rows, bool parquet, int degree, QueryMemoryBudget? budget = null, string? scratch = null)
        {
            string path = Path.Combine(AppContext.BaseDirectory, "distinct-lanes", $"rows-{Environment.ProcessId}-{Guid.NewGuid():N}.{(parquet ? "parquet" : "vortex")}");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (parquet)
            {
                await using ParquetFileWriter writer = VortexSession.Default.CreateParquetWriter<Row>(path, new ParquetWriteOptions { RowGroupRows = 16_384 });
                await writer.WriteAsync<Row>(rows, Ct);
                await writer.CompleteAsync(Ct);
            }
            else
            {
                await using VortexFileWriter writer = VortexSession.Default.CreateWriter<Row>(path);
                await writer.WriteAsync<Row>(rows, Ct);
                await writer.CompleteAsync(Ct);
            }

            VortexSession session = VortexSession.Create(options =>
            {
                options.MaxDegreeOfParallelism = degree;
                if (budget is not null)
                {
                    options.MemoryBudget = budget;
                }

                if (scratch is not null)
                {
                    options.ScratchDirectory = scratch;
                }
            });
            return parquet
                ? new Files(path, session, null, await HostProcess.OpenMappedAsync(session, path, ParquetOpenOptions.Default, Ct))
                : new Files(path, session, await HostProcess.OpenMappedAsync(session, path, Ct), null);
        }

        public async ValueTask DisposeAsync()
        {
            if (_file is not null)
            {
                await _file.DisposeAsync();
            }

            if (_parquet is not null)
            {
                await _parquet.DisposeAsync();
            }

            await _session.DisposeAsync();
            System.IO.File.Delete(_path);
        }
    }
}
