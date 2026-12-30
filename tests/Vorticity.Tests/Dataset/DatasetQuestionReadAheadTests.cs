// A question of one lane over many small objects of level 0 opens them ahead of its turn, side by side, where it waited for
// each before; it opens none that its entries settle, and gives back those it opened ahead and did not reach.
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

public sealed partial class DatasetQuestionReadAheadTests
{
    private const int Objects = 40;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A count over forty objects at a degree of one reads several of them at once, and answers as LINQ does.</summary>
    [Fact]
    public async Task ACountOfOneLaneReadsItsObjectsSideBySide()
    {
        (InFlightStore store, VortexDataset dataset, List<Row> rows) = await CreateAsync();
        await using (dataset)
        {
            long count = await dataset.Scan<Row>().Where(r => r.Measure > 0.5).CountAsync(Ct);

            Assert.Equal(rows.LongCount(r => r.Measure > 0.5), count);
            Assert.True(store.MostInFlight > 1, $"{store.MostInFlight} reads of data objects in flight at most");
            Assert.Equal(0, dataset.LeasedObjects);
        }
    }

    /// <summary>A read of every row reads several objects at once too, and returns every row.</summary>
    [Fact]
    public async Task AScanOfOneLaneReadsItsObjectsSideBySide()
    {
        (InFlightStore store, VortexDataset dataset, List<Row> rows) = await CreateAsync();
        await using (dataset)
        {
            List<Row> read = await dataset.Scan<Row>().ToRecordsAsync(Ct).ToListAsync(Ct);

            Assert.Equal(rows.OrderBy(r => r.Sequence), read.OrderBy(r => r.Sequence));
            Assert.True(store.MostInFlight > 1, $"{store.MostInFlight} reads of data objects in flight at most");
            Assert.Equal(0, dataset.LeasedObjects);
        }
    }

    /// <summary>A count of every row, which the objects' entries settle, opens none of them.</summary>
    [Fact]
    public async Task ACountTheEntriesSettleOpensNoObject()
    {
        (InFlightStore store, VortexDataset dataset, List<Row> rows) = await CreateAsync();
        await using (dataset)
        {
            long before = store.DataReads;
            Assert.Equal(rows.Count, await dataset.ScanBuilder().CountAsync(Ct));
            Assert.Equal(before, store.DataReads);
        }
    }

    /// <summary>A scan that stops after its first object's rows gives back what it opened ahead, and opens few.</summary>
    [Fact]
    public async Task AScanStoppedEarlyGivesBackWhatItOpenedAhead()
    {
        (InFlightStore store, VortexDataset dataset, _) = await CreateAsync();
        await using (dataset)
        {
            long before = store.DataReads;
            int taken = 0;
            await foreach (RecordBatch batch in dataset.ScanBuilder().WithOptions(new ScanOptions { DegreeOfParallelism = 1 }, keepEncodings: false).ExecuteAsync(Ct))
            {
                if (++taken == 3)
                {
                    break;
                }
            }

            Assert.Equal(0, dataset.LeasedObjects);
            Assert.True(store.DataReads - before < Objects / 2, $"{store.DataReads - before} reads of data objects for three batches");
        }
    }

    /// <summary>
    /// A count at eight lanes opens its objects ahead as one at one lane does, more at once than its lanes: each lane opened
    /// its object holding its lane, eight opens at once at most, and 4.7 s where one lane took 0.4 s over 1 712 objects.
    /// </summary>
    [Fact]
    public async Task ACountOfEightLanesOpensMoreObjectsAtOnceThanItsLanes()
    {
        await using VortexSession session = VortexSession.Create(options => options.MaxDegreeOfParallelism = 8);
        (InFlightStore store, VortexDataset dataset, List<Row> rows) = await CreateAsync(session);
        await using (dataset)
        {
            long count = await dataset.Scan<Row>().Where(r => r.Measure > 0.5).CountAsync(Ct);

            Assert.Equal(rows.LongCount(r => r.Measure > 0.5), count);
            Assert.True(store.MostInFlight > 8, $"{store.MostInFlight} reads of data objects in flight at most, at eight lanes");
            Assert.Equal(0, dataset.LeasedObjects);
        }
    }

    /// <summary>
    /// A read of every row at eight lanes opens its objects ahead too: it opened them one after the other, its lanes decoding
    /// an object's splits, two in flight at most with the next object's prefetch.
    /// </summary>
    [Fact]
    public async Task AScanOfEightLanesOpensItsObjectsAhead()
    {
        await using VortexSession session = VortexSession.Create(options => options.MaxDegreeOfParallelism = 8);
        (InFlightStore store, VortexDataset dataset, List<Row> rows) = await CreateAsync(session);
        await using (dataset)
        {
            List<Row> read = await dataset.Scan<Row>().ToRecordsAsync(Ct).ToListAsync(Ct);

            Assert.Equal(rows.OrderBy(r => r.Sequence), read.OrderBy(r => r.Sequence));
            Assert.True(store.MostInFlight > 2, $"{store.MostInFlight} reads of data objects in flight at most, at eight lanes");
            Assert.Equal(0, dataset.LeasedObjects);
        }
    }

    /// <summary>
    /// An aggregation whose lanes take a piece an object opens the objects of the pieces ahead of its lanes, as many at once
    /// as the session reads: at two lanes it had two opens in flight, each lane opening its object as it took its piece.
    /// Sealed or not, the answer is LINQ's and no object stays leased.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnAggregationOfTwoLanesOpensThePiecesObjectsAhead(bool encrypted)
    {
        using VortexKeyring keyring = Sealing.SealedObjects.Keyring();
        await using VortexSession session = VortexSession.Create(options =>
        {
            options.MaxDegreeOfParallelism = 2;
            if (encrypted)
            {
                options.Keyring = keyring;
            }
        });
        (InFlightStore store, VortexDataset dataset, List<Row> rows) = await CreateAsync(session, encrypted);
        await using (dataset)
        {
            Dictionary<string, long> counts = (await dataset.Scan<Row>().Where(r => r.Measure > 0.5)
                .GroupBy(r => r.Service).Select(g => (g.Key, g.Count())).As<ServiceCount>().ToRecordsAsync(Ct).ToListAsync(Ct))
                .ToDictionary(c => c.Service, c => c.Count);

            Assert.Equal(rows.Where(r => r.Measure > 0.5).GroupBy(r => r.Service).ToDictionary(g => g.Key, g => g.LongCount()), counts);
            Assert.True(store.MostInFlight >= 8, $"{store.MostInFlight} reads of data objects in flight at most, at two lanes");
            Assert.Equal(0, dataset.LeasedObjects);
        }
    }

    /// <summary>
    /// A read of the rows of one object, which come in some seventeen requests, has more of them in flight than its lanes
    /// decode, at one lane as at four, and returns every row in order; one that stops at its first batch asked for no more
    /// than its lanes decode, two at least.
    /// </summary>
    [Theory]
    [InlineData(1, true)]
    [InlineData(4, true)]
    [InlineData(1, false)]
    [InlineData(4, false)]
    public async Task AReadOfRowsReadsFurtherThanItsLanesDecode(int degree, bool filtered)
    {
        await using VortexSession session = VortexSession.Create(options => options.MaxDegreeOfParallelism = degree);
        InFlightStore store = new InFlightStore(new MemoryObjectStore { CostProfile = CostProfile.Remote });
        Random random = new Random(degree);
        Sample[] rows = [.. Enumerable.Range(0, 40 * 8_192).Select(i => new Sample(i, random.NextDouble(), random.NextDouble()))];
        await using (VortexDataset written = await VortexDataset.CreateAsync(store, Sample.Schema, new DatasetOptions
        {
            Session = session,
            Layout = new DatasetLayout { SortKey = [LayoutValue.Column(nameof(Sample.Id))], ObjectBytes = 256 << 20, CalmAfter = null },
            Write = new VortexWriteOptions { RowBlockSize = 8_192 },
            ChunkBytes = 64 << 10,
            ContentsObjectBytes = 0,
        }, Ct))
        {
            await using ObjectDraft draft = written.StartObject();
            await draft.Writer.WriteAsync<Sample>(rows, Ct);
            await written.AppendAsync(draft, Ct);
        }

        double least = filtered ? 0.5 : -1;
        long before = store.DataReads;
        await ScanAsync(async scan =>
        {
            await foreach (RecordBatch batch in scan.ToBatchesAsync(Ct))
            {
                batch.Dispose();
                break;
            }
        });
        long first = store.DataReads - before;
        int early = store.MostInFlight;

        await ScanAsync(async scan =>
        {
            using IEnumerator<Sample> expected = rows.Where(s => s.First > least).GetEnumerator();
            await foreach (Sample read in scan.ToRecordsAsync(Ct))
            {
                Assert.True(expected.MoveNext());
                Assert.Equal(expected.Current, read);
            }

            Assert.False(expected.MoveNext());
        });
        int decoded = Math.Max(degree, 2);
        Assert.True(first <= 1 + decoded, $"{first} reads of the object, its open's among them, for a first batch");
        Assert.True(early <= decoded, $"{early} reads in flight at most for a first batch");
        Assert.True(store.MostInFlight > decoded, $"{store.MostInFlight} reads in flight at most for every row, at {degree} lanes");

        // The rows kept, asked of a session of its own, which holds nothing the reads before it read.
        async Task ScanAsync(Func<Scan<Sample>, Task> read)
        {
            await using VortexSession cold = VortexSession.Create(options => options.MaxDegreeOfParallelism = degree);
            await using VortexDataset dataset = await VortexDataset.OpenAsync(store, new DatasetOptions { Session = cold }, Ct);
            await read(dataset.Scan<Sample>().Where(s => s.First > least));
            Assert.Equal(0, dataset.LeasedObjects);
        }
    }

    /// <summary>
    /// A read in key order, whose merge needs the first rows of every object before it gives one, opens them ahead of the
    /// merge, side by side; stopped at its first batch, it gives back those the merge did not take.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AReadInKeyOrderOpensItsObjectsAhead(bool descending)
    {
        (InFlightStore store, VortexDataset dataset, List<Row> rows) = await CreateAsync();
        await using (dataset)
        {
            List<Row> read = await (descending ? dataset.Scan<Row>().OrderByDescending(r => r.Service) : dataset.Scan<Row>().OrderBy(r => r.Service))
                .ToRecordsAsync(Ct).ToListAsync(Ct);

            IEnumerable<string> services = rows.Select(r => r.Service).Order(StringComparer.Ordinal);
            Assert.Equal(descending ? services.Reverse() : services, read.Select(r => r.Service));
            Assert.Equal(rows.OrderBy(r => r.Sequence), read.OrderBy(r => r.Sequence));
            Assert.True(store.MostInFlight > 2, $"{store.MostInFlight} reads of data objects in flight at most");
            Assert.Equal(0, dataset.LeasedObjects);

            await foreach (RecordBatch batch in dataset.ScanBuilder().InKeyOrder(nameof(Row.Service), descending).ExecuteAsync(Ct))
            {
                Assert.True(batch.RowCount > 0);
                break;
            }

            Assert.Equal(0, dataset.LeasedObjects);
        }
    }

    /// <summary>
    /// The greatest of a float, whose NaN no bound tells of, so that every object is read, and the best rows of a filter, which
    /// an object's bound may not be one of: the objects are read side by side after the first, and the rows are LINQ's.
    /// </summary>
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task ATopReadsItsObjectsSideBySide(bool filtered, bool descending)
    {
        (InFlightStore store, VortexDataset dataset, List<Row> rows) = await CreateAsync();
        await using (dataset)
        {
            // Rarely true, so that the first objects set no edge that ends the walk.
            Vorticity.Scan<Row> scan = filtered ? dataset.Scan<Row>().Where(r => r.Service == "svc-3") : dataset.Scan<Row>();
            IEnumerable<Row> kept = filtered ? rows.Where(r => r.Service == "svc-3") : rows;
            List<Best> top = await (descending ? scan.OrderByDescending(r => r.Measure) : scan.OrderBy(r => r.Measure))
                .Select(r => (r.Sequence, r.Measure)).Take(60).As<Best>().ToRecordsAsync(Ct).ToListAsync(Ct);

            Assert.Equal(
                (descending ? kept.OrderByDescending(r => r.Measure) : kept.OrderBy(r => r.Measure)).Take(60).Select(r => new Best(r.Sequence, r.Measure)), top);
            Assert.True(store.MostInFlight > 2, $"{store.MostInFlight} reads of data objects in flight at most");
            Assert.Equal(0, dataset.LeasedObjects);
        }
    }

    private static async Task<(InFlightStore Store, VortexDataset Dataset, List<Row> Rows)> CreateAsync(VortexSession? session = null, bool encrypted = false)
    {
        InFlightStore store = new InFlightStore(new MemoryObjectStore());
        session ??= VortexSession.Default;
        VortexDataset dataset = await VortexDataset.CreateAsync(store, Row.Schema, new DatasetOptions
        {
            Session = session,
            Encrypted = encrypted,
            Layout = new DatasetLayout
            {
                Partition = LayoutValue.Column(nameof(Row.Day)),
                SortKey = [LayoutValue.Column(nameof(Row.Service))],
                ObjectBytes = 64 << 20,
                MergeFanout = 64,
                CalmAfter = null,
            },
            ContentsObjectBytes = 0,
        }, Ct);
        Random random = new Random(29);
        List<Row> rows = [];
        for (int a = 0; a < Objects; a++)
        {
            Row[] batch = [.. Enumerable.Range(0, 50).Select(i => new Row(0, $"svc-{random.Next(0, 8)}", rows.Count + i, random.NextDouble()))];
            rows.AddRange(batch);
            await using ObjectDraft draft = dataset.StartObject();
            await draft.Writer.WriteAsync<Row>(batch, Ct);
            await dataset.AppendAsync(draft, Ct);
        }

        // A handle that starts cold, every object to open from the store.
        await using (dataset)
        {
        }

        return (store, await VortexDataset.OpenAsync(store, new DatasetOptions { Session = session }, Ct), rows);
    }

    [VortexRecord]
    public partial record struct Row(int Day, string Service, long Sequence, double Measure);

    [VortexRecord]
    public partial record struct Sample(long Id, double First, double Second);

    [VortexRecord]
    public partial record struct ServiceCount(string Service, long Count);

    [VortexRecord]
    public partial record struct Best(long Sequence, double Measure);
}
