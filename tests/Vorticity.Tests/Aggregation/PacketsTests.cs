using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Aggregating;
using Vorticity.Paging;
using Vorticity.Scanning;
using Xunit;

namespace Vorticity.Tests.Aggregation;

/// <summary>
/// The groups of several lanes, cut in packets and merged a packet at a time: the answers of one lane, float sums to the bit,
/// at two lanes and fourteen, with room for every table and under the least budget there is; for a key of one column, null
/// included, for a tuple of two and for a text; whatever the order the keys come in.
/// </summary>
public sealed partial class PacketsTests
{
    private const int Rows = 60_000;

    /// <summary>The bytes of the least budget there is.</summary>
    private const long Tight = 4L << 20;

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(2, true)]
    [InlineData(14, false)]
    [InlineData(14, true)]
    public async Task EveryStateComesOutTheSame(int degree, bool tight)
    {
        Row[] rows = Rows_(keys: 60_000, count: 4 * Rows);
        await WithFileAsync(rows, async path =>
        {
            Dictionary<int, KeyStats> reference = await ReferenceAsync(path);
            QueryMemoryBudget budget = Budgets.Of(tight ? Tight : 1L << 30);
            await using VortexSession session = Session(degree, budget);
            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            Vorticity.Aggregation query = Query(file);
            Dictionary<int, KeyStats> held = ByKey(await ListAsync(query.As<KeyStats>()));
            Assert.Equal(reference, held);
            Assert.Equal(tight, query.Plan.LastSpilledBytes > 0);

            // Delivered packet by packet, every group once, a packet let go before the next.
            Assert.Equal(held.Count, query.Metrics.Grouping!.Groups);
            Assert.InRange(query.Metrics.Grouping.PeakGroups, 1, held.Count);
            Assert.InRange(budget.PeakBytes, 1, budget.CeilingBytes);
            Assert.Equal(0, budget.ReservedBytes);

            // And what .NET says of a few of them.
            foreach (IGrouping<int?, Row> group in rows.GroupBy(r => r.Key).Take(50))
            {
                KeyStats got = held[group.Key ?? int.MinValue];
                Assert.Equal(group.Count(), got.Count);
                Assert.Equal(group.Sum(r => r.Value), got.Sum);
                Assert.Equal(group.Max(r => r.Value), got.Max);
                Assert.Equal(group.Any(r => r.Value > 90), got.High);
            }
        });
    }

    [Theory]
    [InlineData(4, false)]
    [InlineData(14, false)]
    [InlineData(14, true)]
    public async Task ATupleOfTwoColumnsComesOutTheSame(int degree, bool tight)
    {
        await WithFileAsync(Rows_(keys: 9_000), async path =>
        {
            // Past 2^16 tuples by the statistics' bounds: no table of groups takes them.
            Assert.Equal(await PairsAsync(1, 1L << 30), await PairsAsync(degree, tight ? Tight : 1L << 30));

            async Task<List<PairStats>> PairsAsync(int lanes, long bytes)
            {
                await using VortexSession session = Session(lanes, Budgets.Of(bytes));
                await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
                List<PairStats> pairs = await ListAsync(
                    file.Scan<Row>().GroupBy(r => (r.Key, r.Value)).Select(g => (g.Key.Key, g.Key.Value, g.Count(), g.Sum(x => x.Real))).As<PairStats>());
                return [.. pairs.OrderBy(p => p.Key ?? int.MinValue).ThenBy(p => p.Value)];
            }
        });
    }

    [Theory]
    [InlineData(4)]
    [InlineData(14)]
    public async Task ATextKeyComesOutOnce(int degree)
    {
        Row[] rows = Rows_(keys: 9_000);
        await WithFileAsync(rows, async path =>
        {
            await using VortexSession session = Session(degree, Budgets.Of(1L << 30));
            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            List<NameCount> names = await ListAsync(file.Scan<Row>().GroupBy(r => r.Name).Select(g => (g.Key, g.Count())).As<NameCount>());
            Assert.Equal(
                rows.GroupBy(r => r.Name).Select(g => new NameCount(g.Key, g.Count())).OrderBy(n => n.Key, StringComparer.Ordinal),
                names.OrderBy(n => n.Key, StringComparer.Ordinal));
        });
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(14, false)]
    [InlineData(14, true)]
    public async Task AHotKeyAndTheNullsComeOutTheSame(int degree, bool tight)
    {
        // One row in three the same key, one in five null, the rest twenty thousand keys.
        Row[] rows = new Row[Rows];
        for (int row = 0; row < Rows; row++)
        {
            ulong mix = (ulong)row * 0x9E37_79B9_7F4A_7C15UL;
            int? key = row % 5 == 0 ? null : row % 3 == 0 ? 7 : (int)((mix >> 24) % 20_000);
            rows[row] = new Row(key, $"n{row % 50}", row % 7, (long)((mix >> 8) % 100), (double)((mix >> 12) % 1_000) / 7);
        }

        await WithFileAsync(rows, async path =>
        {
            Dictionary<int, KeyStats> held = await StatsAsync(path, degree, tight ? Tight : 1L << 30);
            Assert.Equal(await ReferenceAsync(path), held);
            Assert.Equal(rows.Count(r => r.Key is null), held[int.MinValue].Count);
            Assert.Equal(rows.Count(r => r.Key == 7), held[7].Count);
        });
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(14, false)]
    [InlineData(14, true)]
    public async Task AFilterAndAWindowApplyPacketByPacket(int degree, bool tight)
    {
        // Each lane filters its packet's groups, and the reader cuts the window across the packets' batches: the groups the
        // filter keeps, the window as many.
        await WithFileAsync(Rows_(keys: 9_000, count: 4 * Rows), async path =>
        {
            Dictionary<int, KeyStats> reference = (await ReferenceAsync(path)).Where(p => p.Value.Count > 26).ToDictionary();
            QueryMemoryBudget budget = Budgets.Of(tight ? Tight : 1L << 30);
            await using VortexSession session = Session(degree, budget);
            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            Assert.Equal(reference, ByKey(await ListAsync(Filtered(file).As<KeyStats>())));

            // A window of 700 groups from the 1 000th, over batches of 256 groups.
            List<KeyStats> window = await ListAsync(Filtered(file, batchRows: 256).Skip(1_000).Take(700).As<KeyStats>());
            Assert.Equal(700, window.Count);
            Assert.Equal(700, window.Select(s => s.Key).Distinct().Count());
            Assert.All(window, s => Assert.Equal(reference[s.Key ?? int.MinValue], s));
            Assert.Equal(0, budget.ReservedBytes);
        });

        static Vorticity.Aggregation Filtered(VortexFile file, int batchRows = 0) => file.Scan<Row>()
            .With(new ScanOptions { BatchRows = batchRows })
            .GroupBy(r => r.Key)
            .Where(g => g.Count() > 26L)
            .Select(g => (
                g.Key, g.Count(), g.Sum(x => x.Value), g.Average(x => x.Real), g.Variance(x => x.Real), g.Any(x => x.Value > 90),
                g.Max(x => x.Value), g.Min(x => x.Real), g.First().Small, g.Last().Value));
    }

    /// <summary>
    /// One table that holds every group goes to pages after its reader took the first ones, for another who lacks its room: what
    /// is left comes back whole, once.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task ATableThatGoesAsItIsReadComesBackWhole(int degree)
    {
        await WithFileAsync(Rows_(keys: 60_000, count: 2 * Rows), async path =>
        {
            Dictionary<int, KeyStats> reference = await ReferenceAsync(path);
            QueryMemoryBudget budget = Budgets.Of(64L << 20);
            await using VortexSession session = Session(degree, budget);
            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            Vorticity.Aggregation query = Query(file);
            List<KeyStats> read = [];
            await foreach (KeyStats group in query.As<KeyStats>().ToRecordsAsync(Ct))
            {
                read.Add(group);
                if (read.Count == 1)
                {
                    // Most of the budget, for a moment: what the reader did not take yet is in its way.
                    using IDisposable others = Budgets.Press(budget, 40L << 20);
                    using TestMemory hungry = new TestMemory(budget);
                    await hungry.HoldAsync(20L << 20, Ct);
                }
            }

            Assert.Equal(reference, ByKey(read));
            Assert.Equal(0, budget.ReservedBytes);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACancelledPassGivesEverythingBack(bool tight)
    {
        await WithFileAsync(Rows_(keys: 60_000, count: 4 * Rows), async path =>
        {
            QueryMemoryBudget budget = Budgets.Of(tight ? Tight : 1L << 30);
            await using VortexSession session = Session(14, budget);
            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            for (int after = 1; after <= 64; after *= 2)
            {
                using CancellationTokenSource cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
                cancel.CancelAfter(TimeSpan.FromMilliseconds(after));

                // Done before the deadline, or called off by it: either ends with nothing held.
                await Refusals.ReadOrRefusedAsync<OperationCanceledException>(async () =>
                {
                    await foreach (KeyStats _ in Query(file).As<KeyStats>().ToRecordsAsync(cancel.Token))
                    {
                    }
                });
                Assert.Equal(0, budget.ReservedBytes);
            }
        });
    }

    /// <summary>
    /// A table that goes to 128 packets with nothing free but the page kept for layouts keeps to it: the blocks it holds open, eight
    /// pages of them, go to their packets before it waits for another, or the engine would pass the budget for it to get on.
    /// </summary>
    [Fact]
    public async Task ATableThatGoesToManyPacketsTakesOnePageOfAFullMemory()
    {
        const int Groups = 20_000;
        string scratch = TestScratch.Create("vorticity-many-");
        try
        {
            string path = Path.Combine(scratch, "many.vortex");
            await using (VortexFileWriter writer = VortexSession.Default.CreateWriter<Scattered>(path))
            {
                await writer.WriteAsync<Scattered>(Enumerable.Range(0, Groups).Select(static i => new Scattered(i * 7_919L, i)).ToArray(), Ct);
                await writer.CompleteAsync(Ct);
            }

            await using VortexFile file = await VortexFile.OpenAsync(path, Ct);
            Vorticity.Aggregation byKey = file.Scan<Scattered>().GroupBy(p => p.Key).Select(g => (g.Key, g.Sum(x => x.Value)));
            AggregationPlan plan = byKey.Plan;
            AggregateSlot?[] settled = new AggregateSlot?[plan.Aggregates.Length];
            (ColumnShape[] columns, int[] inputs) = AggregationEngine.Columns(plan, settled);
            QueryMemoryBudget budget = Budgets.Of(QueryMemoryBudget.LeastBytes);
            using Work work = budget.Engine.Begin(budget.Ceiling);
            PassPackets shared = new PassPackets(work);
            using AggregationPartition table = new AggregationPartition(plan, settled, columns, inputs, sorted: false, work: work) { Shared = shared };
            await foreach (RecordBatch batch in file.ScanSource.Rows.BatchesAsync(new ScanSpec(), new ScanCounters()).WithCancellation(Ct))
            {
                await table.ProcessAsync(batch, Ct);
            }

            Assert.Equal(Groups, table.GroupCount);
            Packets packets = shared.TakeMany(table);
            Assert.True(packets.Count * (work.PageBytes / 16) > 4 * work.PageBytes, "The blocks of the packets would fit in a page or so.");
            using TestMemory rest = new TestMemory(budget);
            Assert.True(rest.Room.Owing.TryTake(budget.CeilingBytes - budget.ReservedBytes - work.PageBytes));

            await table.GoInPacketsAsync(Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(30), Ct);

            Assert.Equal(Groups, packets.Groups);
            Assert.True(budget.PeakBytes <= budget.CeilingBytes, $"{budget.PeakBytes:N0} bytes held under {budget.CeilingBytes:N0}.");
        }
        finally
        {
            Refusals.DeleteDirectory(scratch);
        }
    }

    [Fact]
    public void ATableThatCannotDoubleSaysSo()
    {
        // Groups are numbered by 32-bit integers: an array of 2^30 elements cannot double.
        Assert.Equal(1 << 30, GroupKeys.Doubled(1 << 29));
        VortexUnsupportedException refused = Assert.Throws<VortexUnsupportedException>(() => GroupKeys.Doubled(1 << 30));
        Assert.Contains("536,870,912", refused.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// Keys whose number a lane's first rows do not tell: few values over a quarter of the rows then many, the other way
    /// round, hashed over 2^31; keys scattered over a wide span, in the order of the rows, with sentinels far from the
    /// others, hot ones that drift, late ones. Whatever a lane's table is made for, four lanes answer as one.
    /// </summary>
    [Theory]
    [InlineData("rising")]
    [InlineData("falling")]
    [InlineData("hashed")]
    [InlineData("scattered")]
    [InlineData("ordered")]
    [InlineData("sentinels")]
    [InlineData("drift")]
    [InlineData("late")]
    public async Task KeysThatChangeAsTheRowsGoComeOutTheSame(string shape)
    {
        // Fewer in a 32-bit process, whose heap the other tests share.
        int count = Environment.Is64BitProcess ? 600_000 : 150_000;
        Row[] rows = new Row[count];
        for (int row = 0; row < count; row++)
        {
            ulong mix = Mix((ulong)row);
            bool early = row < count / 4;
            int few = (int)(mix % 1_000);
            int many = (int)((mix >> 10) % 400_000);
            int key = shape switch
            {
                "rising" => early ? few : many,
                "falling" => early ? many : few,
                "hashed" => early ? few : (int)(mix >> 33),
                "scattered" => (int)(mix % 1_000_000),
                "ordered" => 2 * row,
                "sentinels" => row % 100 == 0 ? 0 : 2 * row,
                "drift" => (mix & 1) == 0 ? (row / (count / 16) * 1_000) + (int)((mix >> 1) % 1_000) : 1_000_000 + (int)((mix >> 32) % 600_000),
                _ => (2 * row) + (int)(mix % 2_500),
            };
            rows[row] = new Row(key, "", row % 7, (long)((mix >> 50) % 1_000), 0);
        }

        await WithFileAsync(rows, async path => Assert.Equal(await ReferenceAsync(path), await StatsAsync(path, degree: 4, 1L << 30)));
    }

    private static ulong Mix(ulong x)
    {
        x += 0x9E37_79B9_7F4A_7C15UL;
        x = (x ^ (x >> 30)) * 0xBF58_476D_1CE4_E5B9UL;
        x = (x ^ (x >> 27)) * 0x94D0_49BB_1331_11EBUL;
        return x ^ (x >> 31);
    }

    private static VortexSession Session(int degree, QueryMemoryBudget budget) => VortexSession.Create(options =>
    {
        options.MaxDegreeOfParallelism = degree;
        options.MemoryBudget = budget;
    });

    /// <summary>The groups' answers as one lane gives them, with room for all.</summary>
    private static Task<Dictionary<int, KeyStats>> ReferenceAsync(string path) => StatsAsync(path, degree: 1, 1L << 30);

    private static async Task<Dictionary<int, KeyStats>> StatsAsync(string path, int degree, long bytes)
    {
        await using VortexSession session = Session(degree, Budgets.Of(bytes));
        await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
        return ByKey(await ListAsync(Query(file).As<KeyStats>()));
    }

    private static Vorticity.Aggregation Query(VortexFile file) => file.Scan<Row>()
        .GroupBy(r => r.Key)
        .Select(g => (
            g.Key, g.Count(), g.Sum(x => x.Value), g.Average(x => x.Real), g.Variance(x => x.Real), g.Any(x => x.Value > 90),
            g.Max(x => x.Value), g.Min(x => x.Real), g.First().Small, g.Last().Value));

    /// <summary>Runs <paramref name="test"/> over a file of <paramref name="rows"/>, gone after it.</summary>
    private static async Task WithFileAsync(Row[] rows, Func<string, Task> test)
    {
        string path = await WriteAsync(rows);
        try
        {
            await test(path);
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    /// <summary>The groups by key, the null one as a number no key holds.</summary>
    private static Dictionary<int, KeyStats> ByKey(List<KeyStats> stats) => stats.ToDictionary(s => s.Key ?? int.MinValue);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary><paramref name="keys"/> keys in no order, null one row in ninety-seven; small values, reals and names.</summary>
    private static Row[] Rows_(int keys, int count = Rows)
    {
        Row[] rows = new Row[count];
        for (int row = 0; row < count; row++)
        {
            ulong mix = (ulong)row * 0x9E37_79B9_7F4A_7C15UL;
            int? key = row % 97 == 0 ? null : (int)((mix >> 24) % (ulong)keys);
            rows[row] = new Row(key, $"name-{(mix >> 40) % 2_000:D4}", row % 7, (long)((mix >> 8) % 100), ((double)((mix >> 12) % 100_000) / 3) - 9_000);
        }

        return rows;
    }

    private static async Task<List<T>> ListAsync<T>(Scan<T> scan)
        where T : IVortexRecord<T>
    {
        List<T> rows = [];
        await foreach (T row in scan.ToRecordsAsync(Ct))
        {
            rows.Add(row);
        }

        return rows;
    }

    private static async Task<string> WriteAsync(Row[] rows)
    {
        string directory = Path.Combine(AppContext.BaseDirectory, "packets");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, $"rows-{Environment.ProcessId}-{Guid.NewGuid():N}.vortex");
        await using (VortexFileWriter writer = VortexSession.Default.CreateWriter<Row>(path))
        {
            await writer.WriteAsync<Row>(rows, Ct);
            await writer.CompleteAsync(Ct);
        }

        return path;
    }

    [VortexRecord]
    public partial record struct Row(int? Key, string Name, int Small, long Value, double Real);

    [VortexRecord]
    public partial record struct KeyStats(
        int? Key, long Count, long Sum, double? Mean, double? Variance, bool High, long Max, double Least, int FirstSmall, long LastValue);

    [VortexRecord]
    public partial record struct PairStats(int? Key, long Value, long Count, double Sum);

    [VortexRecord]
    public partial record struct NameCount(string Key, long Count);

    [VortexRecord]
    public partial record struct Scattered(long Key, long Value);
}
