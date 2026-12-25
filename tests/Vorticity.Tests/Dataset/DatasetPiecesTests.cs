// The pieces a question's lanes take of a dataset of many small objects: objects that follow one another in one piece, a
// quarter of a lane's share of the rows at most, and each read from what the cut walked.
//
// THE ORACLE IS THE QUESTION ON ONE LANE, which cuts nothing, over levels whose keys interleave, with rows deleted and with a
// filter that rules objects out between others.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Dataset;
using Vorticity.Expressions;
using Vorticity.Scanning;
using Vorticity.Tests.Writing;
using Xunit;

namespace Vorticity.Tests.Dataset;

public sealed partial class DatasetPiecesTests : IClassFixture<DatasetPiecesTests.Fixture>
{
    private const int Appends = 80;

    private readonly Fixture _fixture;

    public DatasetPiecesTests(Fixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// The version's objects, more than a hundred, make some eight pieces a lane at most, in the order of the rows, none of which overlaps the
    /// next nor cuts an object, and which hold every row the filter may keep.
    /// </summary>
    [Theory]
    [InlineData(2, false)]
    [InlineData(4, false)]
    [InlineData(4, true)]
    [InlineData(64, false)]
    public async Task SmallObjectsShareAPiece(int degree, bool filtered)
    {
        await using VortexDataset dataset = await _fixture.OpenAsync();
        DatasetScanSource source = new DatasetScanSource(dataset, dataset.Snapshot);
        ScanSpec spec = new ScanSpec { Filter = filtered ? Even() : null };
        List<RowRange> held = [];
        await foreach (PositionedObject each in dataset.Snapshot.WalkAsync(filtered ? new SummaryPruner(spec.Filter!) : null, 0, long.MaxValue, null, Ct))
        {
            held.Add(new RowRange(each.FirstRow, each.FirstRow + each.Entry.Rows));
        }

        Assert.InRange(held.Count, 100, 1_000);
        RowRange[] pieces = Assert.IsType<RowRange[]>(await source.PiecesAsync(spec, degree, Ct));
        Assert.InRange(pieces.Length, Math.Min(degree * 4, held.Count) / 2, Math.Min(degree * 8, held.Count));
        for (int p = 1; p < pieces.Length; p++)
        {
            Assert.True(pieces[p].Start >= pieces[p - 1].End);
        }

        // Every object lies in one piece whole, and a piece starts and ends with an object's rows.
        Assert.All(held, rows => Assert.Single(pieces, piece => piece.Start <= rows.Start && rows.End <= piece.End));
        Assert.All(pieces, piece => Assert.Contains(held, rows => rows.Start == piece.Start));
        Assert.All(pieces, piece => Assert.Contains(held, rows => rows.End == piece.End));
    }

    /// <summary>
    /// A piece's scan reads the objects the cut kept and no other, and counts those alone; a scan of the same rows under another
    /// filter walks the version's own.
    /// </summary>
    [Fact]
    public async Task APieceReadsTheObjectsOfTheCut()
    {
        await using VortexDataset dataset = await _fixture.OpenAsync();
        DatasetScanSource source = new DatasetScanSource(dataset, dataset.Snapshot);
        ScanSpec spec = new ScanSpec { Filter = Even() };
        RowRange[] pieces = Assert.IsType<RowRange[]>(await source.PiecesAsync(spec, 4, Ct));
        List<long> kept = [];
        List<long> all = [];
        await foreach (PositionedObject held in dataset.Snapshot.WalkAsync(new SummaryPruner(spec.Filter!), 0, long.MaxValue, null, Ct))
        {
            kept.Add(held.FirstRow);
        }

        await foreach (PositionedObject held in dataset.Snapshot.WalkAsync(null, pieces[0].Start, pieces[^1].End, null, Ct))
        {
            all.Add(held.FirstRow);
        }

        Assert.True(kept.Count < all.Count);
        List<long> read = [];
        long considered = 0;
        foreach (RowRange piece in pieces)
        {
            DatasetScanCounters counters = new DatasetScanCounters();
            await foreach (PositionedObject held in source.Builder(spec with { Rows = piece }, null).WithMetrics(counters).ObjectsAsync(Ct))
            {
                Assert.InRange(held.FirstRow, piece.Start, piece.End - held.Entry.Rows);
                read.Add(held.FirstRow);
            }

            Assert.Equal(0, counters.ObjectsSkipped);
            considered += counters.ObjectsConsidered;
        }

        Assert.Equal(kept, read);
        Assert.Equal(kept.Count, considered);

        // The same rows with no filter: the objects the cut left out are read too.
        List<long> whole = [];
        await foreach (PositionedObject held in source.Builder(new ScanSpec { Rows = new RowRange(pieces[0].Start, pieces[^1].End) }, null).ObjectsAsync(Ct))
        {
            whole.Add(held.FirstRow);
        }

        Assert.Equal(all, whole);
    }

    /// <summary>The answers of questions the objects' counts, their granules' statistics or their rows give, at every degree those of one lane.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EveryDegreeAnswersAsOneLane(bool synopses)
    {
        await using VortexDataset dataset = await _fixture.OpenAsync();
        List<string>? one = null;
        foreach (int degree in new[] { 1, 2, 3, 4, 8, 32 })
        {
            ScanOptions options = new ScanOptions { DegreeOfParallelism = degree, UseSynopses = synopses };
            List<string> answers =
            [
                .. await RowsAsync(Scan().GroupBy(r => r.Service).Select(g => (g.Key, g.Count(), g.Sum(r => r.Value)))),
                .. await RowsAsync(Scan().Where(r => r.Parity == 0 && r.Value > 100).GroupBy(r => r.Service).Select(g => (g.Key, g.Count(), g.Max(r => r.At)))),
                (await Scan().SumAsync(r => r.Price, Ct)).ToString("R", System.Globalization.CultureInfo.InvariantCulture),
                (await Scan().Where(r => r.Parity == 1).SumAsync(r => r.Value, Ct)).ToString(System.Globalization.CultureInfo.InvariantCulture),
                .. await RowsAsync(Scan().GroupBy(r => r.Service).Select(g => (g.Key, g.OrderedBy(r => r.At).First(r => r.Value), g.OrderedBy(r => r.At).Increase(r => r.Value)))),
            ];
            one ??= answers;
            Assert.Equal(one, answers);

            Scan<Row> Scan() => dataset.Scan<Row>().With(options);
        }
    }

    /// <summary>The rows <paramref name="question"/> answers, each a line of its values, sorted.</summary>
    private static async Task<List<string>> RowsAsync(Vorticity.Aggregation question)
    {
        List<string> rows = [];
        await using (IAsyncEnumerator<RecordBatch> batches = question.Query.BatchesAsync(Ct))
        {
            while (await batches.MoveNextAsync())
            {
                Values.DescribeRows(batches.Current, rows);
            }
        }

        rows.Sort(StringComparer.Ordinal);
        return rows;
    }

    private static VortexExpr Even() => Expr.Eq(Expr.Field(nameof(Row.Parity)), Expr.Literal(FilterLiteral.From(0)));

    /// <summary>
    /// Eighty appends of about two hundred rows merged into small objects of level 1, then eighty more over the same keys, each
    /// of one parity, left at level 0; a few rows deleted.
    /// </summary>
    public sealed class Fixture : IAsyncLifetime
    {
        internal MemoryObjectStore Store { get; } = new MemoryObjectStore();

        internal ValueTask<VortexDataset> OpenAsync() => VortexDataset.OpenAsync(Store, Options, Ct);

        public async ValueTask InitializeAsync()
        {
            await using VortexDataset dataset = await VortexDataset.CreateAsync(Store, Row.Schema, Options, Ct);
            Random random = new Random(1);
            for (int o = 0; o < 2 * Appends; o++)
            {
                Row[] rows = new Row[180 + random.Next(40)];
                for (int i = 0; i < rows.Length; i++)
                {
                    rows[i] = new Row((o % Appends * 1_000L) + random.Next(3_000), random.Next(7), random.Next(1_000), random.NextDouble() * 100, o & 1);
                }

                await using ObjectDraft draft = dataset.StartObject();
                await draft.Writer.WriteAsync<Row>(rows, Ct);
                await dataset.AppendAsync(draft, Ct);
                CompactionOptions merged = new CompactionOptions { MaxObjectBytes = 4 << 10, LevelZeroCeiling = 1, TargetBytesAtLevelOne = 1L << 40 };
                while (o == Appends - 1 && await dataset.CompactAsync(merged, Ct) is not null)
                {
                }
            }

            await dataset.DeleteAsync<Row>(r => r.Value == 7, cancellationToken: Ct);
        }

        public async ValueTask DisposeAsync() => await Store.DisposeAsync();

        private static DatasetOptions Options => new DatasetOptions
        {
            Layout = new DatasetLayout
            {
                SortKey = [LayoutValue.Column(nameof(Row.At))],
                CalmAfter = null,
                Organization = LayoutOrganization.Leveled,
                ObjectBytes = 4 << 10,
            },
        };
    }

    [VortexRecord]
    public partial record struct Row(long At, int Service, long Value, double Price, int Parity);
}
