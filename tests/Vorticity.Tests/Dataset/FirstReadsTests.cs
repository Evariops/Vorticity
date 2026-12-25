using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Dataset;
using Vorticity.IO;
using Xunit;

namespace Vorticity.Tests.Dataset;

/// <summary>
/// What a question reads first of each object it opens ahead (<see cref="ObjectOpener"/>): over objects whose columns lie past the
/// tail their open reads, one round of opens and one of reads for all of them, whatever the lanes; and the answers those of the rows.
/// </summary>
public sealed partial class FirstReadsTests
{
    private const int Objects = 12;
    private const int ObjectRows = 30_000;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A record of a dataset whose objects are larger than their tail: two columns no encoding shortens.</summary>
    [VortexRecord]
    public partial record struct Reading(long Value, int Service, long Padding);

    /// <summary>The rows of a service.</summary>
    [VortexRecord]
    public partial record struct OfService(int Service, long Rows);

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    public async Task AQuestionReadsWhatItAsksOfEveryObjectInOneRound(int degree)
    {
        await using MemoryObjectStore store = new MemoryObjectStore();
        Reading[] rows = await WriteAsync(store);
        long half = long.MaxValue / 2;
        await AskedAsync(store, degree, d => d.Scan<Reading>().Where(r => r.Value < half).CountAsync(Ct).AsTask(), rows.Count(r => r.Value < half), [Objects, Objects]);
        await AskedAsync(store, degree, d => d.Scan<Reading>().Where(r => r.Value < half).SumAsync(r => r.Service, Ct).AsTask(), rows.Where(r => r.Value < half).Sum(r => (long)r.Service), [Objects, Objects]);
        await AskedAsync(
            store, degree,
            async d => (await d.Scan<Reading>().Where(r => r.Value < half).GroupBy(r => r.Service).Select(g => (g.Key, g.Count())).As<OfService>().ToRecordsAsync(Ct).ToListAsync(Ct)).Sum(g => g.Rows * (g.Service + 1L)),
            rows.Where(r => r.Value < half).Sum(r => r.Service + 1L), [Objects, Objects]);

        // These may stop at any object, and open and read a few more ahead each time they come back for one.
        await AskedAsync(store, degree, async d => await d.Scan<Reading>().Where(r => r.Service == 7).MinAsync(r => r.Padding, Ct), rows.Where(r => r.Service == 7).Min(r => r.Padding), sizes: null);
        await AskedAsync(store, degree, async d => await d.Scan<Reading>().Where(r => r.Service == 7).ToRecordsAsync(Ct).CountAsync(Ct), rows.Count(r => r.Service == 7), sizes: null);
        await AskedAsync(store, degree, async d => await d.Scan<Reading>().Where(r => r.Service == 70).AnyAsync(Ct) ? 1 : 0, 0, sizes: null);
    }

    /// <summary>A session whose cache would let go of what is read ahead before a lane comes to it asks nothing twice.</summary>
    [Fact]
    public async Task ASmallCacheHasNothingReadAheadOfTheLanes()
    {
        await using MemoryObjectStore store = new MemoryObjectStore();
        Reading[] rows = await WriteAsync(store);
        await using VortexSession session = VortexSession.Create(o => (o.MaxDegreeOfParallelism, o.SegmentCache) = (2, new SegmentCache(1L << 20)));
        await using CountingObjectStore counted = new CountingObjectStore(store);
        await using VortexDataset dataset = await VortexDataset.OpenAsync(counted, Options(session), Ct);
        await dataset.Snapshot.ReadRootsAsync(Ct);
        long before = counted.Requests;
        Assert.Equal(rows.Count(r => r.Service < 25), await dataset.Scan<Reading>().Where(r => r.Service < 25 && r.Value != 0).CountAsync(Ct));
        Assert.Equal(2 * Objects, counted.Requests - before);
    }

    /// <summary>A record of a dataset sorted by time, whose objects of more than a granule say where each granule of a chunk lies.</summary>
    [VortexRecord]
    public partial record struct Sale(DateTime At, double Price);

    /// <summary>
    /// A count asked again, of objects whose segments the cache holds, finds nothing to read ahead before it makes what a read
    /// ahead takes: a plan of its granules, a reservation and two sets of requests a split took 25 KB an object, where the
    /// count takes 4.
    /// </summary>
    [Fact]
    public async Task ACountAskedAgainMakesNothingToReadAhead()
    {
        await using MemoryObjectStore store = new MemoryObjectStore();
        DatasetLayout byTime = new DatasetLayout { SortKey = [LayoutValue.Column(nameof(Sale.At))] };
        DateTime start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        Random random = new Random(26);
        int expected = 0;
        await using (VortexDataset written = await VortexDataset.CreateAsync(store, Sale.Schema, new DatasetOptions { Layout = byTime }, Ct))
        {
            for (int o = 0; o < Objects; o++)
            {
                Sale[] sales = [.. Enumerable.Range(0, 40_000).Select(i => new Sale(start.AddHours(o).AddMilliseconds(i), Math.Round(random.NextDouble() * 100, 2)))];
                expected += sales.Count(s => s.Price < 50);
                await using ObjectDraft draft = written.StartObject();
                await draft.Writer.WriteAsync<Sale>(sales, Ct);
                await written.AppendAsync(draft, Ct);
            }
        }

        await using VortexSession session = VortexSession.Create(o => (o.MaxDegreeOfParallelism, o.SegmentCache) = (1, new SegmentCache(64L << 20)));
        await using CountingObjectStore counted = new CountingObjectStore(store);
        await using VortexDataset dataset = await VortexDataset.OpenAsync(
            counted, new DatasetOptions { Layout = byTime, CostProfile = CostProfile.Memory, Session = session }, Ct);
        long least = long.MaxValue;
        for (int i = 0; i < 12; i++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            int thread = Environment.CurrentManagedThreadId;
            Assert.Equal(expected, await dataset.Scan<Sale>().Where(s => s.Price < 50).CountAsync(Ct));
            least = i > 1 && Environment.CurrentManagedThreadId == thread ? Math.Min(least, GC.GetAllocatedBytesForCurrentThread() - before) : least;
        }

        Assert.True(least < Objects * (8L << 10), $"{least:N0} bytes for a count of {Objects} objects asked again");
    }

    private static async Task AskedAsync(MemoryObjectStore store, int degree, Func<VortexDataset, Task<long>> ask, long expected, int[]? sizes)
    {
        await using VortexSession session = VortexSession.Create(o => (o.MaxDegreeOfParallelism, o.SegmentCache) = (degree, new SegmentCache(64L << 20)));
        await using RoundStore rounds = new RoundStore(store);
        await using VortexDataset dataset = await VortexDataset.OpenAsync(rounds, Options(session), Ct);
        await dataset.Snapshot.ReadRootsAsync(Ct);
        Assert.Equal(expected, await (sizes is null ? ask(dataset) : rounds.RoundsAsync(() => ask(dataset), sizes, Ct)));

        // Asked again, it finds them held.
        Assert.Equal(expected, await ask(dataset));
    }

    private static async Task<Reading[]> WriteAsync(MemoryObjectStore store)
    {
        Random random = new Random(26);
        Reading[] rows = [.. Enumerable.Range(0, Objects * ObjectRows).Select(_ => new Reading(random.NextInt64(), random.Next(0, 50), random.NextInt64()))];
        await using VortexDataset written = await VortexDataset.CreateAsync(store, Reading.Schema, new DatasetOptions { CostProfile = CostProfile.Remote }, Ct);
        for (int o = 0; o < Objects; o++)
        {
            await using ObjectDraft draft = written.StartObject();
            await draft.Writer.WriteAsync<Reading>(rows.AsSpan(o * ObjectRows, ObjectRows), Ct);
            await written.AppendAsync(draft, Ct);
        }

        return rows;
    }

    private static DatasetOptions Options(VortexSession session) => new DatasetOptions { CostProfile = CostProfile.Remote, Session = session };
}
