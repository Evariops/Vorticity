// Vacuum: an orphan younger than the window is kept, older is deleted, and a reader on a swept
// version reports the missing object with its version.
//
// THE CLOCK IS THE STORE'S, moved by hand. Every age vacuum compares is a store timestamp, so the
// store and the vacuum share one manual clock, and "two hours later" is one line rather than a wait.
//
// THE ORACLE IS THE LATEST VERSION READ BACK WHOLE after the sweep: every key it held before, from a
// fresh handle. Deleting a live object is the one failure vacuum must not have, and a count of what
// it deleted would not catch it; the rows do.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Dataset;
using Vorticity.Indexes;
using Vorticity.IO;
using Vorticity.Tests.Scan;
using Vorticity.Types;
using Xunit;

namespace Vorticity.Tests.Dataset;

public sealed class DatasetVacuumTests
{
    private const int Objects = 4;
    private const int PerObject = 200;
    private static readonly TimeSpan Window = TimeSpan.FromHours(1);

    [Fact]
    public async Task WhatACompactionLeftBehindIsKeptInsideTheWindowAndDeletedAfterIt()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Decoders.EnsureRegistered();
        DTypeArena types = new DTypeArena();
        DType schema = Schema(types);
        ManualClock clock = new ManualClock(new DateTimeOffset(2026, 9, 18, 12, 0, 0, TimeSpan.Zero));
        await using MemoryObjectStore store = new MemoryObjectStore { TimeProvider = clock };
        await using VortexDataset dataset = await VortexDataset.CreateAsync(store, schema, Options(), ct);
        for (int i = 0; i < Objects; i++)
        {
            await dataset.AppendAsync(Of(types, schema, i * PerObject, PerObject), ct);
        }

        List<string> inputs = [.. (await EntriesAsync(dataset)).Select(entry => entry.Key)];
        await using VortexDataset stale = await VortexDataset.OpenAsync(store, cancellationToken: ct);
        ulong staleVersion = stale.Version;
        Assert.NotNull(await dataset.CompactAsync(new CompactionOptions { LevelZeroCeiling = 2, TargetBytesAtLevelOne = 1 << 20 }, ct));
        List<string> outputs = [.. (await EntriesAsync(dataset)).Select(entry => entry.Key)];
        Assert.Empty(inputs.Intersect(outputs));

        // Inside the window: every version is retained, so nothing is garbage yet, and the inputs
        // are marked by the versions that still name them.
        VacuumResult early = await dataset.VacuumAsync(new VacuumOptions { TimeProvider = clock }, ct);
        Assert.Equal(dataset.Version, early.Latest);
        Assert.Equal(Window, early.Window);
        Assert.Equal((int)dataset.Version, early.Retained.Length);
        Assert.Empty(early.Deleted);
        Assert.Empty(early.Young);

        // Two hours on, only the latest is inside the window. A dry run deletes nothing.
        clock.Advance(TimeSpan.FromHours(2));
        int count = store.Count;
        VacuumResult dry = await dataset.VacuumAsync(new VacuumOptions { TimeProvider = clock, DryRun = true }, ct);
        Assert.Equal(count, store.Count);
        Assert.Equal([dataset.Version], dry.Retained);

        VacuumResult swept = await dataset.VacuumAsync(new VacuumOptions { TimeProvider = clock }, ct);
        Assert.Equal(dry.Deleted, swept.Deleted);
        Assert.Equal(inputs.Order(StringComparer.Ordinal), swept.Deleted.Where(key => key.StartsWith(CommitKey.DataPrefix, StringComparison.Ordinal)).Order(StringComparer.Ordinal));
        Assert.DoesNotContain(CommitKey.For(dataset.Version), swept.Deleted);
        Assert.Equal(count - swept.Deleted.Length, store.Count);

        // The oracle: the latest version, from a fresh handle, whole.
        await using (VortexDataset fresh = await VortexDataset.OpenAsync(store, cancellationToken: ct))
        {
            Assert.Equal(Enumerable.Range(0, Objects * PerObject).Select(i => (long)i), (await KeysAsync(fresh.ScanBuilder())).Order());
        }

        // A reader on a swept version reports the object it lost, and its version.
        ObjectNotFoundException lost = await Assert.ThrowsAsync<ObjectNotFoundException>(
            async () => await KeysAsync(stale.ScanBuilder()));
        Assert.Contains($"Version {staleVersion} of the dataset", lost.Message, StringComparison.Ordinal);
        Assert.IsType<ObjectNotFoundException>(lost.InnerException);
        Assert.Contains(lost.Key, swept.Deleted);
        Assert.Contains("retention window", lost.Message, StringComparison.Ordinal);

        // And a second vacuum finds nothing left to do.
        VacuumResult again = await dataset.VacuumAsync(new VacuumOptions { TimeProvider = clock }, ct);
        Assert.Empty(again.Deleted);
    }

    [Fact]
    public async Task AVacuumAsksForNoHeadOnAStoreThatKeepsNoLocks()
    {
        // The listing says each object's length, token and date, which is all the vacuum judges by.
        CancellationToken ct = TestContext.Current.CancellationToken;
        Decoders.EnsureRegistered();
        DTypeArena types = new DTypeArena();
        DType schema = Schema(types);
        ManualClock clock = new ManualClock(new DateTimeOffset(2026, 9, 18, 12, 0, 0, TimeSpan.Zero));
        await using MemoryObjectStore inner = new MemoryObjectStore { TimeProvider = clock };
        await using CountingObjectStore store = new CountingObjectStore(inner);
        await using VortexDataset dataset = await VortexDataset.CreateAsync(store, schema, Options(), ct);
        for (int i = 0; i < Objects; i++)
        {
            await dataset.AppendAsync(Of(types, schema, i * PerObject, PerObject), ct);
        }

        Assert.NotNull(await dataset.CompactAsync(new CompactionOptions { LevelZeroCeiling = 2, TargetBytesAtLevelOne = 1 << 20 }, ct));
        clock.Advance(TimeSpan.FromHours(2));
        store.Reset();
        VacuumResult swept = await dataset.VacuumAsync(new VacuumOptions { TimeProvider = clock }, ct);
        Assert.NotEmpty(swept.Deleted);
        Assert.Equal(0, store.CountOf(ObjectOperation.Head));
    }

    // The retained commits are opened a batch at a time side by side: when the first one marked fails to open, the vacuum
    // fails once the others opened beside it are done, none of its reads left in flight.
    [Fact]
    public async Task AVacuumThatFailsToOpenACommitLeavesNoReadInFlight()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Decoders.EnsureRegistered();
        DTypeArena types = new DTypeArena();
        DType schema = Schema(types);
        ManualClock clock = new ManualClock(new DateTimeOffset(2026, 9, 18, 12, 0, 0, TimeSpan.Zero));
        await using MemoryObjectStore inner = new MemoryObjectStore { TimeProvider = clock };
        await using FailingCommitStore store = new FailingCommitStore(inner);
        await using VortexDataset dataset = await VortexDataset.CreateAsync(store, schema, Options(), ct);
        for (int i = 0; i < Objects; i++)
        {
            await dataset.AppendAsync(Of(types, schema, i * PerObject, PerObject), ct);
        }

        // Every version is inside the window: the latest is marked from the head, the one before it is the first opened.
        store.Failing = CommitKey.For(dataset.Version - 1);
        await Assert.ThrowsAsync<System.IO.IOException>(async () => await dataset.VacuumAsync(new VacuumOptions { TimeProvider = clock }, ct));
        Assert.True(store.Delayed > 0);
        Assert.Equal(0, store.InFlight);
    }

    [Fact]
    public async Task AHandleWhoseVersionWasSweptRefreshesToTheLatestAndCommitsOnIt()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Decoders.EnsureRegistered();
        DTypeArena types = new DTypeArena();
        DType schema = Schema(types);
        ManualClock clock = new ManualClock(new DateTimeOffset(2026, 9, 18, 12, 0, 0, TimeSpan.Zero));
        await using MemoryObjectStore store = new MemoryObjectStore { TimeProvider = clock };
        await using VortexDataset dataset = await VortexDataset.CreateAsync(store, schema, Options(), ct);
        await dataset.AppendAsync(Of(types, schema, 0, PerObject), ct);
        await using VortexDataset stale = await VortexDataset.OpenAsync(store, Options() with { TimeProvider = clock }, ct);
        ulong staleVersion = stale.Version;
        for (int i = 1; i < Objects; i++)
        {
            await dataset.AppendAsync(Of(types, schema, i * PerObject, PerObject), ct);
        }

        // Two hours on, the sweep takes every commit but the latest, the stale handle's with them,
        // and the versions right after it: nothing is left above it to be asked for, and the handle,
        // on the store's clock, knows its version too old to take the gap for the end.
        clock.Advance(TimeSpan.FromHours(2));
        VacuumResult swept = await dataset.VacuumAsync(new VacuumOptions { TimeProvider = clock }, ct);
        Assert.Contains(CommitKey.For(staleVersion), swept.Deleted);
        Assert.Contains(CommitKey.For(staleVersion + 1), swept.Deleted);

        Assert.Equal(dataset.Version, await stale.RefreshAsync(ct));
        await stale.AppendAsync(Of(types, schema, Objects * PerObject, PerObject), ct);
        Assert.Equal(dataset.Version + 1, stale.Version);
        Assert.Equal(
            Enumerable.Range(0, (Objects + 1) * PerObject).Select(i => (long)i),
            (await KeysAsync(stale.ScanBuilder())).Order());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AHandleOnAVersionKeptForItsPagesAloneCommitsOnTheLatest(bool refreshing)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Decoders.EnsureRegistered();
        DTypeArena types = new DTypeArena();
        DType schema = Schema(types);
        ManualClock clock = new ManualClock(new DateTimeOffset(2026, 9, 18, 12, 0, 0, TimeSpan.Zero));
        await using MemoryObjectStore store = new MemoryObjectStore { TimeProvider = clock };
        DatasetOptions options = Options() with { TimeProvider = clock };
        await using VortexDataset dataset = await VortexDataset.CreateAsync(store, schema, options, ct);
        await dataset.AppendAsync(Of(types, schema, 0, PerObject), ct);

        // The compaction writes level 1's page, which every later version names: its commit object
        // outlives its version, where the appends after it, whose level-0 pages the next rewrites, go.
        Assert.NotNull(await dataset.CompactAsync(new CompactionOptions { LevelZeroCeiling = 0, TargetBytesAtLevelOne = 1 << 20 }, ct));
        await using VortexDataset stale = await VortexDataset.OpenAsync(store, options, ct);
        ulong kept = stale.Version;
        for (int i = 1; i < Objects; i++)
        {
            await dataset.AppendAsync(Of(types, schema, i * PerObject, PerObject), ct);
        }

        clock.Advance(TimeSpan.FromHours(2));
        VacuumResult swept = await dataset.VacuumAsync(new VacuumOptions { TimeProvider = clock }, ct);
        Assert.DoesNotContain(CommitKey.For(kept), swept.Deleted);
        Assert.Contains(CommitKey.For(kept + 1), swept.Deleted);

        // Nothing follows the stale handle's version in the store, and it is not the latest: the handle
        // learned it too long ago to take the gap for the end, whether it refreshes or commits.
        if (refreshing)
        {
            Assert.Equal(dataset.Version, await stale.RefreshAsync(ct));
        }

        await stale.AppendAsync(Of(types, schema, Objects * PerObject, PerObject), ct);
        Assert.Equal(dataset.Version + 1, stale.Version);
        await using VortexDataset fresh = await VortexDataset.OpenAsync(store, options, ct);
        Assert.Equal(
            Enumerable.Range(0, (Objects + 1) * PerObject).Select(i => (long)i),
            (await KeysAsync(fresh.ScanBuilder())).Order());
    }

    [Fact]
    public async Task AnOrphanYoungerThanTheWindowIsKeptAndAnOlderOneDeleted()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Decoders.EnsureRegistered();
        DTypeArena types = new DTypeArena();
        DType schema = Schema(types);
        ManualClock clock = new ManualClock(new DateTimeOffset(2026, 9, 18, 12, 0, 0, TimeSpan.Zero));
        await using MemoryObjectStore store = new MemoryObjectStore { TimeProvider = clock };
        await using VortexDataset dataset = await VortexDataset.CreateAsync(store, schema, Options(), ct);
        await dataset.AppendAsync(Of(types, schema, 0, PerObject), ct);

        // A writer that uploaded and never committed, and an import's object outside `data/`.
        string old = CommitKey.ForData("orphan-old");
        await store.PutIfAbsentAsync(old, new byte[] { 1, 2, 3 }, ct);
        await store.PutIfAbsentAsync("imports/theirs.vortex", new byte[] { 4, 5, 6 }, ct);
        clock.Advance(TimeSpan.FromHours(2));
        string inFlight = CommitKey.ForData("orphan-in-flight");
        await store.PutIfAbsentAsync(inFlight, new byte[] { 7, 8, 9 }, ct);

        VacuumResult result = await dataset.VacuumAsync(new VacuumOptions { TimeProvider = clock }, ct);
        Assert.Contains(old, result.Deleted);
        Assert.Contains(inFlight, result.Young);
        Assert.Null(await store.HeadAsync(old, ct));
        Assert.NotNull(await store.HeadAsync(inFlight, ct));
        Assert.NotNull(await store.HeadAsync("imports/theirs.vortex", ct));
        Assert.Equal(PerObject, (await KeysAsync(dataset.ScanBuilder())).Count);
    }

    [Fact]
    public async Task TheVersionsSettingKeepsThatManyWhateverTheirAge()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Decoders.EnsureRegistered();
        DTypeArena types = new DTypeArena();
        DType schema = Schema(types);
        ManualClock clock = new ManualClock(new DateTimeOffset(2026, 9, 18, 12, 0, 0, TimeSpan.Zero));
        await using MemoryObjectStore store = new MemoryObjectStore { TimeProvider = clock };
        await using VortexDataset dataset = await VortexDataset.CreateAsync(
            store, schema, Options() with { RetainedVersions = 2 }, ct);
        for (int i = 0; i < Objects; i++)
        {
            await dataset.AppendAsync(Of(types, schema, i * PerObject, PerObject), ct);
        }

        clock.Advance(TimeSpan.FromDays(30));
        ulong latest = dataset.Version;
        await using VortexDataset previous = await VortexDataset.OpenAsync(store, cancellationToken: ct);
        VacuumResult result = await dataset.VacuumAsync(new VacuumOptions { TimeProvider = clock }, ct);
        Assert.Equal([latest, latest - 1, latest - 2], result.Retained);
        Assert.Contains(CommitKey.For(1), result.Deleted);

        // Every retained version still reads whole: its objects and pages were marked.
        foreach (ulong version in result.Retained)
        {
            Assert.NotNull(await store.HeadAsync(CommitKey.For(version), ct));
        }

        Assert.Equal(Objects * PerObject, (await KeysAsync(previous.ScanBuilder())).Count);
    }

    /// <summary>
    /// Thousands of orphans go in requests of a thousand keys at most, as the partials under <c>learned/</c> do: the listing
    /// is read as it comes and the deletes sent as they fill, rather than the whole listing held and sent in one request.
    /// </summary>
    [Fact]
    public async Task ManyOrphansAreDeletedAThousandAtATime()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Decoders.EnsureRegistered();
        DTypeArena types = new DTypeArena();
        DType schema = Schema(types);
        ManualClock clock = new ManualClock(new DateTimeOffset(2026, 9, 18, 12, 0, 0, TimeSpan.Zero));
        await using MemoryObjectStore inner = new MemoryObjectStore { TimeProvider = clock };
        await using (VortexDataset written = await VortexDataset.CreateAsync(inner, schema, Options(), ct))
        {
            await written.AppendAsync(Of(types, schema, 0, PerObject), ct);
        }

        const int Orphans = 2_500;
        for (int i = 0; i < Orphans; i++)
        {
            await inner.PutIfAbsentAsync(CommitKey.ForData($"orphan-{i:D5}"), new byte[] { 1 }, ct);
        }

        clock.Advance(TimeSpan.FromHours(2));
        await using DeletesInBatches store = new DeletesInBatches(inner);
        await using VortexDataset dataset = await VortexDataset.OpenAsync(store, cancellationToken: ct);
        VacuumResult result = await dataset.VacuumAsync(new VacuumOptions { TimeProvider = clock }, ct);
        Assert.Equal(Orphans, result.Deleted.Count(key => key.Contains("orphan-", StringComparison.Ordinal)));
        Assert.All(store.Batches, size => Assert.InRange(size, 1, 1_000));
        Assert.Equal(PerObject, (await KeysAsync(dataset.ScanBuilder())).Count);
    }

    /// <summary>A store that notes the keys of each delete it is asked.</summary>
    private sealed class DeletesInBatches(IObjectStore inner) : ForwardingStore(inner)
    {
        internal System.Collections.Concurrent.ConcurrentQueue<int> Batches { get; } = new();

        public override ValueTask DeleteAsync(IReadOnlyList<string> keys, CancellationToken cancellationToken)
        {
            Batches.Enqueue(keys.Count);
            return base.DeleteAsync(keys, cancellationToken);
        }
    }

    /// <summary>
    /// The versions a vacuum retains are those the setting and the window name, counted from the latest, whatever order the
    /// store lists the commits in: a store of a third party that lists them oldest first had it retain the oldest and delete
    /// what the latest reads.
    /// </summary>
    [Fact]
    public async Task AVacuumRetainsTheSameVersionsWhateverOrderTheCommitsAreListedIn()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Decoders.EnsureRegistered();
        DTypeArena types = new DTypeArena();
        DType schema = Schema(types);
        ManualClock clock = new ManualClock(new DateTimeOffset(2026, 9, 18, 12, 0, 0, TimeSpan.Zero));
        await using MemoryObjectStore inner = new MemoryObjectStore { TimeProvider = clock };
        await using (VortexDataset written = await VortexDataset.CreateAsync(inner, schema, Options() with { RetainedVersions = 2 }, ct))
        {
            for (int i = 0; i < Objects; i++)
            {
                await written.AppendAsync(Of(types, schema, i * PerObject, PerObject), ct);
            }
        }

        clock.Advance(TimeSpan.FromDays(30));
        await using ListsOldestFirst store = new ListsOldestFirst(inner);
        await using VortexDataset dataset = await VortexDataset.OpenAsync(store, cancellationToken: ct);
        ulong latest = dataset.Version;
        VacuumResult result = await dataset.VacuumAsync(new VacuumOptions { TimeProvider = clock }, ct);
        Assert.Equal([latest, latest - 1, latest - 2], result.Retained);
        Assert.DoesNotContain(CommitKey.For(latest), result.Deleted);

        await using VortexDataset fresh = await VortexDataset.OpenAsync(inner, cancellationToken: ct);
        Assert.Equal(Enumerable.Range(0, Objects * PerObject).Select(i => (long)i), (await KeysAsync(fresh.ScanBuilder())).Order());
    }

    /// <summary>
    /// A store that lists a prefix's first object as its own store does, the newest commit, which is all an open reads of the
    /// listing, and the others in the reverse order: the oldest commit next.
    /// </summary>
    private sealed class ListsOldestFirst(IObjectStore inner) : ForwardingStore(inner)
    {
        public override async IAsyncEnumerable<ObjectListing> ListAsync(
            string prefix, string? startAfter, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            List<ObjectListing> listed = [];
            await foreach (ObjectListing entry in Inner.ListAsync(prefix, startAfter, cancellationToken))
            {
                listed.Add(entry);
            }

            for (int i = 0; i < listed.Count; i++)
            {
                yield return listed[i == 0 ? 0 : listed.Count - i];
            }
        }
    }

    /// <summary>
    /// A vacuum reads each version it retains whole, in one request, and no page of theirs on its own: marked from the
    /// oldest, every page a version wrote lies in its own object, read already, and a later version names only pages an
    /// earlier one walked. The reads go side by side, so its round trips do not follow its versions. Marked from the latest,
    /// a walk of its tree asked for each page of the older versions one after the other, and the pages of a commit past
    /// the read that opens it each took a request of their own.
    /// </summary>
    [Fact]
    public async Task AVacuumReadsEachVersionItRetainsInOneRequest()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using MemoryObjectStore inner = new MemoryObjectStore();
        await using RoundStore rounds = new RoundStore(inner);
        await using CountingObjectStore store = new CountingObjectStore(rounds);
        CommitOptions options = CommitBytesBudgetTests.Options();
        await DatasetCommitter.CommitAsync(store, [.. Enumerable.Range(0, 5_000).Select(i => CommitBytesBudgetTests.Add(i * 2))], options, ct);
        for (int i = 0; i < 64; i++)
        {
            await DatasetCommitter.CommitAsync(store, [CommitBytesBudgetTests.Add((i * 313 % 5_000 * 2) + 1)], options, ct);
        }

        // Some commits outgrow the read that opens a commit, whose pages past it are what the marking read on their own.
        int large = 0;
        for (ulong version = 2; version <= 65; version++)
        {
            large += (await inner.HeadAsync(CommitKey.For(version), ct))!.Value.Length > CommitFormat.OpenBytes ? 1 : 0;
        }

        Assert.True(large > 0, "no commit outgrew the read that opens it");

        // The reads held in rounds, which a busy machine cannot part: the latest's open, then the versions from the oldest,
        // read whole side by side within the window of 32 opens' bytes. The oldest, which holds the first commit's 5 000
        // objects, fills it alone; 46 fit next, then the 17 left.
        store.Reset();
        VacuumResult result = await rounds.RoundsAsync(
            async () => await DatasetVacuum.RunAsync(store, new VacuumOptions { DryRun = true }, cancellationToken: ct),
            [1, 1, 46, 17],
            ct);
        Assert.Equal(65, result.Retained.Length);

        // The latest found by a listing, four listings to sweep, and one read a version.
        Assert.Equal(5, store.CountOf(ObjectOperation.List));
        Assert.Equal(result.Retained.Length + 5, store.Requests);
    }

    [Fact]
    public async Task AVacuumHoldsThePagesOfOneVersionAtATime()
    {
        const int Appends = 48;
        CancellationToken ct = TestContext.Current.CancellationToken;
        Decoders.EnsureRegistered();
        DTypeArena types = new DTypeArena();
        DType schema = Schema(types);
        ManualClock clock = new ManualClock(new DateTimeOffset(2026, 9, 18, 12, 0, 0, TimeSpan.Zero));
        await using MemoryObjectStore store = new MemoryObjectStore { TimeProvider = clock };
        await using VortexDataset dataset = await VortexDataset.CreateAsync(store, schema, Options(), ct);
        for (int i = 0; i < Appends; i++)
        {
            await dataset.AppendAsync(Of(types, schema, i * PerObject, PerObject), ct);
        }

        // Inside the window every version is retained, and each append wrote a leaf of its own, so the marking reads a
        // page a version at least. Kept to the end, they and the regions the open reads brought grew with the versions.
        VacuumResult result = await dataset.VacuumAsync(new VacuumOptions { TimeProvider = clock }, ct);
        Assert.Equal((int)dataset.Version, result.Retained.Length);
        Assert.True(result.PagesRead >= Appends, $"the marking read {result.PagesRead} pages for {Appends} appends");
        Assert.True(
            result.MostInHand <= 8,
            $"the marking held {result.MostInHand} pages and regions at once for {result.Retained.Length} versions");
        Assert.Empty(result.Deleted);

        // And what it let go of it did not need: past the window, the same marking keeps the latest version whole.
        clock.Advance(TimeSpan.FromHours(2));
        VacuumResult swept = await dataset.VacuumAsync(new VacuumOptions { TimeProvider = clock }, ct);
        Assert.Equal([dataset.Version], swept.Retained);
        await using VortexDataset fresh = await VortexDataset.OpenAsync(store, cancellationToken: ct);
        Assert.Equal(Appends * PerObject, (await KeysAsync(fresh.ScanBuilder())).Count);
    }

    [Fact]
    public async Task ACommitHeldOnlyByAFragmentIsKept()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        // An indexing commit writes its fragment into its own commit object. Every later
        // append rewrites the leaf, so that object's PAGES die, and only the entry's fragment
        // reference keeps it: a vacuum that marked pages alone would delete the index under a
        // live object.
        Decoders.EnsureRegistered();
        DTypeArena types = new DTypeArena();
        DType schema = Schema(types);
        ManualClock clock = new ManualClock(new DateTimeOffset(2026, 9, 18, 12, 0, 0, TimeSpan.Zero));
        await using MemoryObjectStore store = new MemoryObjectStore { TimeProvider = clock };
        await using VortexDataset dataset = await VortexDataset.CreateAsync(store, schema, Options(), ct);
        await dataset.AppendAsync(Of(types, schema, 0, PerObject), ct);
        PositionedObject target = await SingleObjectAsync(dataset);
        FragmentResult indexed = await DatasetIndexer.IndexAsync(
            dataset, target, WritePolicy.None.For("measure", IndexSpec.Bloom(falsePositivePpm: 1_000)),
            options: new VortexWriteOptions { IndexBudgetPerMille = 1_000_000 }, cancellationToken: ct);
        Assert.Equal(OperationOutcome.Applied, indexed.Outcome);
        ulong indexing = dataset.Version;
        for (int i = 1; i < Objects; i++)
        {
            await dataset.AppendAsync(Of(types, schema, i * PerObject, PerObject), ct);
        }

        clock.Advance(TimeSpan.FromHours(2));
        VacuumResult result = await dataset.VacuumAsync(new VacuumOptions { TimeProvider = clock }, ct);
        Assert.Equal([dataset.Version], result.Retained);
        Assert.Contains(CommitKey.For(indexing - 1), result.Deleted);
        Assert.DoesNotContain(CommitKey.For(indexing), result.Deleted);

        // The object opens with its fragment, from a fresh handle.
        await using VortexDataset fresh = await VortexDataset.OpenAsync(store, cancellationToken: ct);
        Assert.Equal(Objects * PerObject, (await KeysAsync(fresh.ScanBuilder())).Count);
    }

    [Fact]
    public async Task ACommitWhosePagesTheLatestStillReferencesIsKept()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        // A commit references the pages it did not change where they already are, in older
        // commit objects. On a tree of small pages, appends in key order leave the first leaves
        // where the first commits wrote them, and those commits outlive the window through them.
        Decoders.EnsureRegistered();
        DTypeArena types = new DTypeArena();
        DType schema = Schema(types);
        ManualClock clock = new ManualClock(new DateTimeOffset(2026, 9, 18, 12, 0, 0, TimeSpan.Zero));
        await using MemoryObjectStore store = new MemoryObjectStore { TimeProvider = clock };
        DatasetOptions options = Options() with { Rule = new FillBoundaryRule(400) };
        await using VortexDataset dataset = await VortexDataset.CreateAsync(store, schema, options, ct);
        const int appends = 8;
        for (int i = 0; i < appends; i++)
        {
            await dataset.AppendAsync(Of(types, schema, i * 50, 50), ct);
        }

        Assert.True(dataset.Depth > 1, $"depth {dataset.Depth}");
        clock.Advance(TimeSpan.FromHours(2));
        VacuumResult result = await dataset.VacuumAsync(new VacuumOptions { TimeProvider = clock }, ct);
        Assert.Equal([dataset.Version], result.Retained);

        List<string> commits = [];
        for (ulong version = 1; version < dataset.Version; version++)
        {
            if (await store.HeadAsync(CommitKey.For(version), ct) is not null)
            {
                commits.Add(CommitKey.For(version));
            }
        }

        Assert.NotEmpty(commits);
        Assert.NotEmpty(result.Deleted);

        await using VortexDataset fresh = await VortexDataset.OpenAsync(store, options, ct);
        Assert.Equal(Enumerable.Range(0, appends * 50).Select(i => (long)i), (await KeysAsync(fresh.ScanBuilder())).Order());
    }

    [Fact]
    public async Task ARepackEmptiesTheSparseCommitsSoTheNextVacuumCanTakeThem()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        // When vacuum finds a commit object kept alive by a few live pages among many dead ones, a
        // metadata-only commit rewrites those pages into itself, so the old object can go at the
        // next pass. Old leaves and a fragment keep early commits alive after the window.
        Decoders.EnsureRegistered();
        DTypeArena types = new DTypeArena();
        DType schema = Schema(types);
        ManualClock clock = new ManualClock(new DateTimeOffset(2026, 9, 18, 12, 0, 0, TimeSpan.Zero));
        await using MemoryObjectStore store = new MemoryObjectStore { TimeProvider = clock };
        DatasetOptions options = Options() with { Rule = new FillBoundaryRule(400) };
        await using VortexDataset dataset = await VortexDataset.CreateAsync(store, schema, options, ct);
        const int appends = 8;
        for (int i = 0; i < appends; i++)
        {
            await dataset.AppendAsync(Of(types, schema, i * 50, 50), ct);
            if (i == 0)
            {
                FragmentResult indexed = await DatasetIndexer.IndexAsync(
                    dataset, await SingleObjectAsync(dataset), WritePolicy.None.For("measure", IndexSpec.Bloom(falsePositivePpm: 1_000)),
                    options: new VortexWriteOptions { IndexBudgetPerMille = 1_000_000 }, cancellationToken: ct);
                Assert.Equal(OperationOutcome.Applied, indexed.Outcome);
            }
        }

        List<string> content = Described(await EntriesAsync(dataset));
        clock.Advance(TimeSpan.FromHours(2));

        // Measured: an append here writes a leaf and the internal pages above it, and the leaf stays
        // live, from a quarter to a half of each body, the later ones' trees deeper: the default 0.25
        // names a few of them, a threshold of 1 every commit kept by references alone.
        VacuumResult dry = await dataset.VacuumAsync(new VacuumOptions { TimeProvider = clock, DryRun = true }, ct);
        VacuumResult first = await dataset.VacuumAsync(new VacuumOptions { TimeProvider = clock, RepackBelow = 1.0 }, ct);
        Assert.NotEmpty(first.Sparse);
        Assert.DoesNotContain(dataset.Version, first.Sparse);
        Assert.All(dry.Sparse, version => Assert.Contains(version, first.Sparse));
        Assert.True(dry.Sparse.Count < first.Sparse.Count, $"the default names {dry.Sparse.Count} commits, a threshold of 1 {first.Sparse.Count}");

        (ulong repacked, OperationOutcome outcome) = await dataset.RepackAsync(first.Sparse, ct);
        Assert.Equal(OperationOutcome.Applied, outcome);
        Assert.Equal(repacked, dataset.Version);

        // Placement moved, content did not: every entry as it was, its fragments compared by content
        // -- a fragment reference names where it lies, so the entry holding a moved one is a changed
        // entry and the tree hash moves with it -- a clean verify, and nothing of the version left in
        // the objects it emptied.
        Assert.Equal(content, Described(await EntriesAsync(dataset)));
        Assert.True((await dataset.VerifyAsync(cancellationToken: ct)).Holds);
        foreach (ObjectEntry entry in await EntriesAsync(dataset))
        {
            Assert.All(entry.Fragments, fragment => Assert.DoesNotContain(fragment.Version, first.Sparse));
        }

        // A second repack of the same objects finds nothing to move.
        Assert.Equal(OperationOutcome.AlreadyThere, (await dataset.RepackAsync(first.Sparse, ct)).Outcome);

        // Past the window again, the next vacuum takes every one of them.
        clock.Advance(TimeSpan.FromHours(2));
        VacuumResult second = await dataset.VacuumAsync(new VacuumOptions { TimeProvider = clock }, ct);
        foreach (ulong version in first.Sparse)
        {
            Assert.Contains(CommitKey.For(version), second.Deleted);
        }

        // The repack's own commit is all live past its header but for its table, so nothing is due
        // again at the default threshold: the ratio is over the body, or every repack would make the
        // next one due.
        Assert.Empty(second.Sparse);
        await using VortexDataset fresh = await VortexDataset.OpenAsync(store, options, ct);
        Assert.Equal(Enumerable.Range(0, appends * 50).Select(i => (long)i), (await KeysAsync(fresh.ScanBuilder())).Order());
    }

    [Fact]
    public async Task AnEmptyStoreHasNothingToVacuum()
    {
        await using MemoryObjectStore store = new MemoryObjectStore();
        VacuumResult result = await DatasetVacuum.RunAsync(store, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(0UL, result.Latest);
        Assert.Empty(result.Deleted);
    }

    // ------------------------------------------------------------------------------ helpers

    private static DatasetOptions Options() => new DatasetOptions
    {
        Seed = 0x7AC_0017,
        Layout = new DatasetLayout { SortKey = [LayoutValue.Column("key")] },
        RetentionWindow = Window,
        Write = new VortexWriteOptions { RowBlockSize = 64, DataBlockTargetBytes = 512 },
    };

    private static DType Schema(DTypeArena types) => types.Struct(
        ["key", "measure"],
        [types.Primitive(PType.I64, Nullability.NonNullable), types.Primitive(PType.F64, Nullability.NonNullable)],
        Nullability.NonNullable);

    private static async Task<List<ObjectEntry>> EntriesAsync(VortexDataset dataset)
    {
        List<ObjectEntry> entries = [];
        await foreach (PositionedObject held in dataset.WalkAsync(null, 0, long.MaxValue, null, default))
        {
            entries.Add(held.Entry);
        }

        return entries;
    }

    /// <summary>Each entry by what it is, its fragments by their content rather than their placement.</summary>
    private static List<string> Described(List<ObjectEntry> entries) =>
    [
        .. entries.Select(entry =>
            $"{entry.Key} {entry.Uid:x32} {entry.Rows} {entry.Bytes} {entry.Hash:x32} "
            + string.Join(",", entry.Fragments.Select(fragment => $"{fragment.Length}:{fragment.Hash:x32}"))),
    ];

    private static async Task<PositionedObject> SingleObjectAsync(VortexDataset dataset)
    {
        List<PositionedObject> objects = [];
        await foreach (PositionedObject held in dataset.ScanBuilder().ObjectsAsync())
        {
            objects.Add(held);
        }

        return Assert.Single(objects);
    }

    private static async Task<List<long>> KeysAsync(DatasetScanBuilder scan)
    {
        List<long> keys = [];
        await foreach (RecordBatch batch in scan.ExecuteAsync())
        {
            ReadOnlySpan<long> values = batch.Column(0).AsPrimitive<long>().Values;
            for (int row = 0; row < batch.RowCount; row++)
            {
                keys.Add(values[row]);
            }
        }

        return keys;
    }

    private static async IAsyncEnumerable<RecordBatch> Of(DTypeArena types, DType schema, long from, int count)
    {
        DType i64 = types.Primitive(PType.I64, Nullability.NonNullable);
        DType f64 = types.Primitive(PType.F64, Nullability.NonNullable);
        CanonicalArena arena = new CanonicalArena();
        VortexBuffer keyBuffer = arena.Allocate(count * sizeof(long), sizeof(long), out Span<byte> keyBytes);
        VortexBuffer measures = arena.Allocate(count * sizeof(double), sizeof(double), out Span<byte> measureBytes);
        Span<long> keyValues = MemoryMarshal.Cast<byte, long>(keyBytes);
        Span<double> measureValues = MemoryMarshal.Cast<byte, double>(measureBytes);
        for (int row = 0; row < count; row++)
        {
            keyValues[row] = from + row;
            measureValues[row] = (from + row) / 4.0;
        }

        int keyNode = arena.AddPrimitive(i64, count, Validity.NonNullable, PType.I64, keyBuffer);
        int measureNode = arena.AddPrimitive(f64, count, Validity.NonNullable, PType.F64, measures);
        int root = arena.AddStruct(schema, count, Validity.NonNullable, [keyNode, measureNode]);
        using RecordBatch batch = new RecordBatch(arena, root, 0);
        yield return batch;
        await Task.CompletedTask;
    }

    /// <summary>
    /// A store that, once <see cref="Failing"/> names a commit, fails every read of that one and holds every read of another
    /// commit a while, counting those in flight.
    /// </summary>
    private sealed class FailingCommitStore(IObjectStore inner) : ForwardingStore(inner)
    {
        private int _inFlight;
        private int _delayed;

        internal string? Failing { get; set; }

        internal int InFlight => Volatile.Read(ref _inFlight);

        internal int Delayed => Volatile.Read(ref _delayed);

        public override ValueTask<ObjectRead> ReadAsync(string key, long offset, Memory<byte> destination, string? ifToken, CancellationToken cancellationToken) =>
            Failing is null || !key.StartsWith(CommitKey.Prefix, StringComparison.Ordinal)
                ? Inner.ReadAsync(key, offset, destination, ifToken, cancellationToken)
                : HeldAsync(key, () => Inner.ReadAsync(key, offset, destination, ifToken, cancellationToken));

        public override ValueTask<ObjectRead> ReadTailAsync(string key, Memory<byte> destination, CancellationToken cancellationToken) =>
            Failing is null || !key.StartsWith(CommitKey.Prefix, StringComparison.Ordinal)
                ? Inner.ReadTailAsync(key, destination, cancellationToken)
                : HeldAsync(key, () => Inner.ReadTailAsync(key, destination, cancellationToken));

        private async ValueTask<ObjectRead> HeldAsync(string key, Func<ValueTask<ObjectRead>> read)
        {
            if (string.Equals(key, Failing, StringComparison.Ordinal))
            {
                throw new System.IO.IOException($"The store failed to read '{key}'.");
            }

            Interlocked.Increment(ref _inFlight);
            Interlocked.Increment(ref _delayed);
            try
            {
                await Task.Delay(200).ConfigureAwait(false);
                return await read().ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Decrement(ref _inFlight);
            }
        }
    }
}
