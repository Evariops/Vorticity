// The segments read ahead for every lane of a pass together, a chunk of many splits at a time: how many requests go out
// before an answer comes back, whatever the lanes; the same answers; and nothing kept when a read fails or a reader stops.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Dataset;
using Vorticity.IO;
using Vorticity.Paging;
using Vorticity.Scanning;
using Vorticity.Tests.Dataset;
using Xunit;

namespace Vorticity.Tests.Scan;

public sealed partial class SegmentsAheadTests
{
    // Twenty chunks of 65 536 rows, each of eight splits, read by a request a chunk: the columns read lie in one column's
    // chunks, or in two a request bridges.
    private const int Chunks = 20;
    private const int ChunkRows = 65_536;
    private const int Rows = Chunks * ChunkRows;

    /// <summary>The windows read ahead whatever the lanes, past the one each lane reads.</summary>
    private const int Ahead = 16;

    private static readonly Lazy<Row[]> Written = new Lazy<Row[]>(Values);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// An aggregation under a filter reads a chunk for each of its lanes and sixteen past them before any answer comes back,
    /// whatever its lanes: eight splits read ahead by each made one read, two lanes two requests at a time.
    /// </summary>
    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(4, 4)]
    public async Task AFilteredSumReadsAheadChunksAndNotSplits(int degree, int lanes)
    {
        long expected = Written.Value.Where(r => r.Noise < 1_000).Sum(r => r.Amount);
        Assert.Equal(expected, await InRoundsAsync(degree, [Ahead + lanes, Chunks - Ahead - lanes], scan => scan.Where(r => r.Noise < 1_000).SumAsync(r => r.Amount, Ct)));
    }

    /// <summary>Groups on a sorted key, each range of rows on a lane of its own, read ahead for all of them as any pass does.</summary>
    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public async Task GroupsOnASortedKeyReadAheadOfEveryRange(int degree)
    {
        List<DayTotal> expected = [.. Written.Value.GroupBy(r => r.Day).Select(g => new DayTotal(g.Key, g.Sum(r => r.Amount)))];
        List<DayTotal> read = await InRoundsAsync(
            degree,
            [Ahead + degree, Chunks - Ahead - degree],
            async scan =>
            {
                List<DayTotal> groups = [];
                await foreach (DayTotal group in scan.GroupBy(r => r.Day).Select(g => (g.Key, g.Sum(r => r.Amount))).As<DayTotal>().ToRecordsAsync(Ct))
                {
                    groups.Add(group);
                }

                return groups;
            });
        Assert.Equal(expected, read);
    }

    /// <summary>A filtered count reads as many chunks ahead as were reserved, not as many splits.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task AFilteredCountReadsAheadChunksAndNotSplits(int degree)
    {
        long expected = Written.Value.LongCount(r => r.Noise < 1_000);
        Assert.Equal(expected, await InRoundsAsync(degree, [Ahead, Chunks - Ahead], scan => scan.Where(r => r.Noise < 1_000).CountAsync(Ct)));
    }

    /// <summary>
    /// A scan of rows reads its first chunk alone, then further as its consumer takes batches: sixteen chunks are in flight by
    /// the end of the first, and a consumer that stops at its first batch asked for one.
    /// </summary>
    [Fact]
    public async Task AScanOfRowsReadsItsFirstChunkAloneThenAhead()
    {
        long expected = Written.Value.Where(r => r.Noise < 1_000).Sum(r => r.Amount);
        Assert.Equal(expected, await InRoundsAsync(1, [1, Ahead - 1, Chunks - Ahead], scan => TotalAsync(scan.Where(r => r.Noise < 1_000), int.MaxValue)));
        Assert.True(await InRoundsAsync(1, [1], async scan => await TotalAsync(scan.Where(r => r.Noise < 1_000), 1)) > 0);
    }

    /// <summary>The rows a caller names are read at once, a request a chunk that holds one, and in their order.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task RowsTakenAcrossChunksAreReadAtOnce(int degree)
    {
        long[] rows = [.. Enumerable.Range(0, 12).Select(i => (i * 100_003L) + 7)];
        List<Row> expected = [.. rows.Select(row => Written.Value[row])];
        List<Row> read = await InRoundsAsync(
            degree,
            [rows.Select(row => row / ChunkRows).Distinct().Count()],
            async scan =>
            {
                List<Row> taken = [];
                await foreach (Row row in scan.Rows(rows).ToRecordsAsync(Ct))
                {
                    taken.Add(row);
                }

                return taken;
            });
        Assert.Equal(expected, read);
    }

    /// <summary>
    /// A read that fails once is no failure of the pass: the lane that needed it reads it itself. One that fails every time
    /// is the pass's failure, and either way nothing is held after.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task AReadAheadThatFailsIsTheLanesToRead(int degree)
    {
        long expected = Written.Value.Where(r => r.Noise < 1_000).Sum(r => r.Amount);
        await using MemoryObjectStore memory = new MemoryObjectStore();
        await WriteAsync(memory);
        foreach (int failures in new[] { 1, 3, int.MaxValue })
        {
            await using FailingStore store = new FailingStore(memory);
            await using VortexSession session = Session(store, degree);
            await using (VortexFile file = await session.OpenAsync("mem://t/rows.vortex", cancellationToken: Ct))
            {
                store.Fail(after: 5, failures);
                ValueTask<long> sum = file.Scan<Row>().Where(r => r.Noise < 1_000).SumAsync(r => r.Amount, Ct);
                if (failures == int.MaxValue)
                {
                    await Assert.ThrowsAsync<System.IO.IOException>(async () => await sum);
                }
                else
                {
                    Assert.Equal(expected, await sum);
                }
            }

            Assert.Equal(0, session.Options.MemoryBudget!.ReservedBytes);
        }
    }

    /// <summary>A consumer that stops, or a token cancelled, with reads on their way: the scan ends, and nothing is held after.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task AScanLeftWithReadsOnTheirWayHoldsNothing(int degree)
    {
        await using MemoryObjectStore memory = new MemoryObjectStore();
        await WriteAsync(memory);
        await using RoundStore store = new RoundStore(memory);
        await using VortexSession session = Session(store, degree);
        await using (VortexFile file = await session.OpenAsync("mem://t/rows.vortex", cancellationToken: Ct))
        {
            using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            store.Holding = true;
            Task<long> sum = file.Scan<Row>().Where(r => r.Noise < 1_000).SumAsync(r => r.Amount, stop.Token).AsTask();
            await store.ReleaseAsync(1, Ct);
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sum);
            store.Holding = false;

            // The first batches in, sixteen chunks asked for past them, and the consumer leaves.
            Assert.True(await TotalAsync(file.Scan<Row>(), 12) > 0);
        }

        Assert.Equal(0, session.Options.MemoryBudget!.ReservedBytes);
    }

    /// <summary>
    /// The windows of a file whose columns take a few bytes a chunk are not read one by one: their batches read many of them
    /// along, in fewer requests than there are chunks.
    /// </summary>
    [Fact]
    public async Task SmallChunksAreReadAlongAndNotOneByOne()
    {
        await using MemoryObjectStore memory = new MemoryObjectStore();
        await WriteAsync(memory, chunkRows: 8_192);
        await using CountingObjectStore store = new CountingObjectStore(memory);
        await using VortexSession session = Session(store, degree: 1);
        await using VortexFile file = await session.OpenAsync("mem://t/rows.vortex", cancellationToken: Ct);
        long before = store.CountOf(ObjectOperation.Read);
        Assert.Equal(Written.Value.Sum(r => (long)r.Day), await file.Scan<Row>().Where(r => r.Day >= 0).SumAsync(r => r.Day, Ct));
        Assert.InRange(store.CountOf(ObjectOperation.Read) - before, 0, Rows / 8_192 / 4);
    }

    /// <summary>
    /// The reads ahead of two lanes, one of which came to its rows and neither of which read them: every block they brought,
    /// or were bringing, is given back at their end, and those of the windows a lane left behind as it leaves them.
    /// </summary>
    [Fact]
    public async Task WhatNoLaneTookIsGivenBack()
    {
        await using MemoryObjectStore memory = new MemoryObjectStore();
        await WriteAsync(memory);
        // Without the session's cache, which holds the blocks it is given.
        await using VortexSession session = VortexSession.Create(options =>
        {
            options.SegmentCache = new SegmentCache(0);
            options.ObjectStores.Add("mem://t", memory);
        });
        await using VortexFile file = await session.OpenAsync("mem://t/rows.vortex", cancellationToken: Ct);
        QueryMemoryBudget budget = Budgets.Of(256L << 20, process: null);
        using Work question = budget.Engine.Begin(budget.Ceiling);
        RowRange[] ranges = [new RowRange(0, Rows / 2), new RowRange(Rows / 2, Rows)];
        SegmentsAhead reads = file.ScanBuilder().Project(nameof(Row.Amount)).WithWork(question).ReadsAhead(ranges, lanes: 2, places: 4, live: null, pool: null, Ct)!;
        await using (reads)
        {
            // The window the first lane came to and four ahead, then as many once it left three behind.
            SegmentsAhead.Range lane = reads.Of(ranges[0])!;
            lane.Enter(new RowRange(0, 8_192));
            long five = await SettledAsync();
            Assert.InRange(five, 5 * ChunkRows * 20 / 8, long.MaxValue);
            RowRange further = new RowRange(3 * ChunkRows, (3 * ChunkRows) + 8_192);
            lane.Enter(further);
            Assert.InRange(await SettledAsync(), five + 1, long.MaxValue);
            lane.Past(further, delivered: 1);
            Assert.Equal(five, await SettledAsync());
        }

        Assert.Equal(0, question.Taken);

        // What the blocks hold once the reads begun have landed.
        async Task<long> SettledAsync()
        {
            foreach (SegmentsAhead.Held held in ranges.SelectMany(range => reads.Of(range)!.Windows).SelectMany(window => window.Needs))
            {
                if (Volatile.Read(ref held.Landing) is { } landing)
                {
                    await landing.Task.WaitAsync(Ct);
                }
            }

            return question.Rooms.Sum(static room => room.Out);
        }
    }

    /// <summary>
    /// A range of a dataset's object of which it reads the granules alone: those of a chunk are read together, for a sum on
    /// one lane as on several, and for rows whose filter the zones prove, which a batch takes several zones of; those of
    /// four chunks too for a sum, and after the first for rows. The first request opens the object.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task TheGranulesOfAChunkAreReadTogether(int degree)
    {
        await using MemoryObjectStore memory = new MemoryObjectStore();
        await using RoundStore store = new RoundStore(memory);
        await using VortexSession session = Session(store, degree);
        await using VortexDataset dataset = await VortexDataset.CreateAsync(
            memory, Row.Schema, new DatasetOptions { Session = session, Layout = new DatasetLayout { SortKey = [LayoutValue.Column(nameof(Row.Day))] } }, Ct);
        await using (ObjectDraft draft = dataset.StartObject())
        {
            await draft.Writer.WriteAsync<Row>(Written.Value, Ct);
            await dataset.AppendAsync(draft, Ct);
        }

        foreach ((int from, int to, int[] summed, int[] listed) in ((int, int, int[], int[])[])[(30, 38, [1, 1], [1, 2]), (3, 250, [1, 4], [1, 1, 2])])
        {
            Row[] within = [.. Written.Value.Where(r => r.Day >= from && r.Day < to)];
            Assert.Equal(within.Sum(r => r.Amount), await AskAsync(summed, async scan => await scan.SumAsync(r => r.Amount, Ct)));
            Assert.Equal(within, await AskAsync(listed, async scan => await scan.ToRecordsAsync(Ct).ToListAsync(Ct)));

            // A handle of its own each time, and the bytes read before forgotten.
            async Task<T> AskAsync<T>(int[] rounds, Func<Scan<Row>, Task<T>> ask)
            {
                await using VortexDataset read = await VortexDataset.OpenAsync(store, new DatasetOptions { Session = session }, Ct);
                return await store.RoundsAsync(() => ask(read.Scan<Row>().Where(r => r.Day >= from & r.Day < to)), rounds, Ct);
            }
        }
    }

    /// <summary>What <paramref name="ask"/> answers over a store that holds its requests in rounds of <paramref name="sizes"/>; nothing held after.</summary>
    private static async Task<T> InRoundsAsync<T>(int degree, int[] sizes, Func<Scan<Row>, ValueTask<T>> ask)
    {
        await using MemoryObjectStore memory = new MemoryObjectStore();
        await WriteAsync(memory);
        await using RoundStore store = new RoundStore(memory);
        await using VortexSession session = Session(store, degree);
        T answer;
        await using (VortexFile file = await session.OpenAsync("mem://t/rows.vortex", cancellationToken: Ct))
        {
            answer = await store.RoundsAsync(() => ask(file.Scan<Row>()).AsTask(), sizes, Ct);
        }

        Assert.Equal(0, session.Options.MemoryBudget!.ReservedBytes);
        return answer;
    }

    /// <summary>The sum of the amounts of the first <paramref name="batches"/> batches.</summary>
    private static async ValueTask<long> TotalAsync(Scan<Row> scan, int batches)
    {
        long total = 0;
        await foreach (RecordBatch batch in scan.ToBatchesAsync(Ct))
        {
            using (batch)
            {
                foreach (long amount in batch.Column(2).AsPrimitive<long>().Values)
                {
                    total += amount;
                }
            }

            if (--batches == 0)
            {
                break;
            }
        }

        return total;
    }

    private static VortexSession Session(IObjectStore store, int degree) => VortexSession.Create(options =>
    {
        options.MaxDegreeOfParallelism = degree;
        options.MemoryBudget = Budgets.Of(1L << 30);
        options.ObjectStores.Add("mem://t", store);
    });

    private static async Task WriteAsync(MemoryObjectStore store, int chunkRows = ChunkRows)
    {
        await using VortexSession session = Session(store, degree: 4);
        await using VortexFileWriter writer = session.CreateWriter<Row>(
            "mem://t/rows.vortex", new VortexWriteOptions { RowBlockSize = 8_192, ChunkTargetBytes = chunkRows == ChunkRows ? 1 << 20 : 1 });
        await writer.WriteAsync<Row>(Written.Value, Ct);
        await writer.CompleteAsync(Ct);
    }

    /// <summary>A day that grows with the rows, a value in no order no zone bounds, and an amount.</summary>
    private static Row[] Values()
    {
        Row[] rows = new Row[Rows];
        for (int row = 0; row < Rows; row++)
        {
            ulong mix = (ulong)(row + 1) * 0x9E37_79B9_7F4A_7C15UL;
            mix ^= mix >> 31;
            mix *= 0xBF58_476D_1CE4_E5B9UL;
            rows[row] = new Row(row / 5_000, (int)((mix >> 33) % 1_000_000), (long)((mix >> 12) % 1_000_000));
        }

        return rows;
    }

    /// <summary>A store whose reads fail, some of them, once told so.</summary>
    private sealed class FailingStore(IObjectStore inner) : ForwardingStore(inner)
    {
        private readonly Lock _gate = new Lock();
        private readonly List<(long Start, long End)> _refused = [];
        private int _after = int.MaxValue;
        private int _failures;

        /// <summary>
        /// Has the reads past the next <paramref name="after"/> fail, <paramref name="failures"/> of them, each of bytes of its
        /// own: a lane that reads again what a read ahead failed on gets it. Every read when they are <see cref="int.MaxValue"/>.
        /// </summary>
        internal void Fail(int after, int failures)
        {
            _failures = failures;
            Volatile.Write(ref _after, after);
        }

        private bool Refuses(long start, long end)
        {
            if (Volatile.Read(ref _after) == int.MaxValue || Interlocked.Decrement(ref _after) >= 0)
            {
                return false;
            }

            lock (_gate)
            {
                if (_failures == int.MaxValue)
                {
                    return true;
                }

                if (_failures == 0 || _refused.Exists(range => start < range.End && range.Start < end))
                {
                    return false;
                }

                _failures--;
                _refused.Add((start, end));
                return true;
            }
        }

        public override async ValueTask<ObjectRead> ReadAsync(
            string key, long offset, Memory<byte> destination, string? ifToken, CancellationToken cancellationToken)
        {
            await Task.Yield();
            if (Refuses(offset, offset + destination.Length))
            {
                throw new System.IO.IOException(string.Create(CultureInfo.InvariantCulture, $"The store refused the read at {offset}."));
            }

            return await Inner.ReadAsync(key, offset, destination, ifToken, cancellationToken);
        }
    }

    [VortexRecord]
    public partial record struct Row(int Day, int Noise, long Amount);

    [VortexRecord]
    public partial record struct DayTotal(int Day, long Total);
}
