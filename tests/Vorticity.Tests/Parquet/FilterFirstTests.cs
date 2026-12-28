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
/// A scan whose filter reads some of its columns decodes those first: the rows are the ones the filter keeps of the whole
/// file, whatever the lanes, the batches, the pages and the windows; the other columns' pages of a batch it keeps no row of
/// are never decompressed; and the scan counts the batches it counted when every column was decoded.
/// </summary>
public sealed partial class FilterFirstTests : IDisposable
{
    private const int Rows = 24_000;

    private readonly string _path = Path.Combine(Path.GetTempPath(), $"vorticity-filterfirst-{Guid.NewGuid():N}.parquet");
    private Visit[] _visits = [];

    [VortexRecord]
    public partial record struct Leg(string Name, int Ticks);

    [VortexRecord]
    public partial record struct Visit(
        long Id, int User, string Route, double? Fare, int[] Tags, Leg[] Legs, string? Note, int Shard, bool Paid);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => System.IO.File.Delete(_path);

    /// <summary>Filters that keep a row here and there, none, most, and rows by several columns, one of them nested in none.</summary>
    private static IEnumerable<(string Name, VortexExpr Filter, Func<Visit, bool> Keeps)> Filters()
    {
        yield return ("one row", Is("User", 17_000_003), v => v.User == 17_000_003);
        yield return ("a run and a row", Expr.Or(Is("Shard", 5), Is("User", 17_000_003)), v => v.Shard == 5 || v.User == 17_000_003);
        yield return ("no row", Is("User", -1), v => v.User == -1);
        yield return ("most rows", Expr.Lt(Expr.Field("User"), Expr.Literal(FilterLiteral.From(900))), v => v.User < 900);
        yield return ("every other shard", Expr.Eq(Expr.Field("Route"), Expr.Literal(FilterLiteral.From("route-1"))), v => v.Route == "route-1");
        yield return ("two columns", Expr.And(Expr.IsNull(Expr.Field("Fare")), Is("Shard", 9)), v => v.Fare is null && v.Shard == 9);
    }

    private static VortexExpr Is(string column, int value) => Expr.Eq(Expr.Field(column), Expr.Literal(FilterLiteral.From(value)));

    [Theory]
    [InlineData(DataPageVersion.V2, 1_000, true)]
    [InlineData(DataPageVersion.V1, 1_000, true)]
    [InlineData(DataPageVersion.V1, 6_000, true)]
    [InlineData(DataPageVersion.V2, 6_000, false)]
    [InlineData(DataPageVersion.V2, 1_000, false)]
    public async Task KeepsTheRowsOfTheFilterOverTheWholeFile(DataPageVersion version, int blockRows, bool mapped)
    {
        await WriteAsync(new ParquetWriteOptions { DataPageVersion = version, Compression = ParquetCompression.Snappy, BlockRows = blockRows, RowGroupRows = 12_000 });
        List<UInt128> whole = (await ScanAsync(1, mapped: true, 0, scan => scan)).Rows;
        Assert.Equal(Rows, whole.Count);
        long[] taken = [.. Enumerable.Range(0, 400).Select(i => (long)i * 59)];
        foreach ((string name, VortexExpr filter, Func<Visit, bool> keeps) in Filters())
        {
            List<UInt128> all = [.. whole.Where((_, i) => keeps(_visits[i]))];
            List<UInt128> range = [.. whole.Where((_, i) => i is >= 5_300 and < 20_750 && keeps(_visits[i]))];
            List<UInt128> some = [.. whole.Where((_, i) => i % 59 == 0 && i < 400 * 59 && keeps(_visits[i]))];
            foreach ((int degree, int batchRows) in ((int, int)[])[(1, 0), (1, 1_000), (4, 1_000), (4, 777), (2, 0)])
            {
                string at = $"{name}, {degree} lanes, batches of {batchRows}";
                Assert.True(all.SequenceEqual((await ScanAsync(degree, mapped, batchRows, scan => scan.Where(filter))).Rows), at);
                Assert.True(range.SequenceEqual((await ScanAsync(degree, mapped, batchRows, scan => scan.Where(filter).Rows(new RowRange(5_300, 20_750)))).Rows), $"{at}, over a range");
                Assert.True(some.SequenceEqual((await ScanAsync(degree, mapped, batchRows, scan => scan.Where(filter).Rows(taken))).Rows), $"{at}, of rows taken");
            }
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task DecompressesNoPageOfABatchTheFilterEmpties(int degree)
    {
        await WriteAsync(new ParquetWriteOptions { Compression = ParquetCompression.Snappy, BlockRows = 1_000, RowGroupRows = 12_000 });
        (List<UInt128> whole, _, long everyPage, _) = await ScanAsync(degree, mapped: true, 1_000, scan => scan);
        Assert.Equal(Rows, whole.Count);

        // The dictionaries and the page statistics cannot tell where the one row is: every batch is judged, and one is read.
        VortexExpr filter = Expr.And(Expr.Ge(Expr.Field("User"), Expr.Literal(FilterLiteral.From(17_000_003))), Expr.Lt(Expr.Field("User"), Expr.Literal(FilterLiteral.From(17_000_004))));
        (List<UInt128> rows, long ruledOut, long pages, ScanMetrics metrics) = await ScanAsync(degree, mapped: true, 1_000, scan => scan.Where(filter).With(new ScanOptions { BatchRows = 1_000, UseIndexes = false, UseStatistics = false }));
        Assert.Single(rows);
        Assert.Equal((Rows / 1_000) - 1, ruledOut);
        Assert.Equal(Rows / 1_000, metrics.BlocksDecoded);
        Assert.True(pages * 3 < everyPage, $"{pages} pages decompressed of {everyPage}");
    }

    [Fact]
    public async Task AScanStoppedWhileItJudgesLeavesNothingBehind()
    {
        await WriteAsync(new ParquetWriteOptions { BlockRows = 1_000, RowGroupRows = 12_000 });
        VortexExpr filter = Expr.Eq(Expr.Field("Route"), Expr.Literal(FilterLiteral.From("route-1")));
        await using VortexSession session = VortexSession.Create(options => options.MaxDegreeOfParallelism = 4);
        foreach (int stop in (int[])[1, 2, 5])
        {
            await using ParquetFile file = await session.OpenParquetAsync(_path, null, Ct);
            int seen = 0;
            await foreach (RecordBatch batch in file.Scan().Where(filter).With(new ScanOptions { BatchRows = 1_000 }).ToBatchesAsync(Ct))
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

    private async Task<(List<UInt128> Rows, long RuledOut, long Decompressions, ScanMetrics Metrics)> ScanAsync(int degree, bool mapped, int batchRows, Func<Vorticity.Scan, Vorticity.Scan> shape)
    {
        await using VortexSession session = VortexSession.Create(options =>
        {
            options.MaxDegreeOfParallelism = degree;
            options.MapFiles = mapped;
        });

        // A file read in windows when it is not mapped: a group of a few hundred kilobytes in windows of some batches.
        await using ParquetFile file = await ParquetFile.OpenAsync(_path, new ParquetOpenOptions { WindowedBytes = 64 << 10, MaxWindowBytes = 128 << 10 }, session, Ct);
        Vorticity.Scan scan = shape(batchRows > 0 ? file.Scan().With(new ScanOptions { BatchRows = batchRows }) : file.Scan());
        List<UInt128> rows = [];
        List<UInt128> digests = [];
        await foreach (RecordBatch batch in scan.ToBatchesAsync(Ct))
        {
            using (batch)
            {
                digests.Clear();
                Writing.Values.DigestRows(batch, digests);
                for (int r = 0; r < batch.RowCount; r++)
                {
                    if (batch.SelectionWords.IsEmpty || ((batch.SelectionWords[r >> 6] >> (r & 63)) & 1) != 0)
                    {
                        rows.Add(digests[r]);
                    }
                }
            }
        }

        return (rows, file.Counters.RuledOut, file.Counters.Decompressions, scan.Metrics);
    }

    private async Task WriteAsync(ParquetWriteOptions options)
    {
        Random random = new(53);
        _visits = new Visit[Rows];
        for (int i = 0; i < Rows; i++)
        {
            // A user past the others at one row, inside a batch and past a page's start.
            _visits[i] = new Visit(
                i,
                i == 15_432 ? 17_000_003 : i % 1_000 == 0 ? 17_000_000 + random.Next(1_000, 2_000) : random.Next(1_000),
                $"route-{(i / 1_000 % 2 == 0 ? 0 : i % 700 == 0 ? 1 : 2)}",
                i % 11 == 0 ? null : random.NextDouble(),
                [.. Enumerable.Range(0, random.Next(4)).Select(_ => random.Next(1_000))],
                [.. Enumerable.Range(0, random.Next(3)).Select(_ => new Leg($"a leg named {random.Next()}", random.Next(60)))],
                i % 5 == 0 ? null : $"a note of some length {random.Next()}",
                i / 1_000,
                i % 3 == 0);
        }

        await using ParquetFileWriter writer = VortexSession.Default.CreateParquetWriter<Visit>(_path, options);
        await writer.WriteAsync<Visit>(_visits, Ct);
        await writer.CompleteAsync(Ct);
    }
}
