using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Columns;
using Vorticity.Expressions;
using Vorticity.Scanning;
using Xunit;

namespace Vorticity.Tests.Layouts;

/// <summary>
/// A filter and an aggregate over a file Vortex wrote with legacy <c>vortex.stats</c> zone maps. The
/// data child of such a layout is its column row for row, so the column's encoding is asked the
/// filter, and hands an aggregate its dictionary, as under a <c>vortex.zoned</c> layout.
/// </summary>
public sealed partial class StatsLayoutPushDownTests
{
    private const string FileId = "containers/legacy_stats_zone_map";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// Rows are checked against the file filtered in memory; that the encoding answered shows in the
    /// values decoded, which are then those of the rows kept and not those of the column.
    /// </summary>
    [Theory]
    [InlineData("strs")]
    [InlineData("nullable_ints")]
    [InlineData("ints")]
    public async Task AFilterIsAnsweredByTheEncodingOfItsColumn(string field)
    {
        await using VortexFile file = await OpenAsync();
        List<Row> all = await RowsAsync(file.Scan<Row>());
        Row wanted = all[4_321];
        (FilterLiteral literal, Func<Row, bool> keeps) = field switch
        {
            "strs" => (FilterLiteral.From(wanted.Text), row => row.Text == wanted.Text),
            "nullable_ints" => (FilterLiteral.From(wanted.Small!.Value), row => row.Small == wanted.Small),
            _ => (FilterLiteral.From(wanted.Large), (Func<Row, bool>)(row => row.Large == wanted.Large)),
        };

        List<Row> expected = all.FindAll(row => keeps(row));
        Assert.InRange(expected.Count, 1, all.Count / 4);

        ScanCounters counters = new ScanCounters();
        int kept = 0;
        await foreach (RecordBatch batch in file.ScanBuilder().Project("floats").WithMetrics(counters)
            .Where(Expr.Eq(Expr.Field(field), Expr.Literal(literal))).ExecuteAsync().WithCancellation(Ct))
        {
            PrimitiveColumn<double> values = batch.Column(0).AsPrimitive<double>();
            for (int row = 0; row < values.Length; row++)
            {
                Assert.Equal(expected[kept++].Real, values[row]);
            }
        }

        Assert.Equal(expected.Count, kept);
        Assert.True(
            counters.ValuesDecoded < all.Count,
            $"a filter on {field} materialized {counters.ValuesDecoded} values of {all.Count} rows, so its column was decoded to answer it.");
    }

    /// <summary>The groups are those of the rows in memory, folded over the dictionary with no block of text decoded.</summary>
    [Fact]
    public async Task AnAggregateFoldsTheDictionaryItsColumnIsStoredIn()
    {
        await using VortexFile file = await OpenAsync();
        List<Row> all = await RowsAsync(file.Scan<Row>());

        Scan<TextCount> groups = file.Scan<Row>().GroupBy(r => r.Text).Select(g => (g.Key, g.Count())).As<TextCount>();
        List<TextCount> read = [];
        await foreach (TextCount group in groups.ToRecordsAsync(Ct))
        {
            read.Add(group);
        }

        Assert.Equal(
            all.GroupBy(row => row.Text, StringComparer.Ordinal).Select(g => new TextCount(g.Key, g.LongCount())).OrderBy(g => g.Text, StringComparer.Ordinal),
            read.OrderBy(g => g.Text, StringComparer.Ordinal));
        Assert.True(groups.Metrics.Batches > 0, "the groups were answered without reading a batch");
        Assert.Equal(0, groups.Metrics.BlocksDecoded);
    }

    private static ValueTask<VortexFile> OpenAsync() =>
        VortexFile.OpenAsync(LayoutCorpus.FullPath(LayoutCorpus.Find(FileId)), Ct);

    private static async Task<List<Row>> RowsAsync(Scan<Row> scan)
    {
        List<Row> rows = [];
        await foreach (Row row in scan.ToRecordsAsync(Ct))
        {
            rows.Add(row);
        }

        return rows;
    }

    [VortexRecord]
    public partial record struct Row(
        [VortexColumn("ints")] long Large,
        [VortexColumn("nullable_ints")] int? Small,
        [VortexColumn("floats")] double Real,
        [VortexColumn("strs")] string Text);

    [VortexRecord]
    public partial record struct TextCount(string Text, long Count);
}
