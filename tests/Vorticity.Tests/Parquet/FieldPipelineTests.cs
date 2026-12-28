using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Expressions;
using Vorticity.Parquet;
using Xunit;

namespace Vorticity.Tests.Parquet;

/// <summary>
/// A scan of enough fields on several lanes decodes a row group's batches ahead of its read, a
/// field at a time, a nested one like a flat one: the rows are the ones a scan on one lane reads, over row groups and batches that
/// span pages; a scan stopped while fields decode ahead leaves nothing behind it; and a field that
/// fails ahead fails the scan at the batch that reaches it.
/// </summary>
public sealed partial class FieldPipelineTests : IDisposable
{
    private const int Rows = 30_000;

    private readonly string _path = Path.Combine(Path.GetTempPath(), $"vorticity-pipeline-{Guid.NewGuid():N}.parquet");

    [VortexRecord]
    public partial record struct Trip(
        long Id, double? Fare, string? Zone, bool? Paid, string Route, decimal Toll, long? Sparse, string Note, int Day);

    [VortexRecord]
    public partial record struct Stop(string Name, double? Wait);

    [VortexRecord]
    public partial record struct Tour(
        long Id, int[] Tags, string Route, Stop[] Stops, double? Fare, string[] Notes, Stop First, int Day, int[][] Grid, bool Paid);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        System.IO.File.Delete(_path);
        System.IO.File.Delete(_path + ".altered");
    }

    [Theory]
    [InlineData(ParquetCompression.Snappy, DataPageVersion.V2)]
    [InlineData(ParquetCompression.Zstd, DataPageVersion.V1)]
    [InlineData(ParquetCompression.Gzip, DataPageVersion.V2)]
    public async Task ReadsAheadTheRowsOneLaneReads(ParquetCompression compression, DataPageVersion version)
    {
        await WriteAsync(new ParquetWriteOptions { Compression = compression, DataPageVersion = version, BlockRows = 1_000, RowGroupRows = 12_000 });
        (List<string> one, long pipedOnOne) = await RowsAsync(1, batchRows: 0);
        Assert.Equal(Rows, one.Count);
        Assert.Equal(0, pipedOnOne);
        foreach ((int degree, int batchRows) in ((int, int)[])[(4, 0), (8, 1_000), (4, 777)])
        {
            (List<string> ahead, long piped) = await RowsAsync(degree, batchRows);
            Assert.Equal(one, ahead);
            Assert.True(piped > 0, $"No batch was decoded ahead on {degree} lanes.");
        }
    }

    [Theory]
    [InlineData(ParquetCompression.Snappy, DataPageVersion.V2, 1_000)]
    [InlineData(ParquetCompression.Zstd, DataPageVersion.V1, 1_000)]
    [InlineData(ParquetCompression.Gzip, DataPageVersion.V1, 6_000)]
    [InlineData(ParquetCompression.Uncompressed, DataPageVersion.V2, 6_000)]
    public async Task ReadsNestedFieldsAheadAsOneLaneReadsThem(ParquetCompression compression, DataPageVersion version, int blockRows)
    {
        // Pages of a batch and pages of several, whose lists a batch cuts from: what a batch holds of a page it took
        // whole stays while the fields decode the batches after it.
        await WriteToursAsync(new ParquetWriteOptions { Compression = compression, DataPageVersion = version, BlockRows = blockRows, RowGroupRows = 12_000 });
        VortexExpr band = Expr.And(Expr.Ge(Expr.Field("Id"), Expr.Literal(FilterLiteral.From(9_000L))), Expr.Lt(Expr.Field("Id"), Expr.Literal(FilterLiteral.From(14_500L))));
        foreach (Func<Vorticity.Scan, Vorticity.Scan> shape in (Func<Vorticity.Scan, Vorticity.Scan>[])[scan => scan, scan => scan.Where(band)])
        {
            foreach (int batchRows in (int[])[0, 777, 1_000])
            {
                (List<string> one, _) = await RowsAsync(1, batchRows, shape);
                (List<string> ahead, long piped) = await RowsAsync(4, batchRows, shape);
                Assert.NotEmpty(one);
                Assert.Equal(one, ahead);
                Assert.True(piped > 0, "No batch was decoded ahead.");
            }
        }
    }

    [Fact]
    public async Task ReadsAheadOnlyTheBatchesThePageIndexLeaves()
    {
        await WriteAsync(new ParquetWriteOptions { BlockRows = 1_000, RowGroupRows = 12_000 });

        // A band of ids across the first two row groups, and rows spread over all three: each field
        // steps over the batches the page index rules out before each of its own.
        VortexExpr band = Expr.And(Expr.Ge(Expr.Field("Id"), Expr.Literal(FilterLiteral.From(9_000L))), Expr.Lt(Expr.Field("Id"), Expr.Literal(FilterLiteral.From(14_500L))));
        long[] spread = [.. Enumerable.Range(0, 40).Select(i => (long)i * 743)];
        foreach (Func<Vorticity.Scan, Vorticity.Scan> shape in (Func<Vorticity.Scan, Vorticity.Scan>[])[scan => scan.Where(band), scan => scan.Rows(spread)])
        {
            (List<string> one, _) = await RowsAsync(1, 1_000, shape);
            (List<string> ahead, long piped) = await RowsAsync(4, 1_000, shape);
            Assert.NotEmpty(one);
            Assert.Equal(one, ahead);
            Assert.True(piped > 0, "No batch was decoded ahead.");
        }
    }

    [Fact]
    public async Task AScanStoppedWhileFieldsDecodeAheadLeavesNothingBehind()
    {
        await WriteAsync(new ParquetWriteOptions { BlockRows = 1_000, RowGroupRows = 12_000 });

        // Stopped at a batch while the fields decode those after it, in each row group: the pages
        // they hold go back, and the file then reads whole.
        await using (VortexSession session = VortexSession.Create(options => options.MaxDegreeOfParallelism = 4))
        {
            foreach (int stop in (int[])[1, 2, 3, 14, 25])
            {
                await using ParquetFile file = await session.OpenParquetAsync(_path, null, Ct);
                int seen = 0;
                await foreach (RecordBatch batch in file.Scan().With(new ScanOptions { BatchRows = 1_000 }).ToBatchesAsync(Ct))
                {
                    using (batch)
                    {
                        if (++seen == stop)
                        {
                            break;
                        }
                    }
                }

                Assert.Equal(stop, seen);
            }
        }

        Assert.Equal((await RowsAsync(1, 0)).Rows, (await RowsAsync(4, 0)).Rows);
    }

    [Fact]
    public async Task AFieldThatFailsAheadFailsTheScanAtTheBatchThatReachesIt()
    {
        await WriteAsync(new ParquetWriteOptions { BlockRows = 1_000, RowGroupRows = 12_000, WriteChecksums = true });

        // A byte of the last page of the second row group's notes altered, in a copy, since the
        // session keeps the file it scanned mapped: its checksum catches it.
        long end;
        await using (ParquetFile file = await ParquetFile.OpenAsync(_path, Ct))
        {
            (long start, int length) = file.ChunkRange(file.Footer.Chunk(1, 7));
            end = start + length;
        }

        byte[] bytes = await System.IO.File.ReadAllBytesAsync(_path, Ct);
        bytes[end - 3] ^= 0x10;
        string altered = _path + ".altered";
        await System.IO.File.WriteAllBytesAsync(altered, bytes, Ct);

        await using VortexSession session = VortexSession.Create(options => options.MaxDegreeOfParallelism = 4);
        await using ParquetFile verified = await session.OpenParquetAsync(altered, new ParquetOpenOptions { VerifyChecksums = true }, Ct);
        int read = 0;
        await Assert.ThrowsAsync<ParquetFormatException>(async () =>
        {
            await foreach (RecordBatch batch in verified.Scan().With(new ScanOptions { BatchRows = 1_000 }).ToBatchesAsync(Ct))
            {
                using (batch)
                {
                    read++;
                }
            }
        });

        // The first row group read whole, and the second up to its last page's batch.
        Assert.InRange(read, 12, 23);
        Assert.True(verified.Counters.Piped > 0, "No batch was decoded ahead.");
    }

    /// <summary>
    /// Every row the scan <paramref name="shape"/> makes of the file on <paramref name="degree"/> lanes,
    /// each value rendered, in batches of <paramref name="batchRows"/> rows or the scan's own, and the
    /// batches decoded ahead.
    /// </summary>
    private async Task<(List<string> Rows, long Piped)> RowsAsync(int degree, int batchRows, Func<Vorticity.Scan, Vorticity.Scan>? shape = null)
    {
        await using VortexSession session = VortexSession.Create(options => options.MaxDegreeOfParallelism = degree);
        await using ParquetFile file = await session.OpenParquetAsync(_path, null, Ct);
        Vorticity.Scan scan = batchRows > 0 ? file.Scan().With(new ScanOptions { BatchRows = batchRows }) : file.Scan();
        scan = shape is null ? scan : shape(scan);
        List<string> rows = [];
        await foreach (RecordBatch batch in scan.ToBatchesAsync(Ct))
        {
            using (batch)
            {
                for (int r = 0; r < batch.RowCount; r++)
                {
                    rows.Add(string.Join(" | ", Enumerable.Range(0, batch.Schema.Count).Select(c => Render.Row(batch, c, r))));
                }
            }
        }

        return (rows, file.Counters.Piped);
    }

    private async Task WriteToursAsync(ParquetWriteOptions options)
    {
        Random random = new(47);
        Tour[] tours = new Tour[Rows];
        for (int i = 0; i < Rows; i++)
        {
            tours[i] = new Tour(
                i,
                [.. Enumerable.Range(0, random.Next(5)).Select(_ => random.Next(1_000))],
                $"route-{random.Next(300)}",
                [.. Enumerable.Range(0, i % 401 == 0 ? 60 : random.Next(3)).Select(n => new Stop($"stop {random.Next()} of a tour", n % 4 == 0 ? null : random.NextDouble()))],
                i % 7 == 0 ? null : random.NextDouble(),
                [.. Enumerable.Range(0, random.Next(3)).Select(_ => $"label-{random.Next(50)}")],
                new Stop($"first-{i % 9}", i % 5 == 0 ? null : i),
                i / 1_000,
                [.. Enumerable.Range(0, random.Next(3)).Select(_ => Enumerable.Range(0, random.Next(3)).ToArray())],
                i % 3 == 0);
        }

        await using ParquetFileWriter writer = VortexSession.Default.CreateParquetWriter<Tour>(_path, options);
        await writer.WriteAsync<Tour>(tours, Ct);
        await writer.CompleteAsync(Ct);
    }

    private async Task WriteAsync(ParquetWriteOptions options)
    {
        Random random = new(43);
        Trip[] trips = new Trip[Rows];
        for (int i = 0; i < Rows; i++)
        {
            trips[i] = new Trip(
                i,
                i % 7 == 0 ? null : Math.Round(random.NextDouble() * 500, 2),
                i % 11 == 0 ? null : $"zone-{i % 23}",
                i % 5 == 0 ? null : i % 3 == 0,
                $"https://example.com/{random.Next(400)}/a/route/of/many/more/bytes/than/a/view/holds",
                random.Next(-100_000, 100_000) / 100m,
                i % 97 == 0 ? i : null,
                i % 3 == 0 ? "short" : $"note {random.Next()}",
                i / 1_000);
        }

        await using ParquetFileWriter writer = VortexSession.Default.CreateParquetWriter<Trip>(_path, options);
        await writer.WriteAsync<Trip>(trips, Ct);
        await writer.CompleteAsync(Ct);
    }
}
