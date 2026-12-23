// A question on keys of a variant column opens its objects ahead of its turn as any other does, side by side, but those of
// level 0, which it rents through the memo that shreds them in memory. It opens none whose statistics answer it, and gives
// back those it opened and did not reach.
//
// THE ORACLE IS LINQ AND THE STORE: the answers are LINQ's, and the store says how many reads of data objects were in
// flight at once, and how many it served.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Dataset;
using Vorticity.IO;
using Xunit;

namespace Vorticity.Tests.Dataset;

public sealed partial class DatasetKeyReadAheadTests
{
    private const int Days = 40;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// Forty small objects of level 1, one a day, and three of level 0, their rows grouped by a key of their attributes, at one
    /// lane and at two: those of level 1 are opened many at a time, a read each, and those of level 0 through the memo, a read
    /// for the question and one for the copy made beside it. Asked again, the memo serves the copies.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task AnAggregationOnAKeyOpensItsObjectsAheadButThoseOfLevelZero(int degree)
    {
        await using VortexSession session = VortexSession.Create(options => options.MaxDegreeOfParallelism = degree);
        await using MemoryObjectStore memory = new MemoryObjectStore();
        List<Row> rows = await WriteAsync(memory, Days, appendRows: 100, late: 3);
        InFlightStore store = new InFlightStore(memory);
        await using VortexDataset dataset = await VortexDataset.OpenAsync(store, new DatasetOptions { Session = session }, Ct);
        List<PositionedObject> objects = await dataset.ScanBuilder().ObjectsAsync(Ct).ToListAsync(Ct);
        Assert.Equal((Days, 3), (objects.Count(static held => held.Level == 1), objects.Count(static held => held.Level == 0)));

        Assert.Equal(Routes(rows.Where(static r => r.Measure > 0.5)), await RoutesAsync(dataset, static r => r.Measure > 0.5, Ct));
        await dataset.LevelZero.WhenMadeAsync();
        Assert.True(store.MostInFlight >= 8, $"{store.MostInFlight} reads of data objects in flight at most, at {degree} lanes");
        Assert.Equal(Days + 3 + 3, store.DataReads);
        Assert.Equal((3, 0), (dataset.LevelZero.Shredded, dataset.LevelZero.Served));
        Assert.Equal(0, dataset.LeasedObjects);

        Assert.Equal(Routes(rows.Where(static r => r.Measure > 0.5)), await RoutesAsync(dataset, static r => r.Measure > 0.5, Ct));
        Assert.Equal((3, 3), (dataset.LevelZero.Shredded, dataset.LevelZero.Served));
    }

    /// <summary>
    /// The key read of every row of the same objects, at one lane and at two: the walk opens those of level 1 ahead. Stopped
    /// after its first batches, it opened few and gives back those it did not reach.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task AScanOfAKeyOpensItsObjectsAheadButThoseOfLevelZero(int degree)
    {
        await using VortexSession session = VortexSession.Create(options => options.MaxDegreeOfParallelism = degree);
        await using MemoryObjectStore memory = new MemoryObjectStore();
        List<Row> rows = await WriteAsync(memory, Days, appendRows: 100, late: 3);
        InFlightStore stopped = new InFlightStore(memory);
        await using (VortexDataset dataset = await VortexDataset.OpenAsync(stopped, new DatasetOptions { Session = session }, Ct))
        {
            int taken = 0;
            await foreach (string? _ in dataset.Scan<Row>().Select(static r => r.Attributes["route"].AsString()).ToValuesAsync(Ct))
            {
                if (++taken == 450)
                {
                    break;
                }
            }

            Assert.Equal(0, dataset.LeasedObjects);
            Assert.InRange(stopped.DataReads, 3, Days / 2);
        }

        InFlightStore store = new InFlightStore(memory);
        await using (VortexDataset dataset = await VortexDataset.OpenAsync(store, new DatasetOptions { Session = session }, Ct))
        {
            List<string?> read = await dataset.Scan<Row>().Select(static r => r.Attributes["route"].AsString()).ToListAsync(Ct);
            await dataset.LevelZero.WhenMadeAsync();

            Assert.Equal(rows.Select(static r => r.Route).Order(StringComparer.Ordinal), read.Order(StringComparer.Ordinal));
            Assert.True(store.MostInFlight >= 8, $"{store.MostInFlight} reads of data objects in flight at most, at {degree} lanes");
            Assert.Equal(Days + 3 + 3, store.DataReads);
            Assert.Equal(3, dataset.LevelZero.Shredded);
        }
    }

    /// <summary>
    /// The same question cancelled as its twentieth read of an object is served, many others in flight: it ends cancelled, no
    /// object stays leased, and the handle answers it after.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task AQuestionOnAKeyCancelledHalfWayGivesBackWhatItOpenedAhead(int degree)
    {
        await using VortexSession session = VortexSession.Create(options => options.MaxDegreeOfParallelism = degree);
        await using MemoryObjectStore memory = new MemoryObjectStore();
        List<Row> rows = await WriteAsync(memory, Days, appendRows: 100, late: 3);
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        InFlightStore store = new InFlightStore(new CancellingStore(memory, stop, reads: 20));
        await using VortexDataset dataset = await VortexDataset.OpenAsync(store, new DatasetOptions { Session = session }, Ct);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RoutesAsync(dataset, static r => r.Measure > 0.5, stop.Token));
        await dataset.LevelZero.WhenMadeAsync();
        Assert.True(store.MostInFlight >= 8, $"{store.MostInFlight} reads of data objects in flight at most, at {degree} lanes");
        Assert.Equal(0, dataset.LeasedObjects);

        Assert.Equal(Routes(rows.Where(static r => r.Measure > 0.5)), await RoutesAsync(dataset, static r => r.Measure > 0.5, Ct));
    }

    /// <summary>
    /// Eight objects of 20 000 rows whose statistics over their granules answer the rows counted by a key: at one lane and at
    /// two, none is opened, nor opened ahead for a lane that would not take it; under a filter the statistics leave rows of,
    /// each is opened once.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task AnObjectItsStatisticsAnswerIsNotOpenedAhead(int degree)
    {
        await using VortexSession session = VortexSession.Create(options => options.MaxDegreeOfParallelism = degree);
        await using MemoryObjectStore memory = new MemoryObjectStore();
        List<Row> rows = await WriteAsync(memory, 8, appendRows: 10_000, late: 0);
        await using VortexDataset dataset = await VortexDataset.OpenAsync(memory, new DatasetOptions { Session = session }, Ct);

        Assert.Equal(Routes(rows), await RoutesAsync(dataset, null, Ct));
        Assert.Equal(0, dataset.OpenObjects.Opened);
        Assert.Equal(Routes(rows.Where(static r => r.Measure > 0.5)), await RoutesAsync(dataset, static r => r.Measure > 0.5, Ct));
        Assert.Equal(8, dataset.OpenObjects.Opened);
    }

    /// <summary>The rows of <paramref name="dataset"/> that <paramref name="where"/> keeps, every row for null, counted by route.</summary>
    private static async Task<SortedDictionary<string, long>> RoutesAsync(VortexDataset dataset, Func<Probe<Row>, Predicate>? where, CancellationToken cancellationToken)
    {
        Scan<Row> scan = where is null ? dataset.Scan<Row>() : dataset.Scan<Row>().Where(where);
        List<RouteCount> counts = await scan.GroupBy(static r => r.Attributes["route"].AsString()).Select(static g => (g.Key, g.Count()))
            .As<RouteCount>().ToRecordsAsync(cancellationToken).ToListAsync(cancellationToken);
        return new SortedDictionary<string, long>(counts.ToDictionary(static c => c.Route!, static c => c.Count), StringComparer.Ordinal);
    }

    private static SortedDictionary<string, long> Routes(IEnumerable<Row> rows) =>
        new SortedDictionary<string, long>(rows.GroupBy(static r => r.Route).ToDictionary(static g => g.Key, static g => g.LongCount()), StringComparer.Ordinal);

    /// <summary>
    /// The rows of <paramref name="days"/> days, two appends of <paramref name="appendRows"/> each consolidated into an object of
    /// level 1 a day, then of <paramref name="late"/> days more, an append each, left at level 0: a route and a status drawn at
    /// random, keys of the attributes. The objects keep their statistics when they hold rows enough to be answered by them.
    /// </summary>
    private static async Task<List<Row>> WriteAsync(IObjectStore store, int days, int appendRows, int late)
    {
        await using VortexDataset dataset = await VortexDataset.CreateAsync(store, Row.Schema, new DatasetOptions
        {
            Layout = new DatasetLayout
            {
                Partition = LayoutValue.Column(nameof(Row.Day)),
                SortKey = [LayoutValue.Column(nameof(Row.Id))],
                ObjectBytes = 64 << 20,
                MergeFanout = 2,
                CalmAfter = null,
            },
            ContentsObjectBytes = appendRows > 1_000 ? 0 : 1 << 20,
            SheetObjectBytes = appendRows > 1_000 ? 0 : 1 << 20,
        }, Ct);
        Random random = new Random(43);
        List<Row> rows = [];
        for (int day = 0; day < days; day++)
        {
            await AppendAsync(day);
            await AppendAsync(day);
        }

        await dataset.ConsolidateAsync(Ct);
        for (int day = days; day < days + late; day++)
        {
            await AppendAsync(day);
        }

        return rows;

        async Task AppendAsync(int day)
        {
            Row[] batch = [.. Enumerable.Range(0, appendRows).Select(i =>
            {
                string route = $"/r/{random.Next(7)}";
                return new Row(day, rows.Count + i, random.NextDouble(), route, Variant.Object(("route", Variant.From(route)), ("status", Variant.From(200 + random.Next(4)))));
            })];
            rows.AddRange(batch);
            await using ObjectDraft draft = dataset.StartObject();
            await draft.Writer.WriteAsync<Row>(batch, Ct);
            await dataset.AppendAsync(draft, Ct);
        }
    }

    /// <summary>A store that cancels <paramref name="stop"/> as it serves its <paramref name="reads"/>-th read of a data object.</summary>
    private sealed class CancellingStore(IObjectStore inner, CancellationTokenSource stop, int reads) : ForwardingStore(inner)
    {
        private int _served;

        public override async ValueTask<ObjectRead> ReadAsync(string key, long offset, Memory<byte> destination, string? ifToken, CancellationToken cancellationToken)
        {
            await ServedAsync(key);
            return await Inner.ReadAsync(key, offset, destination, ifToken, cancellationToken);
        }

        public override async ValueTask<ObjectRead> ReadTailAsync(string key, Memory<byte> destination, CancellationToken cancellationToken)
        {
            await ServedAsync(key);
            return await Inner.ReadTailAsync(key, destination, cancellationToken);
        }

        private async Task ServedAsync(string key)
        {
            if (key.StartsWith("data/", StringComparison.Ordinal) && Interlocked.Increment(ref _served) == reads)
            {
                await stop.CancelAsync();
            }
        }
    }

    [VortexRecord]
    public partial record struct Row(int Day, long Id, double Measure, string Route, Variant Attributes);

    [VortexRecord]
    public partial record struct RouteCount(string? Route, long Count);
}
