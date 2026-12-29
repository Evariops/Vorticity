// What a group by asks of an object store, counted rather than timed: its requests, which the store
// bills, and its dependent steps, the requests that found none in flight, each a round trip the
// query waited on before it could ask for more. On a store at 50 ms a round trip, a query's steps
// times 50 ms is most of its time; on a local file both are invisible to a timer.
//
// RATCHETS, like RoundTripCountTests, set at the counts: a change that adds a request or a step says
// which, and why, in its commit.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Buffers;
using Vorticity.IO;
using Vorticity.Serialization.Schemas;
using Xunit;

namespace Vorticity.Tests.IO;

/// <summary>Counts the requests and the dependent steps of group-by queries over a file read through a counting source.</summary>
public sealed partial class GroupRoundTripTests
{
    private const int Rows = 200_000;

    /// <summary>A query, its degree, and the requests and steps it may cost; steps are held at one lane alone.</summary>
    /// <remarks>
    /// Measured on 2026-10-06: 25 chunks read in 22 requests, the
    /// reader joining neighbours, at any degree. The steps are not exact: the scan reads ahead, and
    /// whether a read joins the step of the one before or opens the next depends on which timer of
    /// the source fires first. Measured 8 to 11 at one lane, at 20 ms a request as at 50, and a
    /// regression that waits on the store a batch more than now adds some twenty. At four lanes, 5
    /// or 6, which the lanes' interleaving decides, so not held.
    /// <para>
    /// The ceiling was the highest, 11, and the whole suite's load pushed a count distinct to 12
    /// once in a few runs (2026-10-08 to 2026-10-10). Swept on 2026-10-10, eighteen runs alone and
    /// beside a run of the aggregation tests: the group by 9 to 11, the order 9 to 11, the count
    /// distinct 6 to 11. The ceiling is the highest seen and two, clear of the timers' edge and far
    /// under the twenty steps of a regression.
    /// </para>
    /// </remarks>
    private static readonly (string Query, int Degree, int Requests, int Steps)[] Ceilings =
    [
        ("group by a key of 10^4 values, count sum", 1, 22, 14),
        ("group by a key of 10^4 values, count sum", 4, 22, 0),
        ("order by count take 10", 1, 22, 14),
        ("count distinct over the scan", 1, 22, 14),
    ];

    [Fact]
    public async Task AGroupByStaysWithinItsRoundTrips()
    {
        string path = await WriteAsync();
        try
        {
            List<string> over = [];
            System.Text.StringBuilder report = new System.Text.StringBuilder("GROUP BY ROUND TRIPS\n");
            foreach ((string query, int degree, int requestCeiling, int stepCeiling) in Ceilings)
            {
                (long requests, long steps) = await MeasureAsync(path, query, degree);
                report.Append(CultureInfo.InvariantCulture, $"    {query,-44} degree {degree}: {requests} requests (ceiling {requestCeiling}), {steps} steps (ceiling {stepCeiling})\n");
                if (requests > requestCeiling)
                {
                    over.Add($"{query} at degree {degree}: {requests} requests, ceiling {requestCeiling}");
                }

                if (degree == 1 && steps > stepCeiling)
                {
                    over.Add($"{query} at degree {degree}: {steps} dependent steps, ceiling {stepCeiling}");
                }
            }

            Console.Out.Write(report.ToString());
            Assert.True(over.Count == 0, string.Join("\n", over) + "\n" + report);
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    // The first batch of a filtered scan of one lane over a store: the structures its filter consults are read
    // before the rows they let through, each read a step the query waits on. A RATCHET set at the rounds: measured on
    // 2026-10-06, two requests in one step, neither waiting on the other. The requests are held in that round, which a busy
    // machine cannot part, where a latency made the step count a race.
    private static readonly int[] FirstFilteredRounds = [2];

    [Fact]
    public async Task AFilteredScansFirstBatchStaysWithinItsRoundTrips()
    {
        string path = await WriteAsync();
        try
        {
            using Rounds<string> rounds = new Rounds<string>();
            CountingSource source = new CountingSource(MemoryMappedSegmentSource.Open(path), rounds);
            await using (VortexFile file = await VortexFile.OpenAsync(source, new VortexOpenOptions { LeaveSourceOpen = true }, Ct))
            {
                source.Reset();
                Row first = await rounds.RoundsAsync(
                    async () =>
                    {
                        await foreach (Row row in file.Scan<Row>().With(new ScanOptions { DegreeOfParallelism = 1 }).Where(r => r.Key < 10).ToRecordsAsync(Ct))
                        {
                            return row;
                        }

                        throw new InvalidOperationException("The filter let no row through.");
                    },
                    FirstFilteredRounds,
                    Ct);
                Assert.True(first.Key < 10);
            }

            await source.DisposeAsync();
            Assert.Equal((FirstFilteredRounds.Sum(), FirstFilteredRounds.Length), (source.Requests, source.Steps));
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    // An aggregation's lane decodes on its own flow, nothing ahead, and reads ahead of its decode over
    // a source whose read is a round trip: two splits in flight, so that
    // its reads pair up into half as many steps as a read at a time takes, for the same rows and the
    // same requests.
    [Fact]
    public async Task ALaneReadsAheadOfItsDecode()
    {
        string path = await WriteAsync();
        try
        {
            (long rows, long requests, long steps) alone = await LaneAsync(path, readAhead: false);
            (long rows, long requests, long steps) ahead = await LaneAsync(path, readAhead: true);
            Assert.Equal(Rows, alone.rows);
            Assert.Equal(Rows, ahead.rows);
            Assert.Equal(alone.requests, ahead.requests);
            Assert.True(alone.steps >= alone.requests - 1, $"{alone.steps} steps for {alone.requests} requests, a read at a time");
            Assert.InRange(ahead.steps, 1, (ahead.requests / 2) + 2);
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    // A scan of rows reads further than it decodes over a source whose read is a round trip, whatever its lanes: as many
    // splits as its lanes at first, or two, then twice as many at each batch its consumer takes, up to sixteen, each a
    // request here but the last three, which the open read with the tail. Its reads ahead are reserved while it reads, a
    // quarter of the budget at most: one that holds eight splits has the scan read two at once.
    [Theory]
    [InlineData(1, 0, new[] { 2, 8, 12 })]
    [InlineData(4, 0, new[] { 4, 16, 2 })]
    [InlineData(1, 8, new[] { 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2 })]
    public async Task AScanOfRowsReadsFurtherThanItDecodes(int degree, int budgetSplits, int[] sizes)
    {
        string path = await WriteAsync();
        try
        {
            long split;
            await using (VortexSession copying = VortexSession.Create(options => options.MapFiles = false))
            await using (VortexFile file = await copying.OpenAsync(path, cancellationToken: Ct))
            {
                split = new FileScanSource(file).ReadAheadBytes(new ScanSpec());
            }

            QueryMemoryBudget budget = new QueryMemoryBudget(budgetSplits == 0 ? 1L << 30 : budgetSplits * split);
            await using VortexSession session = VortexSession.Create(options =>
            {
                options.MaxDegreeOfParallelism = degree;
                options.MemoryBudget = budget;
            });
            using Rounds<string> rounds = new Rounds<string>();
            CountingSource source = new CountingSource(MemoryMappedSegmentSource.Open(path), rounds);
            await using (VortexFile file = await VortexFile.OpenAsync(source, new VortexOpenOptions { LeaveSourceOpen = true }, Ct))
            {
                file.Session = session;
                long held = 0;
                List<Row> read = await rounds.RoundsAsync(
                    async () =>
                    {
                        List<Row> rows = [];
                        await foreach (Row row in file.Scan<Row>().ToRecordsAsync(Ct))
                        {
                            held = Math.Max(held, budget.ReservedBytes);
                            rows.Add(row);
                        }

                        return rows;
                    },
                    sizes,
                    Ct);
                Assert.Equal(Values(), read);
                int ahead = budgetSplits == 0 ? 16 : budgetSplits / 4;
                Assert.True(held >= ahead * split, $"{held} bytes reserved for {ahead} splits of {split}");
            }

            Assert.Equal(0, budget.ReservedBytes);
            await source.DisposeAsync();
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    // A count reads the splits its filter leaves undecided ahead of the lanes that decode them, whatever their number: as many
    // as a pass's lanes keep in flight together, the next as soon as one is counted. A budget that holds four splits, of
    // which the reads ahead take a quarter at most, reads each split as it is decoded.
    [Theory]
    [InlineData(1, 0, new[] { 22 })]
    [InlineData(4, 0, new[] { 22 })]
    [InlineData(1, 4, new[] { 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1 })]
    public async Task AFilteredCountReadsFurtherThanItDecodes(int degree, int budgetSplits, int[] sizes)
    {
        long kept = Values().LongCount(r => r.Key < 5_000);
        Assert.Equal(kept, await InRoundsAsync(degree, budgetSplits, sizes, scan => scan.Where(r => r.Key < 5_000).CountAsync(Ct)));
    }

    // One that may end at any split reads the first alone, a lane, then two past the first decoded, four past the second, and
    // so on: an any whose first split answers asks for that split and nothing else, one no row answers for reads them all in
    // four rounds. An extreme under a filter that no chunk's bounds decide walks the same way, by the chunks' bounds, one of
    // which here is read with the file's tail.
    [Fact]
    public async Task AnAnyReadsNothingPastTheSplitThatAnswers()
    {
        Assert.True(await InRoundsAsync(1, 0, [1], scan => scan.Where(r => r.Key < 5_000).AnyAsync(Ct)));
        long absent = Enumerable.Range(1, 98).First(value => !Values().Any(r => r.Key == 5_000 && r.Value == value));
        Assert.True(await InRoundsAsync(4, 0, [4], scan => scan.Where(r => r.Key < 5_000).AnyAsync(Ct)));
        Assert.False(await InRoundsAsync(1, 0, [1, 2, 8, 11], scan => scan.Where(r => r.Key == 5_000 && r.Value == absent).AnyAsync(Ct)));

        int smallest = Values().Where(r => r.Key != 5_000 && r.Value == absent).Min(r => r.Key);
        Assert.Equal(smallest, await InRoundsAsync(1, 0, [1, 2, 7, 12], scan => scan.Where(r => r.Value == absent).MinAsync(r => r.Key, Ct)));
    }

    // A chunk larger than a split is asked for once, by the first split that needs it, and held for the others: between two
    // splits of a lane no split holds a claim on it, and a count let it go there, then read it again for each of 25 splits.
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task ACountReadsAChunkOfManySplitsOnce(int degree)
    {
        const int OneChunk = 64 << 20;
        Assert.Equal(
            Values().LongCount(r => r.Key < 5_000),
            await InRoundsAsync(degree, 0, [1], scan => scan.Where(r => r.Key < 5_000).CountAsync(Ct), OneChunk));
        long absent = Enumerable.Range(1, 98).First(value => !Values().Any(r => r.Key == 5_000 && r.Value == value));
        Assert.False(await InRoundsAsync(degree, 0, [1], scan => scan.Where(r => r.Key == 5_000 && r.Value == absent).AnyAsync(Ct), OneChunk));
        Assert.Equal(
            Values().Where(r => r.Value == 7).Min(r => r.Key),
            await InRoundsAsync(degree, 0, [1], scan => scan.Where(r => r.Value == 7).MinAsync(r => r.Key, Ct), OneChunk));
    }

    /// <summary>
    /// What <paramref name="ask"/> answers of the file's rows over a store that holds its requests in rounds of
    /// <paramref name="sizes"/>, by <paramref name="degree"/> lanes, under a budget of <paramref name="budgetSplits"/> splits,
    /// 0 for one that never binds; nothing reserved after. The file's chunks are of <paramref name="chunkBytes"/>, a block by
    /// default.
    /// </summary>
    private static async Task<T> InRoundsAsync<T>(int degree, int budgetSplits, int[] sizes, Func<Scan<Row>, ValueTask<T>> ask, int chunkBytes = 1)
    {
        string path = await WriteAsync(chunkBytes);
        try
        {
            long split;
            await using (VortexSession copying = VortexSession.Create(options => options.MapFiles = false))
            await using (VortexFile file = await copying.OpenAsync(path, cancellationToken: Ct))
            {
                split = new FileScanSource(file).ReadAheadBytes(new ScanSpec());
            }

            QueryMemoryBudget budget = new QueryMemoryBudget(budgetSplits == 0 ? 1L << 30 : budgetSplits * split);
            await using VortexSession session = VortexSession.Create(options =>
            {
                options.MaxDegreeOfParallelism = degree;
                options.MemoryBudget = budget;
            });
            using Rounds<string> rounds = new Rounds<string>();
            CountingSource source = new CountingSource(MemoryMappedSegmentSource.Open(path), rounds);
            T answer;
            await using (VortexFile file = await VortexFile.OpenAsync(source, new VortexOpenOptions { LeaveSourceOpen = true }, Ct))
            {
                file.Session = session;
                answer = await rounds.RoundsAsync(() => ask(file.Scan<Row>()).AsTask(), sizes, Ct);
            }

            Assert.Equal(0, budget.ReservedBytes);
            await source.DisposeAsync();
            return answer;
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    // A source that answers at once, a local store's copies, has no latency to hide, and its reads are a core's work: a scan
    // of rows of one lane makes them beside its consumer, which takes its first batch while the second split is read, and two
    // splits ahead of it at most, where it reaches sixteen over a source that answers later.
    [Fact]
    public async Task AScanOfRowsReadsWhatAnswersAtOnceBesideItsConsumer()
    {
        string path = await WriteAsync();
        try
        {
            using ManualResetEventSlim taken = new ManualResetEventSlim();
            await using VortexSession session = VortexSession.Create(options => options.MaxDegreeOfParallelism = 1);
            CopyingSource source = new CopyingSource(MemoryMappedSegmentSource.Open(path), taken);
            await using (VortexFile file = await VortexFile.OpenAsync(source, new VortexOpenOptions { LeaveSourceOpen = true }, Ct))
            {
                file.Session = session;

                // A first scan tells which read is the first split's, the lowest of the file; the second holds one that is not.
                foreach (bool holds in new[] { false, true })
                {
                    source.Begin(holds);
                    int batches = 0;
                    int furthest = 0;
                    await foreach (RecordBatch batch in file.Scan<Row>().ToBatchesAsync(Ct))
                    {
                        using (batch)
                        {
                            batches++;
                            furthest = Math.Max(furthest, source.Reads - batches);
                            taken.Set();
                        }
                    }

                    Assert.True(batches > 16, $"{batches} batches");
                    Assert.InRange(furthest, 1, 2);
                }

                Assert.True(source.Overlapped, "The consumer took no batch while a split past the first was read.");
            }

            await source.DisposeAsync();
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    // The reads a lane has in flight over a source that copies them, positional reads here, are reserved
    // with its working memory when it is admitted: its share of the pass's splits ahead, four each of four
    // lanes, each the largest of the layout. Over a mapping, a read is a view, and nothing more is reserved.
    // Under a budget short of them, the lanes read fewer ahead and the query ends within it.
    [Fact]
    public async Task AGroupByOverACopyingSourceReservesItsReadsInFlight()
    {
        string path = await WriteAsync();
        try
        {
            (long mapped, long mappedPeak) = await AdmittedAsync(path, degree: 4, copying: false, 1L << 30);
            (long copied, long copiedPeak) = await AdmittedAsync(path, degree: 4, copying: true, 1L << 30);
            await using (VortexSession session = VortexSession.Create(options => options.MapFiles = false))
            await using (VortexFile file = await session.OpenAsync(path, cancellationToken: Ct))
            {
                long split = new FileScanSource(file).ReadAheadBytes(new ScanSpec());
                Assert.True(split > 0);
                int ahead = Math.Max(Vorticity.Scanning.BatchAsyncEnumerator.ReadAheadSplits, Vorticity.Aggregating.AggregationEngine.ReadAheadTotal / 4);
                Assert.Equal(mapped + (4 * ahead * split), copied);
            }

            // One lane reads nothing ahead, whatever its source; and under a budget a split short of what
            // the copying lanes hold at their peak, they read fewer splits ahead, and the query ends within it.
            Assert.Equal((await AdmittedAsync(path, degree: 1, copying: false, 1L << 30)).Admitted, (await AdmittedAsync(path, degree: 1, copying: true, 1L << 30)).Admitted);
            long tight = Math.Max(mappedPeak, copiedPeak) - ((copied - mapped) / 2);
            (long _, long tightPeak) = await AdmittedAsync(path, degree: 4, copying: true, tight);
            Assert.InRange(tightPeak, 0, tight);
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    /// <summary>
    /// What the group by's lanes were admitted with of a budget of <paramref name="ceiling"/> bytes, over the
    /// file mapped or read by positional reads that copy, and the most it held; nothing held after.
    /// </summary>
    private static async Task<(long Admitted, long Peak)> AdmittedAsync(string path, int degree, bool copying, long ceiling)
    {
        QueryMemoryBudget budget = new QueryMemoryBudget(ceiling);
        await using VortexSession session = VortexSession.Create(options =>
        {
            options.MaxDegreeOfParallelism = degree;
            options.MemoryBudget = budget;
            options.MapFiles = !copying;
        });
        long admitted = 0;
        await using (VortexFile file = await (copying ? session.OpenAsync(path, cancellationToken: Ct) : HostProcess.OpenMappedAsync(session, path, Ct)))
        {
            Vorticity.Aggregation grouped = file.Scan<Row>().GroupBy(r => r.Key).Select(g => (g.Key, g.Count(), g.Sum(r => r.Value)));
            grouped.Plan.Watch = _ => admitted = budget.ReservedBytes;
            Assert.Equal(Rows, await CountAsync(grouped.As<KeyTotal>()));
        }

        Assert.Equal(0, budget.ReservedBytes);
        return (admitted, budget.PeakBytes);
    }

    /// <summary>The rows, requests and steps of a scan as an aggregation's lane reads it: one lane, no prefetch.</summary>
    private static async Task<(long Rows, long Requests, long Steps)> LaneAsync(string path, bool readAhead)
    {
        CountingSource source = new CountingSource(MemoryMappedSegmentSource.Open(path));
        long rows = 0;
        await using (VortexFile file = await VortexFile.OpenAsync(source, new VortexOpenOptions { LeaveSourceOpen = true }, Ct))
        {
            source.Reset();
            ScanSpec spec = new ScanSpec
            {
                Options = new ScanOptions { DegreeOfParallelism = 1, Prefetch = 0 },
                ReadAhead = readAhead ? Vorticity.Scanning.BatchAsyncEnumerator.ReadAheadSplits : 0,
            };
            await foreach (RecordBatch batch in new FileScanSource(file).BatchesAsync(spec, new Vorticity.Scanning.ScanCounters()).WithCancellation(Ct))
            {
                rows += batch.RowCount;
            }
        }

        await source.DisposeAsync();
        return (rows, source.Requests, source.Steps);
    }

    private static async Task<(long Requests, long Steps)> MeasureAsync(string path, string query, int degree)
    {
        CountingSource source = new CountingSource(MemoryMappedSegmentSource.Open(path));
        await using (VortexFile file = await VortexFile.OpenAsync(source, new VortexOpenOptions { LeaveSourceOpen = true }, Ct))
        {
            source.Reset();
            Scan<Row> scan = file.Scan<Row>().With(new ScanOptions { DegreeOfParallelism = degree });
            long total = query switch
            {
                "order by count take 10" => await CountAsync(scan.GroupBy(r => r.Key).OrderByDescending(g => g.Count()).Take(10).Select(g => (g.Key, g.Count(), g.Sum(r => r.Value))).As<KeyTotal>()),
                "count distinct over the scan" => await scan.CountDistinctAsync(r => r.Key, Ct),
                _ => await CountAsync(scan.GroupBy(r => r.Key).Select(g => (g.Key, g.Count(), g.Sum(r => r.Value))).As<KeyTotal>()),
            };
            Assert.True(total > 0);
        }

        await source.DisposeAsync();
        return (source.Requests, source.Steps);
    }

    private static async Task<long> CountAsync(Scan<KeyTotal> groups)
    {
        long count = 0;
        await foreach (KeyTotal group in groups.ToRecordsAsync(Ct))
        {
            count += group.Count;
        }

        return count;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The rows the file holds: a key of ten thousand values in no order and a value.</summary>
    private static Row[] Values()
    {
        Row[] rows = new Row[Rows];
        for (int row = 0; row < Rows; row++)
        {
            ulong mix = (ulong)row * 0x9E37_79B9_7F4A_7C15UL;
            rows[row] = new Row((int)((mix >> 24) % 10_000), (long)((mix >> 8) % 100));
        }

        return rows;
    }

    /// <summary>The rows of <see cref="Values"/>, in 25 chunks of a block, or in fewer of <paramref name="chunkBytes"/>.</summary>
    private static async Task<string> WriteAsync(int chunkBytes = 1)
    {
        string directory = Path.Combine(AppContext.BaseDirectory, "group-round-trips");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, $"rows-{Environment.ProcessId}-{Guid.NewGuid():N}.vortex");
        Row[] rows = Values();
        await using (VortexFileWriter writer = VortexSession.Default.CreateWriter<Row>(path, new VortexWriteOptions { RowBlockSize = 8_192, ChunkTargetBytes = chunkBytes }))
        {
            await writer.WriteAsync<Row>(rows, Ct);
            await writer.CompleteAsync(Ct);
        }

        return path;
    }

    /// <summary>
    /// A source that answers at once and costs the thread that asks a millisecond, and that holds a read past the first
    /// split's, once told which that is, until <paramref name="taken"/> says that the consumer has a batch.
    /// </summary>
    private sealed class CopyingSource(ISegmentReader inner, ManualResetEventSlim taken) : ISegmentReader
    {
        private readonly ManualResetEventSlim _never = new ManualResetEventSlim();
        private bool _began;
        private int _reads;
        private long _first = long.MaxValue;
        private int _holds;

        /// <summary>The reads of the scan under way.</summary>
        internal int Reads => Volatile.Read(ref _reads);

        /// <summary>Whether the consumer took a batch while the read held ran.</summary>
        internal bool Overlapped { get; private set; }

        /// <summary>Counts the reads of a scan about to start, and with <paramref name="holds"/> holds one of them.</summary>
        internal void Begin(bool holds)
        {
            taken.Reset();
            _began = true;
            _reads = 0;
            _holds = holds ? 1 : 0;
        }

        public ValueTask<long> GetLengthAsync(CancellationToken cancellationToken) => inner.GetLengthAsync(cancellationToken);

        public ValueTask<SegmentOwner> ReadAsync(SegmentSpec spec, CancellationToken cancellationToken) => inner.ReadAsync(spec, cancellationToken);

        public ValueTask<SegmentOwner> ReadRangeAsync(long offset, int length, int alignment, CancellationToken cancellationToken) =>
            inner.ReadRangeAsync(offset, length, alignment, cancellationToken);

        public ValueTask ReadManyAsync(SegmentRequestSet requests, CancellationToken cancellationToken)
        {
            if (_began)
            {
                Interlocked.Increment(ref _reads);
                long lowest = long.MaxValue;
                for (int slot = 0; slot < requests.Count; slot++)
                {
                    lowest = Math.Min(lowest, (long)requests.GetSpec(slot).Offset);
                }

                if (Interlocked.Exchange(ref _first, Math.Min(Volatile.Read(ref _first), lowest)) < lowest
                    && Interlocked.Exchange(ref _holds, 0) == 1)
                {
                    Overlapped = taken.Wait(TimeSpan.FromSeconds(10), cancellationToken);
                }

                _never.Wait(1, cancellationToken);
            }

            return inner.ReadManyAsync(requests, cancellationToken);
        }

        public ValueTask DisposeAsync()
        {
            _never.Dispose();
            return inner.DisposeAsync();
        }
    }

    /// <summary>
    /// Counts the requests a reader asks of the source below, a set of ranges as one, and the steps:
    /// the requests that found none in flight. Given <paramref name="rounds"/>, each request is held
    /// until its round goes, which makes the steps exact; without, each waits 20 ms before it is served,
    /// so a request asked while another is still out is one of its step, and one asked after is the
    /// next, as the timers fire.
    /// </summary>
    private sealed class CountingSource(ISegmentReader inner, Rounds<string>? rounds = null) : ISegmentReader
    {
        private int _inFlight;
        private long _requests;
        private long _steps;

        internal long Requests => Interlocked.Read(ref _requests);

        internal long Steps => Interlocked.Read(ref _steps);

        internal void Reset()
        {
            Interlocked.Exchange(ref _requests, 0);
            Interlocked.Exchange(ref _steps, 0);
        }

        public ValueTask<long> GetLengthAsync(CancellationToken cancellationToken) => inner.GetLengthAsync(cancellationToken);

        public async ValueTask<SegmentOwner> ReadAsync(SegmentSpec spec, CancellationToken cancellationToken)
        {
            await BeginAsync(cancellationToken);
            try
            {
                return await inner.ReadAsync(spec, cancellationToken);
            }
            finally
            {
                Interlocked.Decrement(ref _inFlight);
            }
        }

        public async ValueTask ReadManyAsync(SegmentRequestSet requests, CancellationToken cancellationToken)
        {
            await BeginAsync(cancellationToken);
            try
            {
                await inner.ReadManyAsync(requests, cancellationToken);
            }
            finally
            {
                Interlocked.Decrement(ref _inFlight);
            }
        }

        public async ValueTask<SegmentOwner> ReadRangeAsync(long offset, int length, int alignment, CancellationToken cancellationToken)
        {
            await BeginAsync(cancellationToken);
            try
            {
                return await inner.ReadRangeAsync(offset, length, alignment, cancellationToken);
            }
            finally
            {
                Interlocked.Decrement(ref _inFlight);
            }
        }

        public ValueTask DisposeAsync() => inner.DisposeAsync();

        private async Task BeginAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requests);
            if (Interlocked.Increment(ref _inFlight) == 1)
            {
                Interlocked.Increment(ref _steps);
            }

            if (rounds is not null)
            {
                await rounds.HoldAsync("read", cancellationToken);
                return;
            }

            await Task.Delay(20, cancellationToken);
        }
    }

    [VortexRecord]
    public partial record struct Row(int Key, long Value);

    [VortexRecord]
    public partial record struct KeyTotal(int Key, long Count, long Total);
}
