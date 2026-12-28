// The pages a handle keeps from one version it reads to the next, and the version its own commit
// created, which it reads as it wrote it.
//
// A PAGE IS IMMUTABLE AND OUTLIVES ITS VERSION: every version names the pages its commit did not
// rewrite by the references an earlier version gave them, so what a handle read at one version it
// has for the next. The handle tests hold a refresh to that -- a walk of a tree too large for its
// header, done again after another writer changed one object, asks the store for what changed and
// nothing else -- and hold the cache to being what saves the reads, since a handle given none
// reads the tree again. The objects are entries only: a walk reads the tree, never an object.
//
// The session's synopsis cache keeps the pages on the disk, by their hash, for the handles opened later: a
// restart walks the tree with no request, a page the disk holds torn is read again from the store, and a
// sealed dataset's pages are kept as the store holds them, the frames that hold each and the header of its
// commit object, which a restart decrypts.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO.Hashing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Dataset;
using Vorticity.Expressions;
using Vorticity.IO;
using Vorticity.Scanning;
using Vorticity.Tests.Scan;
using Vorticity.Types;
using Xunit;

namespace Vorticity.Tests.Dataset;

public sealed class DatasetPageCacheTests
{
    private const ulong Seed = 0xCA_C4E5_EED;

    /// <summary>Enough objects of about 200 bytes that the tree's leaves pass what a header carries.</summary>
    private const int Objects = 20_000;

    [Fact]
    public void ACacheKeepsItsBudgetAndLetsTheLeastRecentlyUsedPageGoFirst()
    {
        PageCache cache = new PageCache(100);
        (PageReference first, byte[] one) = Page(1, 40);
        (PageReference second, byte[] two) = Page(2, 40);
        (PageReference third, byte[] three) = Page(3, 40);
        cache.Add(first, one);
        cache.Add(second, two);
        Assert.True(cache.TryGet(first, out _));

        // The second is now the least recently used, and the third takes its room.
        cache.Add(third, three);
        Assert.False(cache.TryGet(second, out _));
        Assert.True(cache.TryGet(first, out ReadOnlyMemory<byte> kept));
        Assert.True(kept.Span.SequenceEqual(one));
        Assert.True(cache.TryGet(third, out _));
        Assert.Equal((80, 2), (cache.Size, cache.Count));

        // A page past the whole budget is never kept, and takes nothing out.
        (PageReference huge, byte[] big) = Page(4, 101);
        cache.Add(huge, big);
        Assert.False(cache.TryGet(huge, out _));
        Assert.Equal(2, cache.Count);
    }

    [Fact]
    public void ACacheHoldsTheRegionsOfTheLastVersionsItWasGiven()
    {
        PageCache cache = new PageCache(0);
        for (ulong version = 1; version <= PageCache.HeldVersions; version++)
        {
            cache.Hold(version, new byte[version]);
        }

        Assert.True(cache.TryGetHeld(1, out ReadOnlyMemory<byte> region));
        Assert.Equal(1, region.Length);
        cache.Hold(PageCache.HeldVersions + 1, new byte[3]);
        Assert.False(cache.TryGetHeld(1, out _));
        Assert.True(cache.TryGetHeld(2, out region));
        Assert.Equal(2, region.Length);
        Assert.True(cache.TryGetHeld(PageCache.HeldVersions + 1, out region));
        Assert.Equal(3, region.Length);

        // A version opened again is held as the latest read found it, and keeps its place.
        cache.Hold(2, new byte[5]);
        Assert.True(cache.TryGetHeld(2, out region));
        Assert.Equal(5, region.Length);
        cache.Hold(PageCache.HeldVersions + 2, new byte[1]);
        Assert.False(cache.TryGetHeld(2, out _));
    }

    [Fact]
    public void AVersionHeldAgainAfterItWasLetGoIsAmongTheNewest()
    {
        PageCache cache = new PageCache(0);
        for (ulong version = 1; version <= 5; version++)
        {
            cache.Hold(version, new byte[1]);
        }

        // Let go of as a replaced object is, then held again from a fresh open: the oldest held is
        // now 2, and it goes first.
        cache.Forget(1);
        cache.Hold(1, new byte[2]);
        for (ulong version = 6; version <= PageCache.HeldVersions + 1; version++)
        {
            cache.Hold(version, new byte[1]);
        }

        Assert.False(cache.TryGetHeld(2, out _));
        Assert.True(cache.TryGetHeld(1, out ReadOnlyMemory<byte> region));
        Assert.Equal(2, region.Length);
        Assert.True(cache.TryGetHeld(3, out _));
    }

    [Fact]
    public void ACacheRemembersAVersionsStartUntilItHasLearnedAsManyNewerOnes()
    {
        PageCache cache = new PageCache(0);
        for (ulong version = 1; version <= PageCache.MaxStarts; version++)
        {
            cache.AddStart(version, (long)version * 10);
        }

        Assert.True(cache.TryGetStart(1, out long start));
        Assert.Equal(10, start);
        cache.AddStart(PageCache.MaxStarts + 1, 7);
        Assert.False(cache.TryGetStart(1, out _));
        Assert.True(cache.TryGetStart(2, out start));
        Assert.Equal(20, start);
        Assert.True(cache.TryGetStart(PageCache.MaxStarts + 1, out start));
        Assert.Equal(7, start);

        // The latest learned wins: a version's object read again is the one there now.
        cache.AddStart(2, 21);
        Assert.True(cache.TryGetStart(2, out start));
        Assert.Equal(21, start);
    }

    [Fact]
    public async Task APageAVersionWroteInsideItsOpenReadServesALaterSourceWithoutARequest()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using MemoryObjectStore inner = new MemoryObjectStore();
        await using CountingObjectStore store = new CountingObjectStore(inner);
        await DatasetCommitter.CommitAsync(store, [Add(0), Add(2), Add(4)], new CommitOptions { Seed = Seed }, ct);
        (ulong version, CommitObject? commit) = await DatasetCommitter.LatestAsync(store, ct);
        CommitObject opened = Assert.IsType<CommitObject>(commit);
        DatasetTree tree = DatasetLevels.Of(opened.Header)[1];
        Assert.Equal(1, tree.Depth);

        // The version's one leaf lies in the region its open read holds, not in its header.
        Assert.DoesNotContain(opened.Header.Levels, level => level.Inlined.Any(page => page.Reference == tree.Root));

        // No budget for pages read from the store: only the region the first source held can answer.
        PageCache cache = new PageCache(0);
        new CommitPageSource(store, cache).Open(version, opened);
        CommitPageSource later = new CommitPageSource(store, cache);
        Assert.False(later.TryGetKnown(tree.Root, out _));
        store.Reset();
        ReadOnlyMemory<byte> leaf = await later.ReadPageAsync(tree.Root, ct);
        Assert.Equal(3, TreePage.ReadLeaf(leaf).Count);
        Assert.Equal(0, store.Requests);
    }

    [Fact]
    public async Task ARegionThatNoLongerHoldsAPageIsLetGoAndThePageReadFromTheStore()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using MemoryObjectStore inner = new MemoryObjectStore();
        await using CountingObjectStore store = new CountingObjectStore(inner);
        await DatasetCommitter.CommitAsync(store, [Add(0), Add(2), Add(4)], new CommitOptions { Seed = Seed }, ct);
        (ulong version, CommitObject? commit) = await DatasetCommitter.LatestAsync(store, ct);
        CommitObject opened = Assert.IsType<CommitObject>(commit);
        DatasetTree tree = DatasetLevels.Of(opened.Header)[1];

        // Held from an object that is not the one there now: no page of it hashes to its reference.
        PageCache cache = new PageCache(0);
        cache.Hold(version, new byte[opened.Held.Length]);
        cache.AddStart(version, opened.HeaderEnd);
        CommitPageSource later = new CommitPageSource(store, cache);
        store.Reset();
        ReadOnlyMemory<byte> leaf = await later.ReadPageAsync(tree.Root, ct);
        Assert.Equal(3, TreePage.ReadLeaf(leaf).Count);
        Assert.Equal(1, store.Requests);
        Assert.False(cache.TryGetHeld(version, out _));
    }

    [Fact]
    public async Task APageOfAnOlderVersionCostsOneRequestOnceTheHandleKnowsWhereItsPagesStart()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using MemoryObjectStore inner = new MemoryObjectStore();
        await using CountingObjectStore store = new CountingObjectStore(inner);
        await DatasetCommitter.CommitAsync(store, [.. Enumerable.Range(0, Objects).Select(i => Add(2L * i))], new CommitOptions { Seed = Seed }, ct);
        (ulong version, CommitObject? commit) = await DatasetCommitter.LatestAsync(store, ct);
        CommitObject opened = Assert.IsType<CommitObject>(commit);
        DatasetTree tree = DatasetLevels.Of(opened.Header)[1];
        PageCache cache = new PageCache(0);
        CommitPageSource first = new CommitPageSource(store, cache);
        first.Open(version, opened);
        Assert.True(first.TryGetKnown(tree.Root, out ReadOnlyMemory<byte> top));
        PageReference last = TreePage.ReadInternal(top)[^1].Child;

        // A source that never opened this version, as one for a later version is: on its own it
        // reads where the version's pages start, then the page. Through the cache the first
        // source filled, the page is the one request.
        foreach ((PageCache? through, long requests) in new (PageCache?, long)[] { (null, 2), (cache, 1) })
        {
            CommitPageSource later = new CommitPageSource(store, through);
            store.Reset();
            _ = await later.ReadPageAsync(last, ct);
            Assert.Equal(requests, store.Requests);
        }
    }

    [Fact]
    public async Task AStartLearnedOfAnObjectSinceWrittenAgainIsReadAgainFromItsPreamble()
    {
        // A version's object removed as torn and written again may start its pages elsewhere: the
        // page read where the start learned before says does not hash, the preamble is read, and
        // the page is read where the object starts now, which the handle keeps from then on.
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using MemoryObjectStore inner = new MemoryObjectStore();
        await using CountingObjectStore store = new CountingObjectStore(inner);
        await DatasetCommitter.CommitAsync(store, [.. Enumerable.Range(0, Objects).Select(i => Add(2L * i))], new CommitOptions { Seed = Seed }, ct);
        (ulong version, CommitObject? commit) = await DatasetCommitter.LatestAsync(store, ct);
        CommitObject opened = Assert.IsType<CommitObject>(commit);
        PageCache cache = new PageCache(0);
        CommitPageSource first = new CommitPageSource(store, cache);
        first.Open(version, opened);
        Assert.True(first.TryGetKnown(DatasetLevels.Of(opened.Header)[1].Root, out ReadOnlyMemory<byte> top));
        PageReference last = TreePage.ReadInternal(top)[^1].Child;

        cache.AddStart(version, opened.HeaderEnd + 8);
        CommitPageSource later = new CommitPageSource(store, cache);
        store.Reset();
        ReadOnlyMemory<byte> page = await later.ReadPageAsync(last, ct);
        Assert.Equal(TreePageKind.Leaf, TreePage.KindOf(page.Span));
        Assert.Equal(3, store.Requests);
        Assert.True(cache.TryGetStart(version, out long start));
        Assert.Equal(opened.HeaderEnd, start);
    }

    /// <summary>
    /// A commit of objects all over a level reads the leaves they go to side by side: a store that answers the first of them
    /// once another is asked serves it. Each is asked once, by the searches and the rewrite together.
    /// </summary>
    [Fact]
    public async Task ACommitReadsTheLeavesItsObjectsGoToSideBySide()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using MemoryObjectStore inner = new MemoryObjectStore();
        CommitOptions options = new CommitOptions { Seed = Seed };
        await DatasetCommitter.CommitAsync(inner, [.. Enumerable.Range(0, Objects).Select(i => Add(2L * i))], options, ct);

        PairedReads store = new PairedReads(inner);
        DatasetOperation[] added = [.. Enumerable.Range(0, 100).Select(i => Add((400L * i) + 1))];
        CommitResult result = await DatasetCommitter.CommitAsync(store, added, options, ct);
        Assert.All(result.Outcomes, outcome => Assert.Equal(OperationOutcome.Applied, outcome));
        Assert.True(store.Asked.Count > 10, $"{store.Asked.Count} pages");
        Assert.All(store.Asked.Values, times => Assert.Equal(1, times));
        DatasetTree tree = result.Levels[1];
        Assert.Equal(Objects + added.Length, tree.Entries);
        foreach (DatasetOperation operation in added)
        {
            Assert.NotNull(await tree.FindAsync(((DatasetOperation.AddObject)operation).Key, result.Pages, ct));
        }
    }

    [Fact]
    public async Task AHeaderSaysWhereThePagesItNamesStart()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using MemoryObjectStore inner = new MemoryObjectStore();
        await using CountingObjectStore store = new CountingObjectStore(inner);

        // Small pages, so that the tree has several heights; then one object at the end, whose
        // commit rewrites the right edge of every height.
        CommitOptions options = new CommitOptions { Seed = Seed, Rule = new ProllyBoundaryRule(Seed, minBytes: 256, targetBytes: 512, maxBytes: 1_024) };
        await DatasetCommitter.CommitAsync(store, [.. Enumerable.Range(0, Objects).Select(i => Add(2L * i))], options, ct);
        ulong edge = (await DatasetCommitter.CommitAsync(store, [Add(2L * Objects)], options, ct)).Version;

        // A commit that only changes level 0 carries none of level 1's pages, which the edge's
        // commit wrote: it names the level's top, and says where the edge's pages start.
        CommitResult last = await DatasetCommitter.CommitAsync(
            store, [.. Enumerable.Range(0, 300).Select(i => (DatasetOperation)((DatasetOperation.AddObject)Add((2L * i) + 1) with { Level = 0 }))], options, ct);
        CommitObject opened = await CommitObject.OpenAsync(store, CommitKey.For(last.Version), ct);
        CommitLevel level = opened.Header.Levels.Single(recorded => recorded.Level == 1);
        Assert.Empty(level.Inlined);
        Assert.Equal(edge, level.Top.Version);
        Assert.Contains(opened.Header.Starts, start => start.Version == edge);

        // So the top reads in one request, where the edge's preamble would be a second.
        CommitPageSource pages = new CommitPageSource(store);
        pages.Open(last.Version, opened);
        store.Reset();
        _ = await pages.ReadPageAsync(level.Top, ct);
        Assert.Equal(1, store.Requests);
    }

    /// <summary>
    /// Along a chain of commits, among the keys and past them, no header carries a page another version wrote; and the
    /// last version, opened cold, finds every object of the chain and of the load, the pages it did not write read where
    /// they lie.
    /// </summary>
    [Fact]
    public async Task NoHeaderOfAChainCarriesAPageAnotherVersionWrote()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using MemoryObjectStore store = new MemoryObjectStore();
        CommitOptions options = new CommitOptions { Seed = Seed };
        await DatasetCommitter.CommitAsync(store, [.. Enumerable.Range(0, Objects).Select(i => Add(2L * i))], options, ct);
        List<long> added = [0, 2L * (Objects - 1)];
        for (int commit = 0; commit < 100; commit++)
        {
            long low = commit % 2 == 0 ? (2L * (commit * 197 % Objects)) + 1 : (2L * Objects) + commit;
            CommitResult result = await DatasetCommitter.CommitAsync(store, [Add(low)], options, ct);
            added.Add(low);
            CommitObject written = await CommitObject.OpenAsync(store, CommitKey.For(result.Version), ct);
            Assert.All(written.Header.Levels, level => Assert.All(level.Inlined, page => Assert.Equal(result.Version, page.Reference.Version)));
        }

        (ulong latest, CommitObject? head) = await DatasetCommitter.LatestAsync(store, ct);
        CommitPageSource pages = new CommitPageSource(store);
        pages.Open(latest, head!);
        DatasetTree tree = DatasetLevels.Of(head!.Header)[1];
        foreach (long low in added)
        {
            Assert.NotNull(await tree.FindAsync(((DatasetOperation.AddObject)Add(low)).Key, pages, ct));
        }
    }

    [Fact]
    public async Task AHeaderLeavesOutThePagesThatWouldTakeItPastTheReadThatOpensIt()
    {
        // A schema widened to thousands of columns leaves less room than the pages of the load
        // the version before carried, which the change has in hand and would carry on: the deepest
        // go, and the version opens in one read, those pages read where they lie.
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using MemoryObjectStore inner = new MemoryObjectStore();
        await using CountingObjectStore store = new CountingObjectStore(inner);
        // Small pages, so that the load's header carries a good part of its tree.
        byte[] narrow = Wide(2);
        CommitOptions options = new CommitOptions
        {
            Seed = Seed,
            Rule = new ProllyBoundaryRule(Seed, minBytes: 256, targetBytes: 512, maxBytes: 1_024),
            Template = new CommitHeader { Version = 1, Schema = narrow },
        };
        await DatasetCommitter.CommitAsync(store, [.. Enumerable.Range(0, Objects).Select(i => Add(2L * i))], options, ct);
        CommitResult result = await DatasetCommitter.CommitAsync(store, [new DatasetOperation.ChangeSchema(narrow, Wide(5_000), [])], options, ct);
        Assert.Equal(OperationOutcome.Applied, result.Outcomes[0]);

        CommitObject opened = await CommitObject.OpenAsync(store, CommitKey.For(result.Version), ct);
        Assert.True(opened.Header.Schema.Length > 128 << 10, $"the schema takes {opened.Header.Schema.Length} bytes");
        Assert.True(opened.HeaderEnd <= CommitFormat.OpenBytes);
        CommitPageSource pages = new CommitPageSource(store);
        pages.Open(result.Version, opened);
        int entries = 0;
        await foreach (TreeEntry _ in DatasetLevels.Of(opened.Header)[1].EnumerateAsync(pages, ct))
        {
            entries++;
        }

        Assert.Equal(Objects, entries);
    }

    [Fact]
    public async Task AHeaderTooLargeForTheReadThatOpensItIsRefusedBeforeAnythingIsWritten()
    {
        // A version that could never be opened is not written: its readers would take it for torn,
        // and its repair would find it whole.
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using MemoryObjectStore store = new MemoryObjectStore();
        CommitOptions options = new CommitOptions { Seed = Seed, Template = new CommitHeader { Version = 1, Schema = Wide(10_000) } };
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await DatasetCommitter.CommitAsync(store, [Add(0)], options, ct));
        Assert.Equal(0UL, await DatasetCommitter.NewestVersionAsync(store, ct));
    }

    /// <summary>The bytes of a schema of <paramref name="columns"/> columns with long names.</summary>
    private static byte[] Wide(int columns)
    {
        DTypeArena types = new DTypeArena();
        string[] names = [.. Enumerable.Range(0, columns).Select(i => $"a_column_with_a_long_name_{i:D6}")];
        DType[] fields = [.. Enumerable.Range(0, columns).Select(_ => types.Primitive(PType.I64, Nullability.Nullable))];
        return Vorticity.Types.Serialization.DTypeProtobuf.Serialize(types.Struct(names, fields, Nullability.NonNullable));
    }

    [Fact]
    public async Task AHandleAsksAgainOnlyForThePagesAnotherWritersCommitChanged()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using MemoryObjectStore inner = new MemoryObjectStore();
        await using CountingObjectStore store = new CountingObjectStore(inner);
        await using VortexDataset dataset = await CreateAsync(store, new DatasetOptions(), ct);
        Assert.Equal(2, dataset.Levels[1].Depth);

        store.Reset();
        Assert.Equal(Objects, await CountAsync(dataset, ct));
        long first = store.Requests;
        Assert.True(first > 10, $"the first walk asked for {first} pages: the tree should outgrow its header");

        // Another writer adds one object in the middle of the level: one leaf and the top change.
        await AddAsync(store, Objects / 2, ct);
        await dataset.RefreshAsync(ct);
        store.Reset();
        Assert.Equal(Objects + 1, await CountAsync(dataset, ct));
        long second = store.Requests;

        Console.Out.Write(FormattableString.Invariant(
            $"PAGE CACHE: a walk over {Objects} objects asked for {first} pages, and after another writer's commit for {second}.\n"));

        // The leaf that changed, when the read that opened its version did not hold it.
        Assert.InRange(second, 0, 1);
    }

    [Fact]
    public async Task AHandleWhosePagesWereAskedBackReadsTheTreeAgainAfterACommit()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using MemoryObjectStore inner = new MemoryObjectStore();
        await using CountingObjectStore store = new CountingObjectStore(inner);
        await using VortexDataset dataset = await CreateAsync(store, new DatasetOptions { PageFloorBytes = 0 }, ct);

        store.Reset();
        Assert.Equal(Objects, await CountAsync(dataset, ct));
        long first = store.Requests;
        await AddAsync(store, Objects / 2, ct);
        await dataset.RefreshAsync(ct);
        ((Vorticity.Buffers.IHeldMemory)dataset).GiveBack(Vorticity.Buffers.KeptKind.Pages, long.MaxValue);
        store.Reset();
        Assert.Equal(Objects + 1, await CountAsync(dataset, ct));

        // Every leaf again, the one that changed included.
        Assert.InRange(store.Requests, first - 1, first + 1);
    }

    [Fact]
    public async Task AHandleReadsTheVersionItCommittedWithoutAskingTheStoreForIt()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using MemoryObjectStore inner = new MemoryObjectStore();
        await using CountingObjectStore store = new CountingObjectStore(inner);
        await using VortexDataset dataset = await CreateAsync(store, new DatasetOptions(), 3, ct);

        store.Reset();
        CommitResult result = await dataset.CommitAsync([Add(1)], ct);

        // The creation and nothing else: the handle knew its version to be the latest a moment ago,
        // so it builds on it as it holds it, and reads what it wrote as it wrote it.
        Assert.Equal(result.Version, dataset.Version);
        Assert.Equal((1, 1), (store.Requests, store.CountOf(ObjectOperation.Put)));
        store.Reset();
        Assert.Equal(4, await CountAsync(dataset, ct));
        Assert.Equal(0, store.Requests);
    }

    [Fact]
    public async Task AHandleReadsThePagesItsCommitWrotePastItsOpenReadWithoutAskingTheStore()
    {
        // A commit of many objects writes more pages than the read opening its object brings back:
        // the writer held them all, and its handle keeps those the read leaves out.
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using MemoryObjectStore inner = new MemoryObjectStore();
        await using CountingObjectStore store = new CountingObjectStore(inner);
        await using VortexDataset dataset = await CreateAsync(store, new DatasetOptions(), 3, ct);
        CommitResult result = await dataset.CommitAsync([.. Enumerable.Range(0, Objects).Select(i => Add((2L * i) + 1))], ct);
        Assert.True(result.Commit.Length > CommitFormat.OpenBytes, $"the commit object is {result.Commit.Length} bytes");

        store.Reset();
        Assert.Equal(Objects + 3, await CountAsync(dataset, ct));
        Assert.Equal(0, store.Requests);
    }

    [Fact]
    public async Task AVersionKeepsWhatItReadAboveTheHandlesFloorUntilAskedBack()
    {
        // The pages a walk reads go to the handle's cache, which keeps them all, and lets the least recently used past its
        // floor go when the process asks; the version does not hold them besides, so a second walk of a tree larger than
        // the floor reads again what the handle let go, and nothing while it kept everything.
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using MemoryObjectStore inner = new MemoryObjectStore();
        await using CountingObjectStore store = new CountingObjectStore(inner);
        await using VortexDataset dataset = await CreateAsync(store, new DatasetOptions { PageFloorBytes = 256 << 10 }, ct);

        store.Reset();
        Assert.Equal(Objects, await CountAsync(dataset, ct));
        long first = store.Requests;

        // Another test's budget may ask the process for these pages between two walks, and the next one reads them again:
        // one walk of a few that asks for nothing shows that they were kept.
        long again = long.MaxValue;
        for (int walk = 0; walk < 8 && again > 0; walk++)
        {
            store.Reset();
            Assert.Equal(Objects, await CountAsync(dataset, ct));
            again = Math.Min(again, store.Requests);
        }

        Assert.Equal(0, again);
        ((Vorticity.Buffers.IHeldMemory)dataset).GiveBack(Vorticity.Buffers.KeptKind.Pages, long.MaxValue);
        store.Reset();
        Assert.Equal(Objects, await CountAsync(dataset, ct));
        Assert.InRange(store.Requests, 1, first);
    }

    [Fact]
    public async Task AHandleOfASessionOpenedLaterReadsTheTreeFromTheDisk()
    {
        // The pages a walk reads from the store enter the session's synopsis cache too, each named by the hash
        // of its bytes: a handle of a session opened after a restart on the same directory, whose own pages
        // start empty, walks the tree with no request.
        CancellationToken ct = TestContext.Current.CancellationToken;
        string directory = CacheDirectory();
        try
        {
            await using MemoryObjectStore inner = new MemoryObjectStore();
            await using CountingObjectStore store = new CountingObjectStore(inner);
            await using (VortexSession session = Cached(directory))
            await using (VortexDataset dataset = await CreateAsync(store, new DatasetOptions { Session = session }, ct))
            {
                store.Reset();
                Assert.Equal(Objects, await CountAsync(dataset, ct));
                Assert.True(store.Requests > 10, $"the walk asked for {store.Requests} pages: the tree should outgrow its header");
            }

            string[] pages = PagesIn(directory);
            Assert.NotEmpty(pages);
            Assert.All(pages, file =>
            {
                byte[] bytes = System.IO.File.ReadAllBytes(file);
                Assert.Equal(SynopsisCache.PageNameOf(XxHash128.HashToUInt128(bytes), bytes.Length), System.IO.Path.GetFileName(file));
            });

            await using (VortexSession session = Cached(directory))
            await using (VortexDataset reopened = await OpenAsync(store, session, ct))
            {
                store.Reset();
                Assert.Equal(Objects, await CountAsync(reopened, ct));
                Assert.Equal(0, store.Requests);
            }
        }
        finally
        {
            System.IO.Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task APageTheDiskHoldsTornIsDroppedAndReadFromTheStore()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string directory = CacheDirectory();
        try
        {
            await using MemoryObjectStore inner = new MemoryObjectStore();
            await using CountingObjectStore store = new CountingObjectStore(inner);
            await using (VortexSession session = Cached(directory))
            await using (VortexDataset dataset = await CreateAsync(store, new DatasetOptions { Session = session }, ct))
            {
                Assert.Equal(Objects, await CountAsync(dataset, ct));
            }

            // One byte flipped: the page keeps its length, and fails its hash.
            string file = PagesIn(directory)[0];
            byte[] bytes = System.IO.File.ReadAllBytes(file);
            bytes[^1] ^= 0xFF;
            System.IO.File.WriteAllBytes(file, bytes);

            await using (VortexSession session = Cached(directory))
            await using (VortexDataset reopened = await OpenAsync(store, session, ct))
            {
                store.Reset();
                Assert.Equal(Objects, await CountAsync(reopened, ct));
                Assert.Equal(1, store.Requests);
            }

            // Kept again as the store holds it.
            bytes = System.IO.File.ReadAllBytes(file);
            Assert.Equal(SynopsisCache.PageNameOf(XxHash128.HashToUInt128(bytes), bytes.Length), System.IO.Path.GetFileName(file));
        }
        finally
        {
            System.IO.Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task AHandleOfASessionOpenedLaterReadsASealedTreeFromTheDiskWhichHoldsOnlyTheStoresBytes()
    {
        // A sealed dataset's pages are plaintext of its commit objects: the disk keeps, for each, the header of its commit
        // object and the frames that hold it, as the store holds them. A handle of a session opened after a restart walks the
        // tree with no request, decrypting each page as a read from the store does.
        CancellationToken ct = TestContext.Current.CancellationToken;
        string directory = CacheDirectory();
        try
        {
            using VortexKeyring keyring = Sealing.SealedObjects.Keyring();
            await using MemoryObjectStore inner = new MemoryObjectStore();
            await using CountingObjectStore store = new CountingObjectStore(inner);
            DatasetOptions options = await CreateSealedAsync(store, keyring, directory, ct);
            await using (VortexSession session = SealedCached(keyring, directory))
            await using (VortexDataset reader = await VortexDataset.OpenAsync(store, options with { Session = session }, ct))
            {
                store.Reset();
                Assert.Equal(Objects, await CountAsync(reader, ct));
                Assert.True(store.Requests > 10, $"the walk asked for {store.Requests} pages: the tree should outgrow its header");
            }

            // No plaintext page: each file is a sealed commit object's header and frames, as the store holds them.
            Assert.DoesNotContain(PagesIn(directory), static file => !file.EndsWith("-sealed-page", StringComparison.Ordinal));
            string[] kept = SealedPagesIn(directory);
            Assert.NotEmpty(kept);
            List<byte[]> commits = await CommitObjectsAsync(inner, ct);
            Assert.All(kept, file =>
            {
                byte[] bytes = System.IO.File.ReadAllBytes(file);
                int header = BitConverter.ToInt32(bytes, 0);
                byte[] head = bytes.AsSpan(28, header).ToArray();
                byte[] frames = bytes.AsSpan(28 + header).ToArray();
                Assert.Contains(commits, commit => commit.AsSpan().StartsWith(head) && commit.AsSpan().IndexOf(frames) >= header);
            });

            await using (VortexSession session = SealedCached(keyring, directory))
            await using (VortexDataset reopened = await VortexDataset.OpenAsync(store, options with { Session = session }, ct))
            {
                store.Reset();
                Assert.Equal(Objects, await CountAsync(reopened, ct));
                Assert.Equal(0, store.Requests);
            }
        }
        finally
        {
            System.IO.Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ASealedPageWhoseFrameIsFlippedOnTheDiskIsDroppedAndReadFromTheStore()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string directory = CacheDirectory();
        try
        {
            using VortexKeyring keyring = Sealing.SealedObjects.Keyring();
            await using MemoryObjectStore inner = new MemoryObjectStore();
            await using CountingObjectStore store = new CountingObjectStore(inner);
            DatasetOptions options = await CreateSealedAsync(store, keyring, directory, ct);
            await using (VortexSession session = SealedCached(keyring, directory))
            await using (VortexDataset reader = await VortexDataset.OpenAsync(store, options with { Session = session }, ct))
            {
                Assert.Equal(Objects, await CountAsync(reader, ct));
            }

            // A byte of its last frame flipped: the frame's tag fails.
            string file = SealedPagesIn(directory)[0];
            byte[] bytes = System.IO.File.ReadAllBytes(file);
            bytes[^1] ^= 0xFF;
            System.IO.File.WriteAllBytes(file, bytes);

            await using (VortexSession session = SealedCached(keyring, directory))
            await using (VortexDataset reopened = await VortexDataset.OpenAsync(store, options with { Session = session }, ct))
            {
                store.Reset();
                Assert.Equal(Objects, await CountAsync(reopened, ct));
                Assert.InRange(store.Requests, 1, 3);
                Assert.True(session.Options.SynopsisCache!.Corrupt > 0);
            }

            // Kept again from the store's read: the next restart reads nothing.
            await using (VortexSession session = SealedCached(keyring, directory))
            await using (VortexDataset again = await VortexDataset.OpenAsync(store, options with { Session = session }, ct))
            {
                store.Reset();
                Assert.Equal(Objects, await CountAsync(again, ct));
                Assert.Equal(0, store.Requests);
            }
        }
        finally
        {
            System.IO.Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>A sealed clustered dataset whose level 1 holds <see cref="Objects"/> entries; the options a handle opens it with.</summary>
    private static async Task<DatasetOptions> CreateSealedAsync(IObjectStore store, VortexKeyring keyring, string directory, CancellationToken ct)
    {
        Decoders.EnsureRegistered();
        await using VortexSession session = SealedCached(keyring, directory);
        DatasetOptions options = new DatasetOptions { Session = session, Seed = Seed, Layout = new DatasetLayout { SortKey = [LayoutValue.Column("key")] }, Encrypted = true };
        await using (VortexDataset created = await VortexDataset.CreateAsync(store, Schema(), options, ct))
        {
            Assert.True(created.IsEncrypted);
            await created.CommitAsync([.. Enumerable.Range(0, Objects).Select(i => Add(2L * i))], ct);
        }

        return options;
    }

    /// <summary>A session that unwraps keys through <paramref name="keyring"/>, with a synopsis cache in <paramref name="directory"/>.</summary>
    private static VortexSession SealedCached(VortexKeyring keyring, string directory) =>
        VortexSession.Create(options =>
        {
            options.Keyring = keyring;
            options.SynopsisCache = new SynopsisCache(directory, 64 << 20);
        });

    /// <summary>The files of the sealed tree pages the cache in <paramref name="directory"/> keeps.</summary>
    private static string[] SealedPagesIn(string directory) =>
        System.IO.Directory.GetFiles(directory, "*-sealed-page", System.IO.SearchOption.AllDirectories);

    /// <summary>The bytes of every commit object <paramref name="store"/> holds, as it holds them.</summary>
    private static async Task<List<byte[]>> CommitObjectsAsync(IObjectStore store, CancellationToken ct)
    {
        List<byte[]> objects = [];
        await foreach (ObjectListing listing in store.ListAsync(CommitKey.Prefix, null, ct))
        {
            byte[] bytes = new byte[listing.Head.Length];
            ObjectRead read = await store.ReadAsync(listing.Key, 0, bytes, null, ct);
            Assert.Equal(bytes.Length, read.BytesRead);
            objects.Add(bytes);
        }

        return objects;
    }

    [Fact]
    public async Task ABatchThatFindsNothingToDoAsksOnlyWhetherItsVersionIsStillTheLatest()
    {
        // Built on the version held, the batch finds nothing to do and asks whether a later one
        // exists, by a read of the next version and a head of the one after it, sent together. None
        // does, and the commit object it holds is the latest's, which it does not read again.
        // Raised on 2026-10-15 from one request, a head, to these two in one round trip: the read
        // makes a refresh, or a batch like this one, that finds a single new commit take one round
        // trip where heads alone took four.
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using MemoryObjectStore inner = new MemoryObjectStore();
        await using CountingObjectStore store = new CountingObjectStore(inner);
        await using VortexDataset dataset = await CreateAsync(store, new DatasetOptions(), 3, ct);
        ulong held = dataset.Version;

        store.Reset();
        CommitResult result = await dataset.CommitAsync([Add(2)], ct);
        Assert.Equal((OperationOutcome.AlreadyThere, held), (result.Outcomes[0], result.Version));
        Assert.Equal((2, 1, 1), (store.Requests, store.CountOf(ObjectOperation.Head), store.CountOf(ObjectOperation.Read)));
    }

    // A refresh reads the version after its own while a head asks for the one after that, both at
    // once: no commit or one in a round trip, where heads alone took one and four. The store holds the
    // requests of a round until they are all in. A latency could not tell the rounds apart: on a busy
    // machine the head sometimes went out after the read had come back, and counted as a round of its
    // own. With twelve test processes on fourteen cores, that was one run in sixteen at 5 ms; with
    // twenty-four, one in five at 20 ms.
    [Fact]
    public async Task ARefreshSeesNoCommitOrOneInARoundTrip()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using MemoryObjectStore inner = new MemoryObjectStore();
        await using RoundStore rounds = new RoundStore(inner);
        await using CountingObjectStore store = new CountingObjectStore(rounds);
        await using VortexDataset reader = await CreateAsync(store, new DatasetOptions(), 3, ct);
        await using VortexDataset writer = await VortexDataset.OpenAsync(inner, new DatasetOptions(), ct);

        // No commit and one: the read and the head, together. Two: the head finds the second, which is read while a head
        // past it finds nothing.
        ObjectOperation[][][] plans =
        [
            [[ObjectOperation.Read, ObjectOperation.Head]],
            [[ObjectOperation.Read, ObjectOperation.Head]],
            [[ObjectOperation.Read, ObjectOperation.Head], [ObjectOperation.Read, ObjectOperation.Head]],
        ];
        for (int commits = 0; commits < plans.Length; commits++)
        {
            for (int i = 0; i < commits; i++)
            {
                await writer.CommitAsync([Add(100 + (10L * commits) + i)], ct);
            }

            store.Reset();
            rounds.Holding = true;
            Task<ulong> refresh = reader.RefreshAsync(ct).AsTask();
            foreach (ObjectOperation[] round in plans[commits])
            {
                Assert.Equal(round, await rounds.ReleaseAsync(round.Length, ct));
            }

            Assert.Equal(writer.Version, await refresh.WaitAsync(RoundStore.Patience, ct));
            rounds.Holding = false;
            Assert.Equal(plans[commits].Sum(round => round.Length), store.Requests);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(10)]
    [InlineData(1_000)]
    public async Task ARefreshFindsTheLatestVersionWhateverCameIn(int commits)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using MemoryObjectStore store = new MemoryObjectStore();
        await using VortexDataset reader = await CreateAsync(store, new DatasetOptions(), 3, ct);
        await using VortexDataset writer = await VortexDataset.OpenAsync(store, new DatasetOptions(), ct);
        for (int i = 0; i < commits; i++)
        {
            await writer.CommitAsync([Add(100 + (2L * i))], ct);
        }

        Assert.Equal(writer.Version, await reader.RefreshAsync(ct));
        Assert.Equal(3 + commits, await CountAsync(reader, ct));
    }

    // The read and the head go out together, and two commits land between their answers. The read
    // first: the next version is not there yet, and the one after it is by the time of the head, so
    // versions came in and the search goes on to the second. The head first: the one after the next is
    // not there yet, and the next is by the time of the read, so the handle takes the next, which was
    // the latest during the call, until the second landed; its next refresh moves on.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARefreshWhoseAnswersCrossTwoCommitsLandsOnAVersionThatWasTheLatest(bool readFirst)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using MemoryObjectStore inner = new MemoryObjectStore();
        await using VortexDataset writer = await CreateAsync(inner, new DatasetOptions(), 3, ct);
        ulong held = writer.Version;
        await using Crossing store = new Crossing(inner, held, readFirst, async () =>
        {
            await writer.CommitAsync([Add(100)], ct);
            await writer.CommitAsync([Add(102)], ct);
        });
        await using VortexDataset reader = await VortexDataset.OpenAsync(store, new DatasetOptions(), ct);
        Assert.Equal(held, reader.Version);

        Assert.Equal(readFirst ? held + 2 : held + 1, await reader.RefreshAsync(ct));
        Assert.Equal(held + 2, await reader.RefreshAsync(ct));
        Assert.Equal(5, await CountAsync(reader, ct));
    }

    /// <summary>
    /// A store whose answers to a refresh's read of the version after <c>held</c> and head of the one
    /// after that cross two commits: the read answered before them and the head after, or the other
    /// way round.
    /// </summary>
    private sealed class Crossing(IObjectStore inner, ulong held, bool readFirst, Func<Task> between) : ForwardingStore(inner)
    {
        private readonly TaskCompletionSource _read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _crossed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _headed;

        public override async ValueTask<ObjectRead> ReadAsync(
            string key, long offset, Memory<byte> destination, string? ifToken, CancellationToken cancellationToken)
        {
            if (!string.Equals(key, CommitKey.For(held + 1), StringComparison.Ordinal))
            {
                return await Inner.ReadAsync(key, offset, destination, ifToken, cancellationToken);
            }

            if (!readFirst)
            {
                await _crossed.Task.WaitAsync(cancellationToken);
            }

            try
            {
                return await Inner.ReadAsync(key, offset, destination, ifToken, cancellationToken);
            }
            finally
            {
                _read.TrySetResult();
            }
        }

        public override async ValueTask<ObjectHead?> HeadAsync(string key, CancellationToken cancellationToken)
        {
            if (!string.Equals(key, CommitKey.For(held + 2), StringComparison.Ordinal) || Interlocked.Exchange(ref _headed, 1) != 0)
            {
                return await Inner.HeadAsync(key, cancellationToken);
            }

            if (readFirst)
            {
                await _read.Task.WaitAsync(cancellationToken);
                await between();
                return await Inner.HeadAsync(key, cancellationToken);
            }

            ObjectHead? head = await Inner.HeadAsync(key, cancellationToken);
            await between();
            _crossed.SetResult();
            return head;
        }
    }

    [Fact]
    public async Task AHandleThatLearnedItsVersionLongAgoListsBeforeItBuildsOnIt()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        ManualClock clock = new ManualClock(new DateTimeOffset(2026, 9, 18, 12, 0, 0, TimeSpan.Zero));
        await using MemoryObjectStore inner = new MemoryObjectStore();
        await using CountingObjectStore store = new CountingObjectStore(inner);
        await using VortexDataset dataset = await CreateAsync(store, new DatasetOptions { TimeProvider = clock }, 3, ct);

        // Within half the window a refresh with nothing new is a read of the next version and a head
        // of the one after it, sent together (two requests since 2026-10-15, where a head alone
        // made one: see the batch that finds nothing to do); past it, one listing, and neither reads
        // the version again.
        store.Reset();
        Assert.Equal(dataset.Version, await dataset.RefreshAsync(ct));
        Assert.Equal((2, 1, 1), (store.Requests, store.CountOf(ObjectOperation.Head), store.CountOf(ObjectOperation.Read)));
        clock.Advance(TimeSpan.FromDays(4));
        store.Reset();
        Assert.Equal(dataset.Version, await dataset.RefreshAsync(ct));
        Assert.Equal((1, 1), (store.Requests, store.CountOf(ObjectOperation.List)));

        // The listing dated the version again: the commit builds on it outright. Past the half
        // window once more, it lists first, and builds on the version it holds.
        store.Reset();
        await dataset.CommitAsync([Add(1)], ct);
        Assert.Equal((1, 1), (store.Requests, store.CountOf(ObjectOperation.Put)));
        clock.Advance(TimeSpan.FromDays(4));
        store.Reset();
        await dataset.CommitAsync([Add(3)], ct);
        Assert.Equal((2, 1, 1), (store.Requests, store.CountOf(ObjectOperation.List), store.CountOf(ObjectOperation.Put)));
        Assert.Equal(5, await CountAsync(dataset, ct));
    }

    [Fact]
    public async Task AHandleThatLosesTheRaceAsksForTheVersionsAfterTheOneItBuiltOn()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        ManualClock clock = new ManualClock(new DateTimeOffset(2026, 9, 18, 12, 0, 0, TimeSpan.Zero));
        await using MemoryObjectStore inner = new MemoryObjectStore();
        await using RacedStore raced = new RacedStore(inner);
        await using CountingObjectStore store = new CountingObjectStore(raced);
        await using VortexDataset dataset = await CreateAsync(store, new DatasetOptions { TimeProvider = clock }, 3, ct);
        ulong held = dataset.Version;

        // Past the half window, so the commit lists; another writer creates the next version just
        // before it: the second attempt trusts the listing it just made, and asks for what follows.
        clock.Advance(TimeSpan.FromDays(4));
        raced.Racing = () => AddAsync(inner, 2, ct);
        store.Reset();
        CommitResult result = await dataset.CommitAsync([Add(7)], ct);
        Assert.Equal((2, held + 2), (result.Attempts, result.Version));
        Assert.Equal(
            (1, 2, 1, 1),
            (store.CountOf(ObjectOperation.List), store.CountOf(ObjectOperation.Put), store.CountOf(ObjectOperation.Head), store.CountOf(ObjectOperation.Read)));
        Assert.Equal(5, await CountAsync(dataset, ct));
    }

    [Fact]
    public async Task ABatchThatFindsNothingToDoOnTheVersionHeldIsDecidedAgainOnTheLatest()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using MemoryObjectStore inner = new MemoryObjectStore();
        await using CountingObjectStore store = new CountingObjectStore(inner);
        await using VortexDataset dataset = await CreateAsync(store, new DatasetOptions(), 3, ct);

        // Another writer removes an object the handle still holds, which the handle then adds: on the
        // version it holds the object is there, on the latest it is not, and the latest decides.
        DatasetOperation.AddObject added = (DatasetOperation.AddObject)Add(2);
        CommitResult removed = await DatasetCommitter.CommitAsync(
            inner, [new DatasetOperation.ReplaceObjects([(1, added.Key)], [])], new CommitOptions { Seed = Seed }, ct);
        Assert.Equal(OperationOutcome.Applied, removed.Outcomes[0]);
        CommitResult result = await dataset.CommitAsync([added], ct);
        Assert.Equal((OperationOutcome.Applied, removed.Version + 1), (result.Outcomes[0], result.Version));
        Assert.Equal(3, await CountAsync(dataset, ct));
    }

    [Fact]
    public async Task AHandleWhoseCommitFindsNothingToDoReadsTheVersionItFound()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using MemoryObjectStore inner = new MemoryObjectStore();
        await using CountingObjectStore store = new CountingObjectStore(inner);
        await using VortexDataset dataset = await CreateAsync(store, new DatasetOptions(), 3, ct);
        ulong held = dataset.Version;

        // Another writer adds the very object this handle is about to add.
        await AddAsync(store, 0, ct);
        store.Reset();
        CommitResult result = await dataset.CommitAsync([Add(1)], ct);

        // The creation that finds the number taken, the head that finds nothing after it, the read
        // of the other writer's version, and nothing after: the handle reads the version its commit
        // was decided on.
        Assert.Equal(OperationOutcome.AlreadyThere, result.Outcomes[0]);
        Assert.Equal((held + 1, held + 1), (result.Version, dataset.Version));
        Assert.Equal((1, 1, 1), (store.CountOf(ObjectOperation.Head), store.CountOf(ObjectOperation.Read), store.CountOf(ObjectOperation.Put)));
        Assert.Equal(4, await CountAsync(dataset, ct));
    }

    [Fact]
    public async Task AHandleNeverGoesBackToAVersionOlderThanTheOneItReads()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using MemoryObjectStore inner = new MemoryObjectStore();
        await using HeldStore store = new HeldStore(inner);
        await using VortexDataset dataset = await CreateAsync(store, new DatasetOptions(), 3, ct);
        ulong held = dataset.Version;

        // The first commit creates the next version and is not told yet; a second one on the same
        // handle finds that number taken, rebases onto it, creates the one after, and moves the
        // handle there.
        store.Holding = CommitKey.For(held + 1);
        Task<CommitResult> first = dataset.CommitAsync([Add(1)], ct).AsTask();
        await store.Reached.Task.WaitAsync(ct);
        CommitResult second = await dataset.CommitAsync([Add(3)], ct);
        Assert.Equal((held + 2, held + 2), (second.Version, dataset.Version));

        // Told at last, the first moves nothing: the handle already reads past the version it made.
        store.Release.SetResult();
        Assert.Equal(held + 1, (await first).Version);
        Assert.Equal(held + 2, dataset.Version);
        Assert.Equal(5, await CountAsync(dataset, ct));
    }

    /// <summary>A page of <paramref name="length"/> bytes and the reference that names it.</summary>
    private static (PageReference Reference, byte[] Bytes) Page(int seed, int length)
    {
        byte[] bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return (new PageReference((ulong)seed, 0, length, (UInt128)(uint)seed), bytes);
    }

    /// <summary>The objects a walk of the handle's version finds, which reads every page of its trees.</summary>
    private static async Task<int> CountAsync(VortexDataset dataset, CancellationToken ct)
    {
        int count = 0;
        await foreach (DataObject _ in dataset.ListObjectsAsync(ct))
        {
            count++;
        }

        return count;
    }

    /// <summary>A clustered dataset whose level 1 holds <see cref="Objects"/> entries, and a handle on it.</summary>
    private static Task<VortexDataset> CreateAsync(IObjectStore store, DatasetOptions options, CancellationToken ct) =>
        CreateAsync(store, options, Objects, ct);

    /// <summary>A clustered dataset whose level 1 holds <paramref name="objects"/> entries, at even keys, and a handle on it.</summary>
    private static async Task<VortexDataset> CreateAsync(IObjectStore store, DatasetOptions options, int objects, CancellationToken ct)
    {
        Decoders.EnsureRegistered();
        options = options with { Seed = Seed, Layout = new DatasetLayout { SortKey = [LayoutValue.Column("key")] } };
        await using (VortexDataset created = await VortexDataset.CreateAsync(store, Schema(), options, ct))
        {
        }

        List<DatasetOperation> operations = [.. Enumerable.Range(0, objects).Select(i => Add(2L * i))];
        await DatasetCommitter.CommitAsync(store, operations, new CommitOptions { Seed = Seed }, ct);
        return await VortexDataset.OpenAsync(store, options, ct);
    }

    /// <summary>A handle in <paramref name="session"/> on the dataset <see cref="CreateAsync(IObjectStore, DatasetOptions, CancellationToken)"/> made.</summary>
    private static ValueTask<VortexDataset> OpenAsync(IObjectStore store, VortexSession session, CancellationToken ct) =>
        VortexDataset.OpenAsync(store, new DatasetOptions { Session = session, Seed = Seed, Layout = new DatasetLayout { SortKey = [LayoutValue.Column("key")] } }, ct);

    /// <summary>The datasets' schema: a key, and a measure.</summary>
    private static DType Schema()
    {
        DTypeArena types = new DTypeArena();
        return types.Struct(
            ["key", "measure"],
            [types.Primitive(PType.I64, Nullability.NonNullable), types.Primitive(PType.F64, Nullability.NonNullable)],
            Nullability.NonNullable);
    }

    /// <summary>A session with a synopsis cache in <paramref name="directory"/>.</summary>
    private static VortexSession Cached(string directory) =>
        VortexSession.Create(options => options.SynopsisCache = new SynopsisCache(directory, 64 << 20));

    /// <summary>A directory of its own for a synopsis cache.</summary>
    private static string CacheDirectory() => System.IO.Path.Combine(System.IO.Path.GetTempPath(), "vorticity-page-cache-" + Guid.NewGuid().ToString("N"));

    /// <summary>The files of the tree pages the cache in <paramref name="directory"/> keeps.</summary>
    private static string[] PagesIn(string directory) =>
        System.IO.Directory.GetFiles(directory, "*-page", System.IO.SearchOption.AllDirectories);

    /// <summary>Another writer's commit of one object whose key falls between those of <paramref name="at"/> and the next.</summary>
    private static async Task AddAsync(IObjectStore store, int at, CancellationToken ct)
    {
        CommitResult added = await DatasetCommitter.CommitAsync(store, [Add((2L * at) + 1)], new CommitOptions { Seed = Seed }, ct);
        Assert.Equal(OperationOutcome.Applied, added.Outcomes[0]);
    }

    /// <summary>An object at level 1 whose smallest key is <paramref name="low"/>, with bounds enough to make its entry about 200 bytes.</summary>
    private static DatasetOperation Add(long low)
    {
        UInt128 uid = (UInt128)(ulong)low + 1;
        ObjectSummaries summaries = ObjectSummaries.From(
        [
            new ColumnSummary("key", FilterLiteral.From(low), true, FilterLiteral.From(low), true, IsExact: true, 0, true),
            new ColumnSummary("measure", FilterLiteral.From(low * 1.5), true, FilterLiteral.From(low * 2.5), true, true, 0, true),
        ]);
        ObjectEntry entry = new ObjectEntry(CommitKey.ForData($"{low:x16}"), uid, 1_000, 1 << 20, uid, summaries);

        // The key a clustered dataset gives an object: its smallest key, in an order bytes keep, then its uid.
        byte[] key = new byte[24];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(key, (ulong)low ^ (1UL << 63));
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(key.AsSpan(8), (ulong)(uid >> 64));
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(key.AsSpan(16), (ulong)uid);
        return new DatasetOperation.AddObject(key, entry) { Level = 1 };
    }

    /// <summary>A store that holds back the answer to one put, once the object is in: a writer not told yet.</summary>
    private sealed class HeldStore(IObjectStore inner) : ForwardingStore(inner)
    {
        /// <summary>The key whose next put is held, once; null holds none.</summary>
        internal string? Holding { get; set; }

        /// <summary>Set once the held put has created its object.</summary>
        internal TaskCompletionSource Reached { get; } = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Set by the test to answer the held put.</summary>
        internal TaskCompletionSource Release { get; } = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<PutOutcome> PutAsync(string key, System.IO.Pipelines.PipeReader content, long length, PutCondition condition, CancellationToken cancellationToken)
        {
            PutOutcome outcome = await Inner.PutAsync(key, content, length, condition, cancellationToken);
            if (key == Holding)
            {
                Holding = null;
                Reached.SetResult();
                await Release.Task.WaitAsync(cancellationToken);
            }

            return outcome;
        }
    }

    /// <summary>
    /// A store that holds the first read past the one that opens a commit until another is asked, and fails after ten seconds
    /// when none is; with where each was asked, and the times it was.
    /// </summary>
    private sealed class PairedReads(IObjectStore inner) : ForwardingStore(inner)
    {
        private readonly TaskCompletionSource _second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _reads;

        internal ConcurrentDictionary<long, int> Asked { get; } = [];

        public override async ValueTask<ObjectRead> ReadAsync(string key, long offset, Memory<byte> destination, string? ifToken, CancellationToken cancellationToken)
        {
            if (offset > 0)
            {
                Asked.AddOrUpdate(offset, 1, static (_, times) => times + 1);
                if (Interlocked.Increment(ref _reads) > 1)
                {
                    _second.TrySetResult();
                }

                await _second.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            }

            return await base.ReadAsync(key, offset, destination, ifToken, cancellationToken);
        }
    }

    /// <summary>A store in which, once, another writer commits just before this one's creation reaches it.</summary>
    private sealed class RacedStore(IObjectStore inner) : ForwardingStore(inner)
    {
        /// <summary>The other writer's commit, run before the next creation of a commit object; null runs none.</summary>
        internal Func<Task>? Racing { get; set; }

        public override async ValueTask<PutOutcome> PutAsync(string key, System.IO.Pipelines.PipeReader content, long length, PutCondition condition, CancellationToken cancellationToken)
        {
            if (key.StartsWith(CommitKey.Prefix, StringComparison.Ordinal) && Racing is { } race)
            {
                Racing = null;
                await race();
            }

            return await Inner.PutAsync(key, content, length, condition, cancellationToken);
        }
    }
}
