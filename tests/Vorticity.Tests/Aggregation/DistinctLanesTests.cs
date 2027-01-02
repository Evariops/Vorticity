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
/// A <c>Distinct</c> whose rows are met on several lanes, each with an index of its own: each value once, whatever the
/// degree, the key, the file and the memory; everything held and every file given back.
/// </summary>
public sealed partial class DistinctLanesTests
{
    private const int Count = 120_000;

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
    public async Task EachValueComesOnceWhateverTheDegree(int degree, bool parquet)
    {
        Row[] rows = Rows();
        await using Files files = await Files.WriteAsync(rows, parquet, degree);
        Func<Scan<Row>> scan = files.Scan;
        await SameAsync(rows.Select(r => r.City), scan().Select(r => r.City).Distinct());
        await SameAsync(rows.Select(r => r.Sparse), scan().Select(r => r.Sparse).Distinct());
        await SameAsync(rows.Select(r => r.Url), scan().Select(r => r.Url).Distinct());
        await SameAsync(rows.Select(r => r.Small), scan().Select(r => r.Small).Distinct());
        await SameAsync(rows.Select(r => r.Amount), scan().Select(r => r.Amount).Distinct());
        await SameAsync(rows.Select(r => r.Wide), scan().Select(r => r.Wide).Distinct());
        await SameAsync(rows.Select(r => r.Flag), scan().Select(r => r.Flag).Distinct());

        // A column whose first rows hold few values and whose last hold a new one each.
        await SameAsync(rows.Select(r => r.Late), scan().Select(r => r.Late).Distinct());

        // The rows a filter keeps, and a value no kept row holds left out.
        await SameAsync(rows.Where(r => r.Small != 3 && r.Id % 2 == 0).Select(r => r.City), scan().Where(r => r.Small != 3 && r.Flag == false).Select(r => r.City).Distinct());
        await SameAsync(rows.Where(r => r.Small == 3).Select(r => r.Sparse), scan().Where(r => r.Small == 3).Select(r => r.Sparse).Distinct());

        Scan<CitySmall> pairs = scan().Select(r => (r.City, r.Small)).Distinct().As<CitySmall>();
        List<CitySmall> read = [];
        await foreach (CitySmall pair in pairs.ToRecordsAsync(Ct))
        {
            read.Add(pair);
        }

        AreSame(rows.Select(r => new CitySmall(r.City, r.Small)), read);
    }

    [Theory]
    [InlineData(0, 10)]
    [InlineData(1_000, 5_000)]
    [InlineData(2_999, 1)]
    [InlineData(2_990, 100)]
    [InlineData(5_000, 10)]
    public async Task AWindowTakesAsManyValuesAsItsPlaceHolds(int skip, int take)
    {
        Row[] rows = Rows();
        await using Files files = await Files.WriteAsync(rows, parquet: false, degree: 4);
        List<string> urls = [.. rows.Select(r => r.Url).Distinct()];
        Aggregation<string> window = files.Scan().Select(r => r.Url).Distinct().Skip(skip).Take(take);
        AreAmong(urls, Math.Clamp(urls.Count - skip, 0, take), await window.ToListAsync(Ct));

        Aggregation<string> tail = files.Scan().Select(r => r.Url).Distinct().Skip(skip);
        AreAmong(urls, Math.Max(0, urls.Count - skip), await tail.ToListAsync(Ct));
    }

    /// <summary>
    /// Rows that start past the file's first, asked for or left by a filter whose first zones hold none.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RowsThatStartPastTheFirstGiveTheirValuesAlone(bool parquet)
    {
        Row[] rows = Rows();
        await using Files files = await Files.WriteAsync(rows, parquet, degree: 4);
        await SameAsync(rows[40_000..].Select(r => r.City), files.Scan().Rows(new RowRange(40_000, Count)).Select(r => r.City).Distinct());
        await SameAsync(rows[90_001..].Select(r => r.City), files.Scan().Rows(new RowRange(90_001, Count)).Select(r => r.City).Distinct());

        await SameAsync(rows[50_000..].Select(r => r.City), files.Scan().Where(r => r.Id >= 50_000).Select(r => r.City).Distinct());
        await SameAsync(rows[50_000..90_000].Select(r => r.City), files.Scan().Where(r => r.Id >= 50_000 && r.Id < 90_000).Select(r => r.City).Distinct());

        // No row left, and a few.
        await SameAsync([], files.Scan().Where(r => r.Id >= Count).Select(r => r.City).Distinct());
        await SameAsync(rows[(Count - 3_000)..].Select(r => r.City), files.Scan().Where(r => r.Id >= Count - 3_000).Select(r => r.City).Distinct());
    }

    /// <summary>A new value a row: as many values as rows.</summary>
    [Fact]
    public async Task AColumnOfNewValuesGivesThemAll()
    {
        Row[] rows = Rows();
        await using Files files = await Files.WriteAsync(rows, parquet: false, degree: 4);
        await SameAsync(rows.Select(r => r.Name), files.Scan().Select(r => r.Name).Distinct());
        Aggregation<long> keys = files.Scan().Select(r => r.Key).Distinct();
        List<long> read = await keys.ToListAsync(Ct);
        Assert.Equal(rows.Length, read.Count);
        Assert.True(rows.Select(r => r.Key).ToHashSet().SetEquals(read));
    }

    /// <summary>Under budgets from what the values take down to what one lane does: the same values, and nothing held at the end.</summary>
    [Theory]
    [InlineData(4L << 20)]
    [InlineData(6L << 20)]
    [InlineData(12L << 20)]
    [InlineData(24L << 20)]
    [InlineData(1L << 30)]
    public async Task WhateverTheBudgetTheValuesAreTheSame(long bytes)
    {
        Row[] rows = Rows();
        string scratch = TestScratch.Create("vorticity-distinct-lanes-");
        QueryMemoryBudget budget = Budgets.Of(bytes);
        try
        {
            await using Files files = await Files.WriteAsync(rows, parquet: false, degree: 4, budget, scratch);
            Aggregation<string> urls = files.Scan().With(new ScanOptions { BatchRows = 1_024 }).Select(r => r.Url).Distinct();
            List<string> read = await urls.ToListAsync(Ct);
            Assert.Equal(rows.Select(r => r.Url).Distinct().Count(), read.Count);
            Assert.True(rows.Select(r => r.Url).ToHashSet().SetEquals(read));

            Aggregation<int?> late = files.Scan().With(new ScanOptions { BatchRows = 1_024 }).Select(r => r.Late).Distinct();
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
    /// First rows of a few short values, then 40 000 long ones, more than the budget holds: they go to the scratch, and each
    /// comes once.
    /// </summary>
    [Theory]
    [InlineData(4L << 20)]
    [InlineData(6L << 20)]
    public async Task ValuesPastTheBudgetGoToTheScratchAndComeOnce(long bytes)
    {
        Row[] rows = Rows();
        string scratch = TestScratch.Create("vorticity-distinct-lanes-");
        QueryMemoryBudget budget = Budgets.Of(bytes);
        try
        {
            await using Files files = await Files.WriteAsync(rows, parquet: false, degree: 4, budget, scratch);
            Aggregation<string> names = files.Scan().With(new ScanOptions { BatchRows = 1_024 }).Select(r => r.LateName).Distinct();
            DistinctQuery query = (DistinctQuery)names.Query;
            List<string> read = await names.ToListAsync(Ct);
            Assert.True(query.Plan.LastSpilledBytes > 0, "nothing spilled");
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
        QueryMemoryBudget budget = Budgets.Of(1L << 30);
        await using Files files = await Files.WriteAsync(Rows(), parquet: false, degree: 4, budget);
        Aggregation<string> urls = files.Scan().Select(r => r.Url).Distinct();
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

    private static async Task SameAsync<T>(IEnumerable<T> expected, Aggregation<T> values) => AreSame(expected, await values.ToListAsync(Ct));

    /// <summary>The values of <paramref name="rows"/>, each once, in any order.</summary>
    private static void AreSame<T>(IEnumerable<T> rows, List<T> read)
    {
        HashSet<T> expected = [.. rows];
        AreAmong([.. expected], expected.Count, read);
    }

    /// <summary><paramref name="count"/> of <paramref name="values"/>, whichever, each once.</summary>
    private static void AreAmong<T>(List<T> values, int count, List<T> read)
    {
        Assert.Equal(count, read.Count);
        Assert.Equal(count, read.ToHashSet().Count);
        Assert.Empty(read.Except(values));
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
