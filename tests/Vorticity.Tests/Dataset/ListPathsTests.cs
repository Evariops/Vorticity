// The paths a dataset's objects keep of a list by emitter answer a group by prefixes of one emitter with no row read: an
// object whose every row the window keeps, which no delete marked, gives its tree of the emitter, and only the objects the
// window cuts are read as rows. The answer is the rows' own, to the unit.
//
// THE ORACLE IS LINQ OVER THE ROWS WRITTEN: each row's prefixes spelled out one by one, those of the emitter in the window
// grouped by their elements; and the same question with the synopses off, which reads every row.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Buffers;
using Vorticity.Dataset;
using Vorticity.IO;
using Xunit;

namespace Vorticity.Tests.Dataset;

public sealed partial class ListPathsTests
{
    private const int RowsPerSlice = 3_000;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// A window that holds two objects whole: both answer by their trees, the answer is the oracle's, and the question reads
    /// a fraction of the bytes it reads with the synopses off.
    /// </summary>
    [Fact]
    public async Task TheTreesOfTheObjectsAWindowHoldsAnswerWithNoRowRead()
    {
        await using MemoryObjectStore inner = new MemoryObjectStore();
        await using CountingObjectStore store = new CountingObjectStore(inner);
        (VortexDataset created, Sample[] rows) = await CreateAsync(store);
        await created.DisposeAsync();

        // Each question on a handle of its own, cold, whose session caches no segment.
        long before = store.BytesRead;
        List<Frame> frames = await ColdAsync(store, synopses: true);
        long treeBytes = store.BytesRead - before;
        before = store.BytesRead;
        List<Frame> read = await ColdAsync(store, synopses: false);
        long rowBytes = store.BytesRead - before;

        AssertOracle(rows, "checkout", "cpu", 1_000, 3_000, frames);
        AssertOracle(rows, "checkout", "cpu", 1_000, 3_000, read);
        Assert.True(treeBytes * 2 < rowBytes, $"The trees read {treeBytes} bytes, the rows {rowBytes}.");

        static async Task<List<Frame>> ColdAsync(CountingObjectStore store, bool synopses)
        {
            await using VortexSession session = VortexSession.Create(o => o.SegmentCache = new SegmentCache(0));
            await using VortexDataset dataset = await VortexDataset.OpenAsync(store, new DatasetOptions { Session = session }, Ct);
            return (await FlameAsync(dataset, "checkout", "cpu", 1_000, 3_000, synopses)).Frames;
        }
    }

    /// <summary>A set of two datasets answers by the trees of each, at its place among the set's rows: the answer is the oracle's over both.</summary>
    [Fact]
    public async Task ASetOfDatasetsAnswersByTheTreesOfEach()
    {
        await using MemoryObjectStore first = new MemoryObjectStore();
        await using MemoryObjectStore second = new MemoryObjectStore();
        (VortexDataset one, Sample[] rows) = await CreateAsync(first);
        (VortexDataset two, Sample[] more) = await CreateAsync(second, seed: 53);
        await using (one)
        await using (two)
        {
            VortexDatasetSet set = new VortexDatasetSet(one, two);
            List<Frame> frames = await set.Scan<Sample>()
                .Where(r => r.Service == "billing" && r.Type == "alloc" && r.At >= 1_000 && r.At < 3_000)
                .GroupByPrefixes(r => r.Stack, ListEnd.Last)
                .Select(g => (g.Key, g.Count(), g.Sum(r => r.Value), g.Ending.Sum(r => r.Value)))
                .As<Frame>().ToRecordsAsync(Ct).ToListAsync(Ct);
            AssertOracle([.. rows, .. more], "billing", "alloc", 1_000, 3_000, frames);
        }
    }

    /// <summary>
    /// Rollups sum their objects' trees: a window over every slice answers from them, the oracle's answer, in fewer requests
    /// than the same dataset without rollups, which reads each object's directory and region.
    /// </summary>
    [Fact]
    public async Task RollupsAnswerForTheObjectsTheyCover()
    {
        await using MemoryObjectStore rolled = new MemoryObjectStore();
        await using MemoryObjectStore plain = new MemoryObjectStore();
        (VortexDataset dataset, Sample[] rows) = await CreateAsync(rolled, slices: 12, rollupFanout: 2);
        (VortexDataset twin, _) = await CreateAsync(plain, slices: 12, rollupFanout: 0);
        await using (dataset)
        await using (twin)
        {
            Assert.True(await dataset.RollUpAsync(Ct) > 0, "No rollup was written.");
            bool kept = false;
            foreach (RollupEntry rollup in await dataset.Snapshot.RollupsAsync(Ct))
            {
                kept |= rollup.Paths.Count > 0;
            }

            Assert.True(kept, "No rollup keeps the paths.");
            (List<Frame> frames, long requests) = await FlameAsync(dataset, "checkout", "cpu", 0, 12_000, synopses: true);
            (List<Frame> plainFrames, long plainRequests) = await FlameAsync(twin, "checkout", "cpu", 0, 12_000, synopses: true);
            AssertOracle(rows, "checkout", "cpu", 0, 12_000, frames);
            AssertOracle(rows, "checkout", "cpu", 0, 12_000, plainFrames);
            Assert.True(requests < plainRequests, $"The rollups took {requests} requests, the objects {plainRequests}.");
        }
    }

    /// <summary>
    /// Trees whose paths have no room go to the scratch in the middle of one, and the rest of it to another table under the
    /// same path: the answer is the oracle's, beside an object read as rows or not.
    /// </summary>
    [Theory]
    [InlineData(1_000)]
    [InlineData(500)]
    public async Task TreesWithNoRoomGoToTheScratch(long from)
    {
        await using MemoryObjectStore store = new MemoryObjectStore();
        (VortexDataset created, Sample[] rows) = await CreateAsync(store, mostNodes: 1 << 16, distinct: 20_000, perSlice: 24_000);
        await created.DisposeAsync();
        AssertOracle(rows, "checkout", "cpu", from, 4_000, await AskAsync(1L << 30));

        // The same question with no scratch to write to: it did write.
        await Assert.ThrowsAsync<VortexMemoryException>(() => AskAsync(scratch: 1));

        async Task<List<Frame>> AskAsync(long scratch)
        {
            QueryMemoryBudget budget = Budgets.Of(4L << 20);
            using IDisposable pressure = Budgets.Press(budget, 2L << 20);
            await using VortexSession session = VortexSession.Create(o =>
            {
                o.MemoryBudget = budget;
                o.ScratchBudget = new ScratchBudget(scratch);
            });
            await using VortexDataset dataset = await VortexDataset.OpenAsync(store, new DatasetOptions { Session = session }, Ct);
            long held = budget.ReservedBytes;
            using InjectedRefusals refusals = InjectedRefusals.Arm(1, seed: 1);
            try
            {
                return (await FlameAsync(dataset, "checkout", "cpu", from, 4_000, synopses: true)).Frames;
            }
            finally
            {
                Assert.Equal(held, budget.ReservedBytes);
            }
        }
    }

    /// <summary>A window that cuts an object reads that one as rows and the others by their trees: the answer is the oracle's.</summary>
    [Fact]
    public async Task AnObjectTheWindowCutsIsReadAsRows()
    {
        await using MemoryObjectStore store = new MemoryObjectStore();
        (VortexDataset dataset, Sample[] rows) = await CreateAsync(store);
        await using (dataset)
        {
            (List<Frame> frames, _) = await FlameAsync(dataset, "search", "alloc", 500, 3_000, synopses: true);
            AssertOracle(rows, "search", "alloc", 500, 3_000, frames);
        }
    }

    /// <summary>
    /// An emitter whose tree passed the most nodes an object keeps gave it up there, and is read as rows: the answer is still
    /// the oracle's, every path of it.
    /// </summary>
    [Fact]
    public async Task ATreeGivenUpIsReadAsRows()
    {
        await using MemoryObjectStore store = new MemoryObjectStore();
        (VortexDataset dataset, Sample[] rows) = await CreateAsync(store, mostNodes: 40);
        await using (dataset)
        {
            (List<Frame> frames, _) = await FlameAsync(dataset, "checkout", "cpu", 1_000, 3_000, synopses: true);
            AssertOracle(rows, "checkout", "cpu", 1_000, 3_000, frames);
        }
    }

    /// <summary>A filter that does not name the emitter whole, the service without the type, reads rows: the answer is the oracle's.</summary>
    [Fact]
    public async Task AFilterThatNamesNoEmitterReadsRows()
    {
        await using MemoryObjectStore store = new MemoryObjectStore();
        (VortexDataset dataset, Sample[] rows) = await CreateAsync(store);
        await using (dataset)
        {
            List<Frame> frames = await dataset.Scan<Sample>().Where(r => r.Service == "checkout" && r.At >= 1_000 && r.At < 3_000)
                .GroupByPrefixes(r => r.Stack, ListEnd.Last)
                .Select(g => (g.Key, g.Count(), g.Sum(r => r.Value), g.Ending.Sum(r => r.Value)))
                .As<Frame>().ToRecordsAsync(Ct).ToListAsync(Ct);
            Dictionary<string, (long Rows, long Total, long Self)> expected = Oracle(rows.Where(r => r.Service == "checkout" && r.At is >= 1_000 and < 3_000));
            Assert.Equal(expected.Count, frames.Count);
            foreach (Frame frame in frames)
            {
                Assert.Equal(expected[Name(frame.Path)], (frame.Rows, frame.Total, frame.Self));
            }
        }
    }

    private static async Task<(List<Frame> Frames, long Requests)> FlameAsync(VortexDataset dataset, string service, string type, long from, long to, bool synopses)
    {
        Vorticity.Aggregation flame = dataset.Scan<Sample>().With(new ScanOptions { UseSynopses = synopses })
            .Where(r => r.Service == service && r.Type == type && r.At >= from && r.At < to)
            .GroupByPrefixes(r => r.Stack, ListEnd.Last)
            .Select(g => (g.Key, g.Count(), g.Sum(r => r.Value), g.Ending.Sum(r => r.Value)));
        List<Frame> frames = await flame.As<Frame>().ToRecordsAsync(Ct).ToListAsync(Ct);
        return (frames, flame.Metrics.Requests);
    }

    private static void AssertOracle(Sample[] rows, string service, string type, long from, long to, List<Frame> frames)
    {
        Dictionary<string, (long Rows, long Total, long Self)> expected =
            Oracle(rows.Where(r => r.Service == service && r.Type == type && r.At >= from && r.At < to));
        Assert.Equal(expected.Count, frames.Count);
        foreach (Frame frame in frames)
        {
            Assert.True(expected.TryGetValue(Name(frame.Path), out (long Rows, long Total, long Self) known), $"No path [{Name(frame.Path)}] was written.");
            Assert.Equal(known, (frame.Rows, frame.Total, frame.Self));
        }
    }

    /// <summary>Each path from the root, the empty one included: its rows, total and self.</summary>
    private static Dictionary<string, (long Rows, long Total, long Self)> Oracle(IEnumerable<Sample> rows)
    {
        Dictionary<string, (long Rows, long Total, long Self)> paths = [];
        foreach (Sample row in rows)
        {
            for (int length = 0; length <= row.Stack.Length; length++)
            {
                string name = Name(row.Stack[(row.Stack.Length - length)..]);
                bool ends = length == row.Stack.Length;
                (long Rows, long Total, long Self) known = paths.GetValueOrDefault(name);
                paths[name] = (known.Rows + 1, known.Total + row.Value, known.Self + (ends ? row.Value : 0));
            }
        }

        return paths;
    }

    private static string Name(ReadOnlyMemory<string> path) => string.Join('/', path.ToArray());

    /// <summary>
    /// Four slices of time, a partition each, every one with three services of two types, their stacks down a vocabulary
    /// that branches less as it goes deeper; each slice appended, then compacted and consolidated into objects a job writes,
    /// which keep the paths of the stacks by service and type.
    /// </summary>
    private static async Task<(VortexDataset Dataset, Sample[] Rows)> CreateAsync(
        IObjectStore store, int mostNodes = 1 << 14, int seed = 47, int slices = 4, int rollupFanout = 64, int distinct = 48, int perSlice = RowsPerSlice)
    {
        VortexDataset dataset = await VortexDataset.CreateAsync(store, Sample.Schema, new DatasetOptions
        {
            Layout = new DatasetLayout
            {
                Partition = LayoutValue.Column(nameof(Sample.At)).Bucket(1_000),
                SortKey = [LayoutValue.Column(nameof(Sample.Service)), LayoutValue.Column(nameof(Sample.Type)), LayoutValue.Column(nameof(Sample.At))],
                MergeFanout = 2,
                CalmAfter = null,
            },
            ListPaths = [new ListPaths([nameof(Sample.Stack)], ListEnd.Last, [nameof(Sample.Service), nameof(Sample.Type)])
            {
                Measures = [nameof(Sample.Value)],
                MostNodes = mostNodes,
            }],

            // Objects this small keep their table of contents and their synopses, as those of a mebibyte do, the table in
            // their entries rather than in the file that an open reads whole.
            ContentsObjectBytes = 0,
            SheetObjectBytes = 0,
            RollupFanout = rollupFanout,
            TableInFileBytes = 0,
        }, Ct);
        string[] services = ["checkout", "search", "billing"];
        string[] types = ["cpu", "alloc"];
        Random random = new Random(seed);

        // The stacks a program runs, a few dozen, each met again and again, as a profile's are.
        string[][] stacks = new string[distinct][];
        for (int s = 0; s < stacks.Length; s++)
        {
            int depth = s == 0 ? 0 : 1 + random.Next(12);
            string[] stack = new string[depth];
            int node = random.Next(3);
            for (int d = 0; d < depth; d++)
            {
                node = (node * 5) + random.Next(Math.Max(1, 3 - (d / 4)));
                stack[depth - 1 - d] = $"f{d}.{node % 61}";
            }

            if (distinct > 1_000 && depth > 0)
            {
                // As many prefixes as stacks, and more.
                stack[0] = $"leaf{s}";
            }

            stacks[s] = stack;
        }

        List<Sample> rows = [];
        for (int slice = 0; slice < slices; slice++)
        {
            Sample[] append = new Sample[perSlice];
            for (int i = 0; i < append.Length; i++)
            {
                append[i] = new Sample(
                    services[random.Next(3)], types[random.Next(2)], (slice * 1_000) + random.Next(1_000), stacks[random.Next(stacks.Length)], 1 + random.Next(500));
            }

            // Two appends a slice, which a job merges into an object of its own: an append's object keeps no paths.
            foreach (Sample[] half in (Sample[][])[append[..(perSlice / 2)], append[(perSlice / 2)..]])
            {
                await using ObjectDraft draft = dataset.StartObject();
                await draft.Writer.WriteAsync<Sample>(half, Ct);
                await dataset.AppendAsync(draft, Ct);
            }

            rows.AddRange(append);
        }

        while (await dataset.CompactAsync(cancellationToken: Ct) is not null)
        {
        }

        await dataset.ConsolidateAsync(Ct);
        return (dataset, [.. rows]);
    }

    [VortexRecord]
    public partial record struct Sample(string Service, string Type, long At, string[] Stack, long Value);

    [VortexRecord]
    public partial record struct Frame(ReadOnlyMemory<string> Path, long Rows, long Total, long Self);
}
