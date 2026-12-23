using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Aggregating;
using Vorticity.Expressions;
using Vorticity.Parquet;
using Xunit;

namespace Vorticity.Tests.Parquet;

/// <summary>
/// The first rows of a Parquet file in the order of a column it does not lie in: the column read alone for the places of
/// the window's rows, then the other columns at those places, the same rows a sort of them all gives; and the rows asked
/// for by their places, which read the row groups and the batches that hold them.
/// </summary>
public sealed partial class TopRowsTests : IDisposable
{
    private const int Rows = 70_000;

    /// <summary>The rows of a batch, which a scan decodes at once, and of a row group: two batches.</summary>
    private const int BatchRows = 8_192;
    private const int GroupRows = 2 * BatchRows;

    private readonly List<string> _paths = [];

    [VortexRecord]
    public partial record struct Deal(
        long Id, int Bucket, double Score, float? Rate, string? Name, decimal Price, [property: VortexColumn(Unit = TimeUnit.Microseconds)] DateTime At, long? Late);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        foreach (string path in _paths)
        {
            System.IO.File.Delete(path);
        }
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(4, true)]
    [InlineData(4, false)]
    public async Task AWindowIsTheFirstRowsOfTheSort(int degree, bool mapped)
    {
        Deal[] rows = Deals();
        string path = await WriteAsync(rows);
        await using VortexSession session = VortexSession.Create(options => { options.MapFiles = mapped; options.MaxDegreeOfParallelism = degree; });
        await using ParquetFile file = await session.OpenParquetAsync(path, null, Ct);
        Assert.True(file.Metadata.RowGroups.Count == 5, $"{file.Metadata.RowGroups.Count} row groups");
        foreach ((int skip, int take) in (ValueTuple<int, int>[])[(0, 1), (0, 10), (5, 1_000), (0, 7_000), (100, 30_000)])
        {
            foreach (bool descending in (bool[])[false, true])
            {
                await SameAsync(file, rows, d => d.Id, d => d.Id, Comparer<long>.Default, descending, skip, take);
                await SameAsync(file, rows, d => d.Bucket, d => d.Bucket, Comparer<int>.Default, descending, skip, take);
                await SameAsync(file, rows, d => d.Score, d => d.Score, s_nanLast, descending, skip, take);
                await SameAsync(file, rows, d => d.Name, d => d.Name, StringComparer.Ordinal, descending, skip, take, d => d.Name is null);
                await SameAsync(file, rows, d => d.Price, d => d.Price, Comparer<decimal>.Default, descending, skip, take);
                await SameAsync(file, rows, d => d.At, d => d.At, Comparer<DateTime>.Default, descending, skip, take);
                await SameAsync(file, rows, d => d.Late, d => d.Late, Comparer<long?>.Default, descending, skip, take, d => d.Late is null);
            }
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task AWindowOfFilteredRowsKeepsTheFilter(int degree)
    {
        Deal[] rows = Deals();
        string path = await WriteAsync(rows);
        await using VortexSession session = VortexSession.Create(options => { options.MaxDegreeOfParallelism = degree; });
        await using ParquetFile file = await session.OpenParquetAsync(path, null, Ct);

        // A filter on another column, one on the column of the order, and one that keeps fewer rows than the window.
        Assert.Equal(
            rows.Where(d => d.Bucket == 7).OrderByDescending(d => d.Id).Take(20),
            await ReadAsync(Whole(file.Scan<Deal>().Where(d => d.Bucket == 7).OrderByDescending(d => d.Id)).Take(20)));
        Assert.Equal(
            rows.Where(d => d.Id > 5_000).OrderBy(d => d.Id).Take(20),
            await ReadAsync(Whole(file.Scan<Deal>().Where(d => d.Id > 5_000).OrderBy(d => d.Id)).Take(20)));
        long few = rows.Select(d => d.Id).Order().ElementAt(12);
        Assert.Equal(
            rows.Where(d => d.Id < few).OrderByDescending(d => d.Id),
            await ReadAsync(Whole(file.Scan<Deal>().Where(d => d.Id < few).OrderByDescending(d => d.Id)).Take(20)));
        Assert.Empty(await ReadAsync(Whole(file.Scan<Deal>().Where(d => d.Id < 0).OrderByDescending(d => d.Id)).Take(20)));

        // A range of rows, whose ends lie inside row groups.
        Assert.Equal(
            rows[10_001..41_234].OrderBy(d => d.Name is null).ThenBy(d => d.Name, StringComparer.Ordinal).Take(50),
            await ReadAsync(Whole(file.Scan<Deal>().Rows(new RowRange(10_001, 41_234)).OrderBy(d => d.Name)).Take(50)));
    }

    /// <summary>A window decodes the column of its order and little of the others, under the statistics of the row groups it need not read.</summary>
    [Fact]
    public async Task AWindowDecodesTheOtherColumnsAtItsRowsAlone()
    {
        Deal[] rows = Deals();
        string path = await WriteAsync(rows);
        await using VortexSession session = VortexSession.Create(options => { options.MaxDegreeOfParallelism = 1; });
        await using ParquetFile file = await session.OpenParquetAsync(path, null, Ct);
        Projection whole = Whole(file.Scan<Deal>());
        Assert.Equal(rows, await ReadAsync(whole));

        Projection top = Whole(file.Scan<Deal>().OrderByDescending(d => d.Id)).Take(3);
        Assert.Equal(rows.OrderByDescending(d => d.Id).Take(3), await ReadAsync(top));
        Assert.True(top.Metrics.BlocksDecoded <= whole.Metrics.BlocksDecoded + 3, $"{top.Metrics.BlocksDecoded} blocks of {whole.Metrics.BlocksDecoded}");
        Assert.True(top.Metrics.BytesRequested * 4 < 3 * whole.Metrics.BytesRequested, $"{top.Metrics.BytesRequested} bytes of {whole.Metrics.BytesRequested}");

        // A column that climbs with the rows: its last row group read first, whose edge rules every other out.
        Projection latest = Whole(file.Scan<Deal>().OrderByDescending(d => d.At)).Take(3);
        Assert.Equal(rows.OrderByDescending(d => d.At).Take(3), await ReadAsync(latest));
        Assert.True(latest.Metrics.BlocksDecoded <= 2, $"{latest.Metrics.BlocksDecoded} blocks for the last three rows of {Rows}");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RowsAskedForByTheirPlacesReadTheBatchesThatHoldThem(bool mapped)
    {
        Deal[] rows = Deals();
        string path = await WriteAsync(rows);
        await using VortexSession session = VortexSession.Create(options => { options.MapFiles = mapped; });
        await using ParquetFile file = await session.OpenParquetAsync(path, null, Ct);
        long[] places = [3, BatchRows - 1, BatchRows, 40_000, 40_001, Rows - 1];
        Scan<Deal> scan = file.Scan<Deal>().Rows(places);
        Assert.Equal(places.Select(p => rows[p]), await ReadAsync(Whole(scan)));

        // Four batches hold them, in three row groups of the file's five.
        Projection read = Whole(file.Scan<Deal>().Rows(places));
        await ReadAsync(read);
        Assert.Equal(4, read.Metrics.BlocksDecoded);
        Assert.Equal(((Rows + BatchRows - 1) / BatchRows) - 4, read.Metrics.BlocksPruned);

        // With a filter, and with places in groups the filter's statistics leave nothing of.
        Assert.Equal(
            places.Select(p => rows[p]).Where(d => d.Bucket < 50),
            await ReadAsync(Whole(file.Scan<Deal>().Rows(places).Where(d => d.Bucket < 50))));
        Assert.Equal(
            places.Select(p => rows[p]).Where(d => d.At >= rows[40_001].At),
            await ReadAsync(Whole(file.Scan<Deal>().Rows(places).Where(d => d.At >= rows[40_001].At))));

        // Every row by its place, and in an order.
        long[] every = [.. Enumerable.Range(0, Rows).Select(i => (long)i)];
        Assert.Equal(rows, await ReadAsync(Whole(file.Scan<Deal>().Rows(every))));
        Assert.Equal(
            places.Select(p => rows[p]).OrderBy(d => d.Id).Take(4),
            await ReadAsync(Whole(file.Scan<Deal>().Rows(places).OrderBy(d => d.Id)).Take(4)));
    }

    /// <summary>NaN after every other number, as the order of a column places it.</summary>
    private static readonly Comparer<double> s_nanLast = Comparer<double>.Create(static (a, b) =>
        double.IsNaN(a) ? double.IsNaN(b) ? 0 : 1 : double.IsNaN(b) ? -1 : a.CompareTo(b));

    /// <summary>Every column of <paramref name="scan"/>.</summary>
    private static Projection Whole(Scan<Deal> scan) =>
        scan.Select(d => (d.Id, d.Bucket, d.Score, d.Rate, d.Name, d.Price, d.At, d.Late));

    private static async Task<List<Deal>> ReadAsync(Projection projection)
    {
        List<Deal> rows = [];
        await foreach (Deal row in projection.As<Deal>().ToRecordsAsync(Ct))
        {
            rows.Add(row);
        }

        return rows;
    }

    private static async Task SameAsync<TKey>(
        ParquetFile file, Deal[] rows, Func<Probe<Deal>, Sym<TKey>> asked, Func<Deal, TKey> key, IComparer<TKey> order, bool descending, int skip, int take, Func<Deal, bool>? absent = null)
    {
        // The nulls last in either order, the ties in the order of the file.
        IOrderedEnumerable<Deal> present = rows.OrderBy(d => absent is not null && absent(d));
        Deal[] expected = [.. (descending ? present.ThenByDescending(key, order) : present.ThenBy(key, order)).Skip(skip).Take(take)];
        Scan<Deal> scan = descending ? file.Scan<Deal>().OrderByDescending(asked) : file.Scan<Deal>().OrderBy(asked);
        Assert.Equal(expected, await ReadAsync(Whole(scan).Skip(skip).Take(take)));
    }

    /// <summary>Rows in no order but their time's, which climbs: ties, nulls and NaN in the other columns.</summary>
    private static Deal[] Deals()
    {
        Random random = new(29);
        DateTime start = new(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc);
        Deal[] rows = new Deal[Rows];
        for (int i = 0; i < rows.Length; i++)
        {
            // Scores of a few values, both zeros and both infinities among them, NaN in the first row groups alone.
            double score = random.Next(40) switch
            {
                0 => double.PositiveInfinity,
                1 => double.NegativeInfinity,
                2 => i < 2 * GroupRows ? double.NaN : 0.5,
                _ => random.Next(-3_000, 3_000) / 8.0,
            };
            rows[i] = new Deal(
                random.NextInt64(1_000_000_000),
                random.Next(100),
                score,
                random.Next(5) == 0 ? null : random.Next(100) / 4f,
                random.Next(6) == 0 ? null : $"https://example.org/name/{random.Next(20_000):D6}",
                random.Next(-500_000, 500_000) / 100m,
                start.AddSeconds(i / 3),
                random.Next(12) != 0 ? null : random.NextInt64(1_000));
        }

        return rows;
    }

    private async Task<string> WriteAsync(Deal[] rows)
    {
        string path = Path.Combine(Path.GetTempPath(), $"vx-top-{Guid.NewGuid():N}.parquet");
        _paths.Add(path);
        await using ParquetFileWriter writer = VortexSession.Default.CreateParquetWriter<Deal>(path, new ParquetWriteOptions { RowGroupRows = GroupRows, BlockRows = 1_024 });
        await writer.WriteAsync<Deal>(rows, Ct);
        await writer.CompleteAsync(Ct);
        return path;
    }
}
