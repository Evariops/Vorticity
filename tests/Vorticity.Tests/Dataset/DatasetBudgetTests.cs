// The counting matrix of the read budget, over a dataset instead of over one file.
//
// WHAT THE DESIGN CLAIMS is about CONSTANTS, not about speed: a clustering-key point
// lookup costs at most R requests and B bytes, constants of the design, asserted equal across data
// objects of 1 GiB, 10 GiB and 100 GiB (sparse, only the bytes read matter) and across datasets of
// 1, 10³, 10⁵ and 10⁶ objects (synthetic leaves, the million with the measurements in
// DatasetScaleBudgetTests). Two axes, and they fail differently: the SIZE axis
// catches anything on the read path that scales with an object's length, which ReadBudgetTests
// holds for one file and which a dataset must not reintroduce; the COUNT axis catches a descent
// that walks a level instead of descending it, which no single-file test can see at all.
//
// AND A THIRD INVARIANT A COUNT CANNOT PROVE. "The dependent requests are the critical path […]
// which no total of requests can prove, since parallel requests hide in a total." Ten requests
// issued together cost one round trip and ten issued in sequence cost ten, and both are ten. So the
// third test puts a latency on the store and reads a clock: it is the only assertion here that is
// about time, and it is about time because the thing it measures is a DEPTH.
//
// THE LEAVES ARE SYNTHETIC ON THE COUNT AXIS, and they must be: a million real data
// objects is a million files, and the thing under test is the tree above them, not the files below.
// An entry is the bytes an entry is; the tree cannot tell the difference and neither can the budget.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Dataset;
using Vorticity.IO;
using Vorticity.Expressions;
using Vorticity.Indexes;
using Vorticity.Scanning;
using Vorticity.Tests.Scan;
using Vorticity.Types;
using Xunit;

namespace Vorticity.Tests.Dataset;

public sealed class DatasetBudgetTests
{
    private const ulong Seed = 0xB0D9E7_5EED;

    /// <summary>
    /// The chunker at its own defaults — 64 / 128 / 256 KiB — because that is the parameterisation
    /// the design states its fan-out, depth and request counts for. A smaller cap makes a
    /// deeper tree out of fewer entries, which is convenient and measures something else: a
    /// fan-out the design does not have. The entries below are sized to the design's own worked
    /// assumption instead, entries of about 200 bytes and pages of about 128 KiB, which is what
    /// makes its fan-out of about 650 the thing under test.
    /// </summary>
    private static CommitOptions Options() => new CommitOptions
    {
        Seed = Seed,
        Template = new CommitHeader
        {
            Version = 1,
            Layout = new DatasetLayout { SortKey = [LayoutValue.Column("k")] },
            Chunker = new ChunkerSettings(
                ProllyBoundaryRule.DefaultMinBytes,
                ProllyBoundaryRule.DefaultTargetBytes,
                ProllyBoundaryRule.DefaultMaxBytes),
        },
    };

    private static ReadOnlyMemory<byte> Key(int i) => Encoding.UTF8.GetBytes($"k{i:D9}");

    /// <summary>Four summarised columns, enough to bring an entry to about 200 bytes.</summary>
    private static ObjectSummaries Summaries(int i) => ObjectSummaries.From(
    [
        new ColumnSummary("k", FilterLiteral.From((long)i), true, FilterLiteral.From(i + 999L), true, true, 0, true),
        new ColumnSummary("amount", FilterLiteral.From(i * 1.5), true, FilterLiteral.From(i * 2.5), true, true, 3, true),
        new ColumnSummary("tenant", FilterLiteral.From($"t{i:D6}"), true, FilterLiteral.From($"t{i + 40:D6}"), true, true, 0, true),
        new ColumnSummary("region", FilterLiteral.From($"r{i % 97:D3}"), true, FilterLiteral.From($"r{i % 97:D3}"), true, true, 0, true),
    ]);

    private static DatasetOperation Add(int i) => new DatasetOperation.AddObject(
        Key(i),
        new ObjectEntry(
            CommitKey.ForData($"{i:x8}"), (UInt128)(uint)i + 1, 1_000, 1 << 20, (UInt128)(uint)i, Summaries(i)));

    /// <remarks>
    /// A million objects, two pages below what the header inlines, is the design's scale and three seconds of commits: it
    /// runs with the measurements (<see cref="DatasetScaleBudgetTests"/>). A hundred thousand already read a page below
    /// the header, where a descent that walked a level would blow past the bound.
    /// </remarks>
    [Theory]
    [InlineData(1)]
    [InlineData(1_000)]
    [InlineData(100_000)]
    public Task APointLookupCostsTheSameWhateverTheObjectCount(int objects) => PointLookupAsync(objects);

    /// <summary>A cold point lookup over a dataset of <paramref name="objects"/> objects, held to the design's constant, then warm.</summary>
    internal static async Task PointLookupAsync(int objects)
    {
        // The point-lookup constant, on the axis a single-file test cannot see. The numbers are
        // printed rather than pinned one by one: what the assertion holds is that they do not
        // GROW, which is the claim, and a ceiling nobody derived would be a number somebody chose.
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using MemoryObjectStore inner = new MemoryObjectStore();
        await using CountingObjectStore store = new CountingObjectStore(inner);

        List<DatasetOperation> operations = new List<DatasetOperation>(objects);
        for (int i = 0; i < objects; i++)
        {
            operations.Add(Add(i));
        }

        CommitResult built = await DatasetCommitter.CommitAsync(store, operations, Options(), ct);
        Assert.Equal(objects, built.Tree.Entries);

        // Cold: nothing is known, so this is the list and the header read plus the descent.
        store.Reset();
        (ulong version, CommitObject? commit) = await DatasetCommitter.LatestAsync(store, ct);
        CommitObject found = Assert.IsType<CommitObject>(commit);
        CommitPageSource pages = new CommitPageSource(store);
        pages.Open(version, found);
        DatasetTree tree = DatasetCommitter.TreeOf(found.Header);

        TreeEntry? hit = await tree.FindAsync(Key(objects / 2), pages, ct);
        Assert.True(hit.HasValue, "the key was committed and should be found");
        Assert.Equal(Key(objects / 2).ToArray(), hit.Value.Key.ToArray());

        long requests = store.Requests;
        long steps = store.DependentSteps;
        long bytes = store.BytesRead;
        Console.Out.Write(FormattableString.Invariant(
            $"DATASET BUDGET: {objects} objects, depth {tree.Depth}: a cold point lookup cost {requests} requests in {steps} dependent steps and {bytes} bytes, {pages.Reads} page read(s).\n"));

        // A commit object the read that opens it holds whole inlines none of the pages it wrote:
        // they lie in that read already, and the descent asks the store for none of them.
        if (found.Trailer is not null)
        {
            Assert.DoesNotContain(found.Header.Levels, level => level.Inlined.Any(page => page.Reference.Version == version));
            Assert.Equal(0, pages.Reads);
        }

        // THE CONSTANT: the list, the header, and at most two pages below what the header inlined
        // (0 up to ~650 objects, 1 up to ~400 000, 2 up to ~280 million). Four is the
        // ceiling the design states; a descent that walked a level would blow past it at 100 000.
        Assert.InRange(requests, 2, 4);
        Assert.InRange(steps, 2, 4);
        Assert.Equal(1, store.CountOf(ObjectOperation.List));

        // Warm, the same key on the same handle: the pages are immutable, so nothing is re-read.
        // A DIFFERENT key is a different page and is not warm, which is the honest half of
        // pages being cacheable forever: the cache holds what was read, not what could be.
        store.Reset();
        Assert.True((await tree.FindAsync(Key(objects / 2), pages, ct)).HasValue);
        Assert.Equal(0, store.Requests);
    }

    [Fact]
    public async Task AWalkPrefetchesItsSiblingsAWindowAtATime()
    {
        // An in-order walk of a level's tree, children prefetched in parallel. A cold walk over
        // every leaf of a two-level tree: the leaves are read a window ahead, so the dependent
        // steps are about one per window, not one per leaf -- while the requests, which a total
        // counts, are still one per leaf.
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using MemoryObjectStore inner = new MemoryObjectStore();
        await using SlowStore slow = inner.WithLatency(TimeSpan.Zero);
        await using CountingObjectStore store = new CountingObjectStore(slow);
        List<DatasetOperation> operations = new List<DatasetOperation>(40_000);
        for (int i = 0; i < 40_000; i++)
        {
            operations.Add(Add(i));
        }

        await DatasetCommitter.CommitAsync(store, operations, Options(), ct);

        // A latency, because a store that answers synchronously never has two requests in flight
        // and every request is its own step whatever the walk does -- the same reason the next test
        // injects one.
        slow.Latency = TimeSpan.FromMilliseconds(2);
        store.Reset();
        (ulong version, CommitObject? commit) = await DatasetCommitter.LatestAsync(store, ct);
        CommitObject found = Assert.IsType<CommitObject>(commit);
        CommitPageSource pages = new CommitPageSource(store) { Reading = version };
        pages.Know(version, found.HeaderEnd);
        DatasetTree tree = DatasetCommitter.TreeOf(found.Header);
        Assert.Equal(2, tree.Depth);

        long entries = 0;
        await foreach (TreeEntry entry in tree.EnumerateAsync(pages, ct))
        {
            entries++;
        }

        Assert.Equal(40_000, entries);
        long leaves = pages.Reads - 1;
        long steps = store.DependentSteps;
        Console.Out.Write(FormattableString.Invariant(
            $"DATASET WALK: {leaves} leaves read in {store.Requests} requests and {steps} dependent steps, a window of {DatasetTree.PrefetchWindow}.\n"));
        Assert.True(leaves > 3 * DatasetTree.PrefetchWindow, $"only {leaves} leaves: the tree is too small to show a window");
        Assert.True(steps <= 4 + (leaves / DatasetTree.PrefetchWindow * 2), $"{steps} dependent steps for {leaves} leaves");
        Assert.True(steps < leaves / 2, $"{steps} dependent steps for {leaves} leaves is a sequential walk");
    }

    [Fact]
    public async Task TheDependentStepsAreTheCriticalPathAndNotTheRequestCount()
    {
        // The third invariant: the in-memory store injects a latency λ and no CPU cost, and a
        // cold clustering-key lookup completes within D × λ, D its count of dependent requests,
        // which no total of requests can prove, since parallel requests hide in a total. So this
        // one reads a clock.
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using MemoryObjectStore inner = new MemoryObjectStore();
        await using SlowStore slow = inner.WithLatency(TimeSpan.Zero);
        await using CountingObjectStore store = new CountingObjectStore(slow);

        List<DatasetOperation> operations = new List<DatasetOperation>(2_000);
        for (int i = 0; i < 2_000; i++)
        {
            operations.Add(Add(i));
        }

        await DatasetCommitter.CommitAsync(store, operations, Options(), ct);

        TimeSpan latency = TimeSpan.FromMilliseconds(20);
        slow.Latency = latency;
        store.Reset();

        Stopwatch clock = Stopwatch.StartNew();
        (ulong version, CommitObject? commit) = await DatasetCommitter.LatestAsync(store, ct);
        CommitObject found = Assert.IsType<CommitObject>(commit);
        CommitPageSource pages = new CommitPageSource(store);
        pages.Open(version, found);
        DatasetTree tree = DatasetCommitter.TreeOf(found.Header);
        Assert.NotNull(await tree.FindAsync(Key(1_000), pages, ct));
        clock.Stop();

        long steps = store.DependentSteps;
        Console.Out.Write(FormattableString.Invariant(
            $"DATASET LATENCY: a cold lookup over 2 000 objects took {clock.ElapsedMilliseconds} ms of {latency.TotalMilliseconds} ms per request, in {steps} dependent steps for {store.Requests} requests.\n"));

        // A LOWER BOUND AND NO UPPER ONE, deliberately. The lower bound is the claim: the lookup
        // waited for its round trips, one after another, so the clock saw the DEPTH and not the
        // count. An upper bound would be a wall-clock ceiling in the test suite, which this
        // repository keeps out of CI on purpose — the suite runs its classes in parallel, and a
        // ceiling that a busy machine breaks is a flake, not a measurement. What an upper bound
        // would buy is proof that parallel requests do not add up, and a descent of three
        // sequential requests has none to hide.
        Assert.True(
            clock.Elapsed.TotalMilliseconds >= (steps - 1) * latency.TotalMilliseconds,
            $"{steps} dependent steps at {latency.TotalMilliseconds} ms each cannot take {clock.ElapsedMilliseconds} ms");

        // And warm costs no round trip at all: every page the cold lookup read stays cached.
        store.Reset();
        Assert.True((await tree.FindAsync(Key(1_000), pages, ct)).HasValue);
        Assert.Equal(0, store.Requests);
    }

    [Fact]
    public async Task ACommitCostsThreeRequestsAndOneMoreWhenItsLeafIsNotInTheHeader()
    {
        // A commit costs three dependent requests: the List, the read of N's header, the
        // creation. An iteration costs depth + 2: the header of N+1, the touched leaves, the
        // creation. BOTH ARE TRUE, and what decides which is the header's inlining: a header
        // carries the pages its own commit wrote, up to 192 KiB. Here one commit wrote the whole
        // tree, so while the tree fits the header carries the leaf the next commit touches and
        // the total is three. Once the tree outgrows what the header inlines, the touched leaf
        // is a read of its own and the total is four, as it is for a leaf an earlier commit
        // wrote. That is the whole story of this number, and it is why the assertion below is a
        // range with an explanation rather than a constant.
        CancellationToken ct = TestContext.Current.CancellationToken;
        int[] sizes = [1, 1_000, 100_000];
        long[] steps = new long[sizes.Length];
        long[] written = new long[sizes.Length];
        for (int at = 0; at < sizes.Length; at++)
        {
            await using MemoryObjectStore inner = new MemoryObjectStore();
            await using CountingObjectStore store = new CountingObjectStore(inner);
            List<DatasetOperation> operations = new List<DatasetOperation>(sizes[at]);
            for (int i = 0; i < sizes[at]; i++)
            {
                operations.Add(Add(i));
            }

            await DatasetCommitter.CommitAsync(store, operations, Options(), ct);

            store.Reset();
            CommitResult one = await DatasetCommitter.CommitAsync(store, [Add(sizes[at] + 1)], Options(), ct);
            steps[at] = store.DependentSteps;
            written[at] = store.BytesWritten;
            Assert.Equal(sizes[at] + 1, one.Tree.Entries);
            Assert.Equal(1, one.Attempts);
        }

        Console.Out.Write(FormattableString.Invariant(
            $"DATASET COMMIT COST: one object added to {sizes[0]}, {sizes[1]} and {sizes[2]} objects cost {steps[0]}, {steps[1]} and {steps[2]} dependent steps and wrote {written[0]}, {written[1]} and {written[2]} bytes.\n"));

        // Three while the inlining covers the path, four when it does not, and never a function of
        // the object count: a commit that walked the objects would be off by orders of magnitude
        // here, not by one.
        Assert.Equal(3, steps[0]);
        Assert.Equal(3, steps[1]);
        Assert.InRange(steps[2], 3, 4);
    }

    [Fact]
    public async Task AnEqualityOnANonClusteringColumnCostsAConstantPlusOneTermPerUnrefutedObject()
    {
        // Second invariant: an equality lookup through a Bloom or sorted run on a non-clustering
        // column costs at most R′ requests plus a term proportional to the objects the summaries
        // could not refute, with the constant part asserted across object counts. REAL objects
        // here, because the term is what opening an object and asking its Bloom costs, which no
        // synthetic leaf has. Two layouts of the same values: DISJOINT, where every object's
        // `measure` range is its own and the summaries refute all but the one that holds the key;
        // and INTERLEAVED, where every range spans the whole column, the summaries refute nothing,
        // and each object's Bloom does. The difference between the two, per refuted object, is the
        // term; it must be one number whatever the count.
        //
        // WHAT THIS DOES NOT SHOW: these objects are smaller than an open's first read, so the term
        // is the open's cost and says nothing about the bytes a Bloom saves inside an object. That
        // is the single-file half of the matrix, ReadBudgetTests, on sparse files of 1.31 and
        // 13.1 GiB.
        Decoders.EnsureRegistered();
        int[] counts = [4, 16, 48];
        long[] constant = new long[counts.Length];
        double[] term = new double[counts.Length];
        for (int at = 0; at < counts.Length; at++)
        {
            (long disjoint, long opened) = await EqualityLookupAsync(counts[at], interleaved: false);
            (long interleaved, long all) = await EqualityLookupAsync(counts[at], interleaved: true);
            Assert.Equal(1, opened);
            Assert.Equal(counts[at], all);
            constant[at] = disjoint;
            term[at] = (double)(interleaved - disjoint) / (counts[at] - 1);
        }

        Console.Out.Write(FormattableString.Invariant(
            $"DATASET BUDGET, INVARIANT 2: over {counts[0]}, {counts[1]} and {counts[2]} objects an equality on a Bloom-indexed column cost {constant[0]}, {constant[1]} and {constant[2]} requests when the summaries refute the rest, and {term[0]:F2}, {term[1]:F2} and {term[2]:F2} requests per object they cannot refute.\n"));

        Assert.Equal(constant[0], constant[1]);
        Assert.Equal(constant[0], constant[2]);
        Assert.True(term[0] >= 1, "an object the summaries cannot refute costs at least its open");
        Assert.Equal(term[0], term[1]);
        Assert.Equal(term[0], term[2]);
    }

    /// <summary>
    /// A cold equality on <c>measure</c> over <paramref name="objects"/> real objects, and what it
    /// cost: the requests after the dataset is open, and the objects the summaries left to open.
    /// </summary>
    private static async Task<(long Requests, long Opened)> EqualityLookupAsync(int objects, bool interleaved)
    {
        const int rows = 256;
        DTypeArena types = new DTypeArena();
        DType i64 = types.Primitive(PType.I64, Nullability.NonNullable);
        DType schema = types.Struct(["key", "measure"], [i64, i64], Nullability.NonNullable);
        DatasetOptions options = new DatasetOptions
        {
            Seed = Seed,
            Layout = new DatasetLayout { SortKey = [LayoutValue.Column("key")] },
            Write = new VortexWriteOptions
            {
                RowBlockSize = 128,
                WritePolicy = WritePolicy.None
                    .For("key", IndexSpec.SortedRuns.AsRequired())
                    .For("measure", IndexSpec.Bloom(falsePositivePpm: 100)),
            },
        };

        await using MemoryObjectStore inner = new MemoryObjectStore();
        await using CountingObjectStore store = new CountingObjectStore(inner);
        await using (VortexDataset writer = await VortexDataset.CreateAsync(store, schema, options))
        {
            for (int o = 0; o < objects; o++)
            {
                long[] keys = new long[rows];
                long[] measures = new long[rows];
                for (int r = 0; r < rows; r++)
                {
                    keys[r] = ((long)o * rows) + r;
                    measures[r] = 2L * (interleaved ? ((long)r * objects) + o : ((long)o * rows) + r);
                }

                await writer.AppendAsync(OneBatch(types, schema, keys, measures));
            }
        }

        // The key is in object `objects / 2`, row 100, in both layouts; nothing else holds it.
        long sought = 2L * (interleaved ? (100L * objects) + (objects / 2) : ((long)(objects / 2) * rows) + 100);
        await using VortexDataset dataset = await VortexDataset.OpenAsync(store, options);
        store.Reset();
        DatasetScanCounters metrics = new DatasetScanCounters();
        long found = await dataset.ScanBuilder()
            .Where(Expr.Eq(Expr.Field("measure"), Expr.Literal(FilterLiteral.From(sought))))
            .WithMetrics(metrics)
            .CountAsync();
        Assert.Equal(1, found);
        return (store.Requests, metrics.ObjectsOpened);
    }

    /// <summary>
    /// An open for a read of rows reads whole an object that goes past its tail by the joined gap at most, 320 KiB at the
    /// remote tier, and the read of its rows then asks the store for nothing more. Any other open of it, and every open of
    /// a larger object, reads the tail alone.
    /// </summary>
    [Fact]
    public async Task AReadOfRowsOpensWholeAnObjectALittlePastItsTail()
    {
        Decoders.EnsureRegistered();
        CancellationToken ct = TestContext.Current.CancellationToken;
        DTypeArena types = new DTypeArena();
        DType i64 = types.Primitive(PType.I64, Nullability.NonNullable);
        DType schema = types.Struct(["key", "measure"], [i64, i64], Nullability.NonNullable);
        DatasetOptions options = new DatasetOptions { Seed = Seed, Layout = new DatasetLayout { SortKey = [LayoutValue.Column("key")] } };
        long whole = ObjectCache.WholeBytesUnder(CostProfile.Remote);
        Assert.Equal(320L << 10, whole);

        foreach (int rows in new[] { 12_000, 60_000 })
        {
            // Measures no encoding shrinks, eight bytes a row: some 100 KB, within the bound, then some 500 KB, past it.
            Random random = new Random(rows);
            long[] keys = [.. Enumerable.Range(0, rows).Select(row => (long)row)];
            long[] measures = [.. keys.Select(_ => random.NextInt64())];
            await using MemoryObjectStore inner = new MemoryObjectStore();
            await using CountingObjectStore store = new CountingObjectStore(inner);
            await using (VortexDataset writer = await VortexDataset.CreateAsync(store, schema, options, ct))
            {
                await writer.AppendAsync(OneBatch(types, schema, keys, measures), ct);
            }

            // An open that reads no row: the tail, from a boundary of 64 bytes.
            ObjectEntry entry;
            await using (VortexDataset dataset = await VortexDataset.OpenAsync(store, options, ct))
            {
                List<ObjectEntry> entries = [];
                await foreach (PositionedObject held in dataset.WalkAsync(null, 0, long.MaxValue, null, ct))
                {
                    entries.Add(held.Entry);
                }

                entry = Assert.Single(entries);
                store.Reset();
                await using (ObjectLease lease = await dataset.RentAsync(entry, ct))
                {
                    Assert.Equal(rows, lease.File.RowCount);
                }

                Assert.Equal(1, store.Requests);
                Assert.InRange(store.BytesRead, ObjectEntry.FirstReadBytes, ObjectEntry.FirstReadBytes + 63);
            }

            bool within = entry.Bytes <= whole;
            Assert.True(entry.Bytes > ObjectEntry.FirstReadBytes, $"an object of {entry.Bytes} bytes comes whole with any open");
            Assert.Equal(rows == 12_000, within);

            // An open for a read of rows: the object, when it is within the bound.
            await using (VortexDataset dataset = await VortexDataset.OpenAsync(store, options, ct))
            {
                store.Reset();
                await using (ObjectLease lease = await dataset.RentAsync(entry, ct, rows: true))
                {
                    Assert.Equal(rows, lease.File.RowCount);
                }

                Assert.Equal(1, store.Requests);
                if (within)
                {
                    Assert.Equal(entry.Bytes, store.BytesRead);
                }
                else
                {
                    Assert.InRange(store.BytesRead, ObjectEntry.FirstReadBytes, ObjectEntry.FirstReadBytes + 63);
                }
            }

            // A scan of its rows, cold: one request for an object within the bound, the tail then the data for the other.
            await using (VortexDataset dataset = await VortexDataset.OpenAsync(store, options, ct))
            {
                store.Reset();
                long read = 0;
                await foreach (RecordBatch batch in dataset.ScanBuilder().ExecuteAsync(ct))
                {
                    using (batch)
                    {
                        read += batch.RowCount;
                    }
                }

                Console.Out.Write(FormattableString.Invariant(
                    $"DATASET BUDGET, WHOLE OPEN: the rows of an object of {entry.Bytes} bytes read cold in {store.Requests} request(s) and {store.BytesRead} bytes.\n"));
                Assert.Equal(rows, read);
                if (within)
                {
                    Assert.Equal(1, store.Requests);
                    Assert.Equal(entry.Bytes, store.BytesRead);
                }
                else
                {
                    Assert.True(store.Requests >= 2, $"an object of {entry.Bytes} bytes read in {store.Requests} request(s)");
                }
            }
        }
    }

    [Fact]
    public async Task AnObjectWhoseFooterPassesTheFirstReadOpensInOneRequest()
    {
        // A table of 1,500 columns: their dtype, layouts and statistics put the footer past the 64 KiB
        // an open reads first. The entry records the footer's length and an open reads it in one
        // request; the same entry without it takes two. The commit that adds such an entry is
        // written in format 4.
        Decoders.EnsureRegistered();
        CancellationToken ct = TestContext.Current.CancellationToken;
        const int rows = 256;
        const int columns = 1_500;
        DTypeArena types = new DTypeArena();
        DType i64 = types.Primitive(PType.I64, Nullability.NonNullable);
        string[] names = [.. Enumerable.Range(0, columns).Select(column => column == 0 ? "key" : FormattableString.Invariant($"c{column:D4}"))];
        DType schema = types.Struct(names, [.. names.Select(_ => i64)], Nullability.NonNullable);
        DatasetOptions options = new DatasetOptions { Seed = Seed, Layout = new DatasetLayout { SortKey = [LayoutValue.Column("key")] } };

        await using MemoryObjectStore inner = new MemoryObjectStore();
        await using CountingObjectStore store = new CountingObjectStore(inner);
        await using (VortexDataset writer = await VortexDataset.CreateAsync(store, schema, options, ct))
        {
            await writer.AppendAsync(WideBatch(schema, i64, columns, rows), ct);
        }

        await using VortexDataset dataset = await VortexDataset.OpenAsync(store, options, ct);
        List<ObjectEntry> entries = [];
        await foreach (PositionedObject held in dataset.WalkAsync(null, 0, long.MaxValue, null, ct))
        {
            entries.Add(held.Entry);
        }

        ObjectEntry entry = Assert.Single(entries);
        Assert.InRange(entry.FooterBytes, ObjectEntry.FirstReadBytes + 1, entry.Bytes);

        store.Reset();
        await using (ObjectLease lease = await dataset.RentAsync(entry, ct))
        {
            Assert.Equal(rows, lease.File.RowCount);
        }

        long described = store.Requests;
        ObjectEntry silent = new ObjectEntry(entry.Key, entry.Uid, entry.Rows, entry.Bytes, entry.Hash, entry.Fragments, entry.Summaries);
        await using VortexDataset other = await VortexDataset.OpenAsync(store, options, ct);
        store.Reset();
        await using (ObjectLease lease = await other.RentAsync(silent, ct))
        {
            Assert.Equal(rows, lease.File.RowCount);
        }

        Console.Out.Write(FormattableString.Invariant(
            $"DATASET BUDGET, OPEN: a footer of {entry.FooterBytes} bytes opened in {described} request(s) with its length in the entry, {store.Requests} without.\n"));
        Assert.Equal(1, described);
        Assert.Equal(2, store.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnObjectSentAsItIsWrittenIsDescribedAsOneHeldWhole(bool encrypted)
    {
        // The same rows, an object of most of a mebibyte: held whole and described from memory, or past
        // a threshold of 64 KiB sent to the store as it is written and described from the tail its sink
        // kept, with no read of it from the store. The entries say the same of their objects, their
        // leaves sit at the same keys, and the rows read back the same.
        Decoders.EnsureRegistered();
        CancellationToken ct = TestContext.Current.CancellationToken;
        using VortexKeyring? keyring = encrypted ? Sealing.SealedObjects.Keyring() : null;
        await using VortexSession session = VortexSession.Create(o => o.Keyring = keyring);
        DTypeArena types = new DTypeArena();
        DType i64 = types.Primitive(PType.I64, Nullability.NonNullable);
        DType schema = types.Struct(["key", "measure"], [i64, i64], Nullability.NonNullable);
        Random draw = new Random(0x57_4EA);
        long[] keys = [.. Enumerable.Range(0, 60_000).Select(row => (long)((row * 7919) % 60_000))];
        long[] measures = [.. keys.Select(_ => draw.NextInt64())];
        List<(ObjectEntry Entry, ReadOnlyMemory<byte> TreeKey)> described = [];
        List<long> sums = [];
        foreach (long streamedFrom in new long[] { ObjectSegmentSink.DefaultStreamedFromBytes, 64 << 10 })
        {
            DatasetOptions options = new DatasetOptions
            {
                Seed = Seed,
                Layout = new DatasetLayout { SortKey = [LayoutValue.Column("key")] },
                Session = session,
                Encrypted = encrypted,
                StreamedObjectBytes = streamedFrom,
            };
            await using MemoryObjectStore memory = new MemoryObjectStore();
            DataReads store = new DataReads(memory);
            await using VortexDataset dataset = await VortexDataset.CreateAsync(store, schema, options, ct);
            await dataset.AppendAsync(OneBatch(types, schema, keys, measures), ct);
            Assert.Equal(0, store.Reads);
            await foreach (PositionedObject held in dataset.WalkAsync(null, 0, long.MaxValue, null, ct))
            {
                described.Add((held.Entry, held.TreeKey));
            }

            sums.Add(await dataset.ScanBuilder().Where(Expr.Gt(Expr.Field("measure"), Expr.Literal(FilterLiteral.From(0L)))).CountAsync(ct));
        }

        Assert.Equal(2, described.Count);
        (ObjectEntry held0, ReadOnlyMemory<byte> heldKey) = described[0];
        (ObjectEntry streamed, ReadOnlyMemory<byte> streamedKey) = described[1];
        Assert.True(held0.Bytes > 64 << 10, $"an object of {held0.Bytes} bytes does not pass the threshold");
        Assert.Equal((held0.Rows, held0.Summaries), (streamed.Rows, streamed.Summaries));
        Assert.Equal(heldKey[..^VortexDataset.UidBytes].ToArray(), streamedKey[..^VortexDataset.UidBytes].ToArray());
        Assert.Equal(sums[0], sums[1]);
    }

    /// <summary>A store that counts the reads of data objects.</summary>
    private sealed class DataReads(IObjectStore inner) : ForwardingStore(inner)
    {
        internal int Reads { get; private set; }

        public override ValueTask<ObjectRead> ReadAsync(string key, long offset, Memory<byte> destination, string? ifToken, CancellationToken cancellationToken)
        {
            Reads += key.StartsWith(CommitKey.DataPrefix, StringComparison.Ordinal) ? 1 : 0;
            return base.ReadAsync(key, offset, destination, ifToken, cancellationToken);
        }

        public override ValueTask<ObjectRead> ReadTailAsync(string key, Memory<byte> destination, CancellationToken cancellationToken)
        {
            Reads += key.StartsWith(CommitKey.DataPrefix, StringComparison.Ordinal) ? 1 : 0;
            return base.ReadTailAsync(key, destination, cancellationToken);
        }
    }

    /// <summary>One batch of <paramref name="columns"/> long columns, the first the key, the others the row times the column.</summary>
    private static async IAsyncEnumerable<RecordBatch> WideBatch(DType schema, DType i64, int columns, int rows)
    {
        await Task.Yield();
        CanonicalArena arena = new CanonicalArena();
        int[] children = new int[columns];
        for (int column = 0; column < columns; column++)
        {
            long[] values = [.. Enumerable.Range(0, rows).Select(row => (long)row * (column + 1))];
            children[column] = arena.AddPrimitive(i64, rows, Validity.NonNullable, PType.I64, Buffer(arena, values));
        }

        int root = arena.AddStruct(schema, rows, Validity.NonNullable, children);
        yield return new RecordBatch(arena, root, 0);
    }

    private static async IAsyncEnumerable<RecordBatch> OneBatch(
        DTypeArena types, DType schema, long[] keys, long[] measures)
    {
        await Task.Yield();
        CanonicalArena arena = new CanonicalArena();
        DType i64 = types.Primitive(PType.I64, Nullability.NonNullable);
        int key = arena.AddPrimitive(i64, keys.Length, Validity.NonNullable, PType.I64, Buffer(arena, keys));
        int measure = arena.AddPrimitive(i64, measures.Length, Validity.NonNullable, PType.I64, Buffer(arena, measures));
        int root = arena.AddStruct(schema, keys.Length, Validity.NonNullable, [key, measure]);
        yield return new RecordBatch(arena, root, 0);
    }

    private static VortexBuffer Buffer(CanonicalArena arena, long[] values)
    {
        VortexBuffer buffer = arena.Allocate(values.Length * sizeof(long), sizeof(long), out Span<byte> bytes);
        MemoryMarshal.Cast<long, byte>(values).CopyTo(bytes);
        return buffer;
    }
}

/// <summary>
/// The budgets the design states at its own scale, a million objects and more: they hold the constant where the design
/// says it holds, which takes seconds a unit test should not pay, so they run with the measurements, in CI's runner of
/// its own, in tests/runs-alone.sh and in bench/gate.sh.
/// </summary>
[CollectionDefinition(nameof(DesignScaleCollection), DisableParallelization = true)]
public sealed class DesignScaleCollection
{
}

/// <summary>The point lookup's constant over a million objects: two pages below what the header inlines, four requests at most.</summary>
[Collection(nameof(DesignScaleCollection))]
[Trait("Category", "RunsAlone")]
public sealed class DatasetScaleBudgetTests
{
    [Fact]
    public Task APointLookupOverAMillionObjectsCostsWhatItDoesOverOne() => DatasetBudgetTests.PointLookupAsync(1_000_000);
}
