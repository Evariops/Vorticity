// Verify and tampering: an object replaced out of band at equal size, which nothing sees but
// verify, and verify says so; a page, a root, a fragment torn at every byte; a fragment of another
// object, refused.
//
// TWO QUESTIONS PER TEAR, ALWAYS BOTH. Does a reader give a wrong answer -- it may fail, it may
// answer right, it may not answer wrong -- and does verify name the tear. A tear readers cannot see
// at all (a stored page whose inlined twin they read instead, a fragment they leave out) is exactly
// the case where the second question is the only one that finds it.
//
// THE TAMPERING IS OUT OF BAND: the object is deleted and created again under its key with the
// bytes changed, which is the only way bytes change in a store this library writes: it never
// overwrites an object.
using System;
using System.Buffers;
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

public sealed class DatasetVerifyTests
{
    private const int Appends = 8;
    private const int PerAppend = 50;

    [Fact]
    public async Task ADatasetAsWrittenVerifies()
    {
        (MemoryObjectStore store, VortexDataset dataset) = await BuildAsync(indexed: true);
        await using (store)
        await using (dataset)
        {
            DatasetVerification verified = await dataset.VerifyAsync(cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(verified.Holds, string.Join("\n", verified.Problems));
            Assert.Equal(Appends, verified.Objects);
            Assert.Equal(1, verified.Fragments);
            Assert.True(verified.Pages > 1);
            Assert.True(verified.Commits > 1);
            Assert.Equal(0, verified.Unhashed);
        }
    }

    [Fact]
    public async Task AWrongPlaceForAVersionsPagesIsNamedByVerify()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (MemoryObjectStore store, VortexDataset dataset) = await BuildAsync(indexed: false);
        await using (store)
        await using (dataset)
        {
            // A header that says where version 2's pages start, which is what a reader reads them by.
            long start = (await CommitObject.OpenAsync(store, CommitKey.For(2), ct)).HeaderEnd;
            await RewriteHeaderAsync(store, dataset.Version, header => header with { Starts = [new PagesStart(2, start)] });
            DatasetVerification right = await dataset.VerifyAsync(cancellationToken: ct);
            Assert.True(right.Holds, string.Join("\n", right.Problems));

            // A byte off: every page of version 2 read through this header would be refused by its hash.
            await RewriteHeaderAsync(store, dataset.Version, header => header with { Starts = [new PagesStart(2, start + 1)] });
            DatasetVerification wrong = await dataset.VerifyAsync(cancellationToken: ct);
            Assert.False(wrong.Holds);
            Assert.Contains(wrong.Problems, problem => problem.Contains(FormattableString.Invariant($"version 2's pages start at {start + 1}"), StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task AnObjectReplacedAtEqualSizeIsSeenByVerifyAlone()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (MemoryObjectStore store, VortexDataset dataset) = await BuildAsync(indexed: false);
        await using (store)
        await using (dataset)
        {
            ObjectEntry victim = (await EntriesAsync(dataset))[3];
            byte[] bytes = await ReadAllAsync(store, victim.Key);

            // A byte of the data region, well away from the tail a reader parses: the length, the
            // identity and the footer are all as they were.
            bytes[bytes.Length / 4] ^= 0x01;
            await ReplaceAsync(store, victim.Key, bytes);

            // Everything a reader checks still holds: the length, and the identity in the tail it
            // parses. No reader computes the content hash, so no reader can tell.
            Assert.Equal(victim.Bytes, (await store.HeadAsync(victim.Key, ct))!.Value.Length);
            await using (VortexFile reopened = await VortexFile.OpenAsync(
                new ObjectStoreSource(store, victim.Key), new VortexOpenOptions(), ct))
            {
                Assert.Equal(victim.Uid, VortexDataset.Identity(reopened));
                Assert.Equal(victim.Rows, reopened.RowCount);
            }

            DatasetVerification verified = await dataset.VerifyAsync(cancellationToken: ct);
            Assert.False(verified.Holds);
            string problem = Assert.Single(verified.Problems);
            Assert.Contains(victim.Key, problem, StringComparison.Ordinal);
            Assert.Contains("hashes to", problem, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task APageTornAtEveryByteNeverAnswersWrongAndVerifyNamesIt()
    {
        (MemoryObjectStore store, VortexDataset dataset) = await BuildAsync(indexed: false);
        await using (store)
        await using (dataset)
        {
            // The first leaf: written by an early commit and referenced from there ever since.
            // Every header since inlines it too -- a tree this small fits the header's 192 KiB -- so
            // a reader takes the inlined copy and the stored one is verify's alone, which disabling
            // verify's store-only reads proves: this test fails with the root's. A reader that does
            // read a stored page checks it against its reference (CommitPageSource), and may refuse.
            IReadOnlyList<InternalEntry> root = TreePage.ReadInternal(
                await dataset.Pages.ReadPageAsync(dataset.Levels[0].Root, TestContext.Current.CancellationToken));
            PageReference leaf = root[0].Child;
            Assert.NotEqual(dataset.Version, leaf.Version);
            _ = await TearEveryByteAsync(store, dataset, leaf, "the page of version");
        }
    }

    [Fact]
    public async Task ARootTornAtEveryByteIsRefusedByReadersAndNamedByVerify()
    {
        // The root lies once, in the latest commit object's pages region, inside the read that opens
        // the commit, so its header does not inline it again. A reader takes it from that read and
        // checks it against its reference: every torn byte is refused, naming the commit, and none is
        // answered.
        (MemoryObjectStore store, VortexDataset dataset) = await BuildAsync(indexed: false);
        await using (store)
        await using (dataset)
        {
            PageReference root = dataset.Levels[0].Root;
            Assert.Equal(dataset.Version, root.Version);
            Assert.Equal(root.Length, await TearEveryByteAsync(store, dataset, root, "the page of version"));
        }
    }

    [Fact]
    public async Task AFragmentTornAtEveryByteIsLeftOutAndNamedByVerify()
    {
        (MemoryObjectStore store, VortexDataset dataset) = await BuildAsync(indexed: true);
        await using (store)
        await using (dataset)
        {
            PageReference fragment = (await EntriesAsync(dataset)).Single(entry => entry.Fragments.Count > 0).Fragments[0];
            // Left out, not refused: the object answers without its index, as it does for any
            // region that fails, so no tear stops a reader.
            Assert.Equal(0, await TearEveryByteAsync(store, dataset, fragment, "the fragment in version"));
        }
    }

    [Fact]
    public async Task AFragmentOfAnotherObjectIsRefusedAndNamedByVerify()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (MemoryObjectStore store, VortexDataset dataset) = await BuildAsync(indexed: true);
        await using (store)
        await using (dataset)
        {
            List<PositionedObject> objects = await ObjectsAsync(dataset);
            PositionedObject indexed = objects.Single(held => held.Entry.Fragments.Count > 0);
            PositionedObject other = objects.First(held => held.Entry.Fragments.Count == 0);
            ReadOnlyMemory<byte> theirs = await dataset.ReadFragmentAsync(indexed.Entry.Fragments[0], ct);

            // A caller that lies: the operation names the other object, its uid included, and carries
            // bytes built against the indexed one. The commit cannot tell; the fragment's binding
            // to the object it was built from can.
            await dataset.ApplyAsync([new DatasetOperation.AddFragment(other.TreeKey, other.Entry.Uid, theirs)], CommitKind.Index, ct);

            await using (VortexDataset reader = await VortexDataset.OpenAsync(store, Options(), ct))
            {
                Assert.Equal(Expected(), (await KeysAsync(reader.ScanBuilder())).Order());
            }

            DatasetVerification verified = await dataset.VerifyAsync(cancellationToken: ct);
            string problem = Assert.Single(verified.Problems);
            Assert.Contains(other.Entry.Key, problem, StringComparison.Ordinal);
            Assert.Contains("refused", problem, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task AVerifySinceAnotherVersionChecksOnlyWhatChanged()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (MemoryObjectStore store, VortexDataset dataset) = await BuildAsync(indexed: false);
        await using (store)
        await using (dataset)
        {
            ulong before = dataset.Version;
            DatasetVerification whole = await dataset.VerifyAsync(cancellationToken: ct);
            Assert.True(whole.Holds);

            DTypeArena types = new DTypeArena();
            await dataset.AppendAsync(Of(types, Schema(types), Appends * PerAppend, PerAppend), ct);
            DatasetVerification since = await dataset.VerifyAsync(since: before, cancellationToken: ct);
            Assert.True(since.Holds, string.Join("\n", since.Problems));
            Assert.Equal(1, since.Objects);
            Assert.True(since.Pages < whole.Pages, $"{since.Pages} pages against {whole.Pages}");

            // What the older version vouched for is trusted, and what is new is not: a tear in an
            // old object is the full verify's to find, a tear in the new one the incremental's.
            List<ObjectEntry> entries = await EntriesAsync(dataset);
            ObjectEntry old = entries[0];
            ObjectEntry fresh = entries[^1];
            await FlipAsync(store, old.Key, 0.25);
            await FlipAsync(store, fresh.Key, 0.25);
            DatasetVerification incremental = await dataset.VerifyAsync(since: before, cancellationToken: ct);
            Assert.Contains(fresh.Key, Assert.Single(incremental.Problems), StringComparison.Ordinal);
            Assert.Equal(2, (await dataset.VerifyAsync(cancellationToken: ct)).Problems.Length);
        }
    }

    // Objects checked in turn each waited for the store as many times as they have parts: they are checked side by side, and
    // what is wrong with them named in their order all the same, however late the first one's bytes come.
    [Fact]
    public async Task ObjectsAreCheckedSideBySideAndNamedInTheirOrder()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (MemoryObjectStore store, VortexDataset dataset) = await BuildAsync(indexed: false);
        await using (store)
        await using (dataset)
        {
            List<ObjectEntry> entries = await EntriesAsync(dataset);
            string[] torn = [entries[1].Key, entries[3].Key, entries[6].Key];
            foreach (string key in torn)
            {
                await FlipAsync(store, key, 0.25);
            }

            InFlightStore counted = new InFlightStore(store);
            await using VortexDataset reader = await VortexDataset.OpenAsync(counted, Options(), ct);
            DatasetVerification verified = await reader.VerifyAsync(cancellationToken: ct);
            Assert.True(counted.MostInFlight >= 4, $"{counted.MostInFlight} reads of data objects in flight at most");
            Assert.Equal(torn, verified.Problems.Select(problem => torn.Single(key => problem.Contains(key, StringComparison.Ordinal))));
        }
    }

    // ------------------------------------------------------------------------------ the tear

    /// <summary>
    /// Flips each byte of a region of a commit object in turn: a fresh reader must fail or answer
    /// right, and verify must name the region.
    /// </summary>
    /// <returns>How many of the tears a reader refused rather than answered.</returns>
    private static async Task<int> TearEveryByteAsync(
        MemoryObjectStore store, VortexDataset dataset, PageReference region, string named)
    {
        int refused = 0;
        string key = CommitKey.For(region.Version);
        byte[] original = await ReadAllAsync(store, key);
        long start = await CommitObject.PagesStartAsync(store, key, default) + region.Offset;
        List<long> expected = Expected();
        for (int at = 0; at < region.Length; at++)
        {
            byte[] torn = (byte[])original.Clone();
            torn[start + at] ^= 0x5A;
            await ReplaceAsync(store, key, torn);

            try
            {
                await using VortexDataset reader = await VortexDataset.OpenAsync(store, Options());
                Assert.Equal(expected, (await KeysAsync(reader.ScanBuilder())).Order());
            }
            catch (TornCommitException refusal)
            {
                // A reader that refuses is a reader that did not answer wrong, and it names the commit.
                Assert.Equal(region.Version, refusal.Version);
                refused++;
            }

            DatasetVerification verified = await dataset.VerifyAsync();
            Assert.False(verified.Holds, $"byte {at} of {region.Length}");
            Assert.Contains(verified.Problems, problem => problem.Contains(named, StringComparison.Ordinal));
        }

        await ReplaceAsync(store, key, original);
        Assert.True((await dataset.VerifyAsync()).Holds);
        return refused;
    }

    // ------------------------------------------------------------------------------ helpers

    /// <summary>
    /// Eight appends in key order on a tree of small pages, so the first leaves stay in the commits
    /// that wrote them; one object indexed by a fragment when asked.
    /// </summary>
    private static async Task<(MemoryObjectStore Store, VortexDataset Dataset)> BuildAsync(bool indexed)
    {
        Decoders.EnsureRegistered();
        DTypeArena types = new DTypeArena();
        DType schema = Schema(types);
        MemoryObjectStore store = new MemoryObjectStore();
        VortexDataset dataset = await VortexDataset.CreateAsync(store, schema, Options());
        for (int i = 0; i < Appends; i++)
        {
            await dataset.AppendAsync(Of(types, schema, i * PerAppend, PerAppend));
            if (indexed && i == 1)
            {
                PositionedObject target = (await ObjectsAsync(dataset))[1];
                FragmentResult result = await DatasetIndexer.IndexAsync(
                    dataset, target, WritePolicy.None.For("measure", IndexSpec.Bloom(falsePositivePpm: 1_000)),
                    options: new VortexWriteOptions { IndexBudgetPerMille = 1_000_000 });
                Assert.Equal(OperationOutcome.Applied, result.Outcome);
            }
        }

        Assert.True(dataset.Depth > 1);
        return (store, dataset);
    }

    private static DatasetOptions Options() => new DatasetOptions
    {
        Seed = 0x7E81_F1ED,
        Layout = new DatasetLayout { SortKey = [LayoutValue.Column("key")] },
        Rule = new FillBoundaryRule(400),
        Write = new VortexWriteOptions { RowBlockSize = 64, DataBlockTargetBytes = 512 },
    };

    private static List<long> Expected() => [.. Enumerable.Range(0, Appends * PerAppend).Select(i => (long)i)];

    private static async Task<byte[]> ReadAllAsync(MemoryObjectStore store, string key)
    {
        long length = (await store.HeadAsync(key, default))!.Value.Length;
        using ObjectRange range = await store.GetRangeAsync(key, 0, (int)length, default);
        return range.Bytes.ToArray();
    }

    private static async Task ReplaceAsync(MemoryObjectStore store, string key, byte[] bytes)
    {
        await store.DeleteAsync(key, default);
        Assert.Equal(PutOutcome.Created, await store.PutIfAbsentAsync(key, bytes, default));
    }

    /// <summary>A commit object written again with <paramref name="change"/> made to its header, its pages and fragments where they lay.</summary>
    private static async Task RewriteHeaderAsync(MemoryObjectStore store, ulong version, Func<CommitHeader, CommitHeader> change)
    {
        string key = CommitKey.For(version);
        byte[] bytes = await ReadAllAsync(store, key);
        CommitObject commit = CommitObject.Open(bytes, bytes.Length);
        CommitObjectBuilder builder = new CommitObjectBuilder(version);
        List<(PageReference Reference, bool Page)> body = [.. commit.Table.Pages.Select(page => (page, true)), .. commit.Table.Fragments.Select(fragment => (fragment, false))];
        foreach ((PageReference reference, bool page) in body.OrderBy(item => item.Reference.Offset))
        {
            ReadOnlySpan<byte> held = bytes.AsSpan((int)(commit.HeaderEnd + reference.Offset), reference.Length);
            Assert.Equal(reference, page ? builder.AddPage(held) : builder.AddFragment(held));
        }

        await ReplaceAsync(store, key, builder.Build(change(commit.Header)));
    }

    private static async Task FlipAsync(MemoryObjectStore store, string key, double where)
    {
        byte[] bytes = await ReadAllAsync(store, key);
        bytes[(int)(bytes.Length * where)] ^= 0x01;
        await ReplaceAsync(store, key, bytes);
    }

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

    private static async Task<List<PositionedObject>> ObjectsAsync(VortexDataset dataset)
    {
        List<PositionedObject> objects = [];
        await foreach (PositionedObject held in dataset.ScanBuilder().ObjectsAsync())
        {
            objects.Add(held);
        }

        return objects;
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
}
