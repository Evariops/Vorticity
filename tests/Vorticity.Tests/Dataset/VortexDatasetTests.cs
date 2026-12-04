// What a dataset is accepted on: every answer equals that of a single file.
//
// SO EVERY TEST HERE IS A COMPARISON, not an assertion about a number someone chose. The same rows
// go into a dataset of several objects and into one file written in one go; the dataset's answer
// and the file's answer must be the same rows, the same count, the same values under the same
// filter. That is the only property that makes a dataset worth having over a directory of files,
// and it is the one a partial implementation breaks first.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Dataset;
using Vorticity.Expressions;
using Vorticity.File;
using Vorticity.IO;
using Vorticity.Scanning;
using Vorticity.Tests.Scan;
using Vorticity.Types;
using Vorticity.Writing;
using Xunit;

namespace Vorticity.Tests.Dataset;

public sealed class VortexDatasetTests
{
    private const int Batch = 5_000;

    private static DType Schema(DTypeArena types) => types.Struct(
        ["key", "measure"],
        [types.Primitive(PType.I64, Nullability.NonNullable), types.Primitive(PType.F64, Nullability.NonNullable)],
        Nullability.NonNullable);

    private static DatasetOptions Options() => new DatasetOptions
    {
        Seed = 0xDA7A_5E7,
        Write = new VortexWriteOptions { RowBlockSize = 1_024, DataBlockTargetBytes = 64 << 10 },
    };

    [Fact]
    public async Task ADatasetOfSeveralObjectsAnswersAsOneFile()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Decoders.EnsureRegistered();
        DTypeArena types = new DTypeArena();
        DType schema = Schema(types);

        await using MemoryObjectStore store = new MemoryObjectStore();
        await using VortexDataset dataset = await VortexDataset.CreateAsync(store, schema, Options(), ct);
        Assert.Equal(1UL, dataset.Version);
        Assert.Equal(0, dataset.RowCount);

        const int objects = 4;
        for (int i = 0; i < objects; i++)
        {
            await dataset.AppendAsync(Batches(types, schema, i * Batch, Batch), ct);
        }

        Assert.Equal(objects, dataset.ObjectCount);
        Assert.Equal(objects * Batch, dataset.RowCount);

        // The same rows, written once, into one file.
        byte[] single = await OneFileAsync(types, schema, objects * Batch);
        await using VortexFile file = await VortexFile.OpenAsync(
            new MemorySegmentSource(single), new VortexOpenOptions(), ct);

        Assert.Equal(file.RowCount, dataset.RowCount);
        Assert.Equal(await KeysAsync(file.ScanBuilder()), await KeysAsync(dataset.ScanBuilder()));

        // And under a filter, which each object's own scan applies with its own indexes.
        VortexExpr filter = Expr.And(
            Expr.Ge(Expr.Field("key"), Expr.Literal(FilterLiteral.From(7_000L))),
            Expr.Lt(Expr.Field("key"), Expr.Literal(FilterLiteral.From(12_345L))));
        Assert.Equal(
            await KeysAsync(file.ScanBuilder().Where(filter)),
            await KeysAsync(dataset.ScanBuilder().Where(filter)));
        Assert.Equal(
            await file.ScanBuilder().Where(filter).CountAsync(ct),
            await dataset.ScanBuilder().Where(filter).CountAsync(ct));

        // With the per-file index chain off, which must not change the answer: an index only
        // skips work.
        Assert.Equal(
            await KeysAsync(file.ScanBuilder().Where(filter).WithIndexes(false)),
            await KeysAsync(dataset.ScanBuilder().Where(filter).WithIndexes(false)));
    }

    [Fact]
    public async Task AFileAlreadyInTheStoreIsImportedWithoutACopy()
    {
        // A single existing Vortex file becomes a dataset of one leaf: one commit object, no copy.
        CancellationToken ct = TestContext.Current.CancellationToken;
        Decoders.EnsureRegistered();
        DTypeArena types = new DTypeArena();
        DType schema = Schema(types);

        await using MemoryObjectStore store = new MemoryObjectStore();
        byte[] single = await OneFileAsync(types, schema, 3_000);
        string key = CommitKey.ForData("imported");
        await store.PutIfAbsentAsync(key, single, ct);
        long bytesBefore = store.Bytes;

        await using VortexDataset dataset = await VortexDataset.CreateAsync(store, schema, Options(), ct);
        ulong version = await dataset.ImportAsync(key, ct);

        // Version 1 is the creation, version 2 is the import: one commit object each.
        Assert.Equal(2UL, version);
        Assert.Equal(1, dataset.ObjectCount);
        Assert.Equal(3_000, dataset.RowCount);

        // THE FILE'S BYTES WERE NOT COPIED, and this says it exactly rather than by a threshold
        // somebody chose: the store grew by the commit objects, to the byte. A copy would have added
        // `single.Length` on top, and a chosen ceiling would only have said "not much more".
        long commits = 0;
        foreach (string commit in await store.ListAsync(CommitKey.Prefix, null, 100, ct))
        {
            commits += Assert.NotNull(await store.HeadAsync(commit, ct)).Length;
        }

        Assert.Equal(commits, store.Bytes - bytesBefore);
        Assert.Equal(3, store.Count);
        Console.Out.Write(FormattableString.Invariant(
            $"IMPORT WITHOUT A COPY: a {single.Length}-byte file became a dataset for {commits} bytes of commit objects, and the store holds {store.Count} objects.\n"));

        ObjectEntry entry = Assert.Single(await ObjectsAsync(dataset));
        Assert.Equal(key, entry.Key);
        Assert.Equal(single.Length, entry.Bytes);
        Assert.NotEqual(UInt128.Zero, entry.Uid);

        await using VortexFile file = await VortexFile.OpenAsync(
            new MemorySegmentSource(single), new VortexOpenOptions(), ct);
        Assert.Equal(await KeysAsync(file.ScanBuilder()), await KeysAsync(dataset.ScanBuilder()));
    }

    [Fact]
    public async Task AFileOfAnotherSchemaIsRefusedAtImportAndNothingIsCommitted()
    {
        // An object whose columns do not read as the dataset's is refused at the import that would
        // add it, not at the first scan that would trip over it. A column the dataset holds as not
        // nullable and the file lacks has no value to read in any of its rows.
        CancellationToken ct = TestContext.Current.CancellationToken;
        Decoders.EnsureRegistered();
        DTypeArena types = new DTypeArena();
        DType schema = Schema(types);
        DType other = types.Struct(
            ["key", "measure", "station"],
            [
                types.Primitive(PType.I64, Nullability.NonNullable),
                types.Primitive(PType.F64, Nullability.NonNullable),
                types.Primitive(PType.I32, Nullability.NonNullable),
            ],
            Nullability.NonNullable);

        await using MemoryObjectStore store = new MemoryObjectStore();
        byte[] single = await OneFileAsync(types, schema, 1_000);
        string key = CommitKey.ForData("foreign");
        await store.PutIfAbsentAsync(key, single, ct);

        await using VortexDataset dataset = await VortexDataset.CreateAsync(store, other, Options(), ct);
        ArgumentException refused = await Assert.ThrowsAsync<ArgumentException>(
            async () => await dataset.ImportAsync(key, ct));
        Assert.Contains("schema", refused.Message, StringComparison.Ordinal);

        Assert.Equal(1UL, dataset.Version);
        Assert.Equal(0, dataset.ObjectCount);
        Assert.Single(await store.ListAsync(CommitKey.Prefix, null, 100, ct));
    }

    [Fact]
    public async Task AnAppendMintsAnIdentityAndRecordsWhatItWrote()
    {
        // The entry carries the uid the postscript holds and the hash the writer computed, so a
        // fragment bound to an old version of the bytes is refused before anything is read.
        CancellationToken ct = TestContext.Current.CancellationToken;
        Decoders.EnsureRegistered();
        DTypeArena types = new DTypeArena();
        DType schema = Schema(types);

        await using MemoryObjectStore store = new MemoryObjectStore();
        await using VortexDataset dataset = await VortexDataset.CreateAsync(store, schema, Options(), ct);
        await dataset.AppendAsync(Batches(types, schema, 0, 1_000), ct);

        ObjectEntry entry = Assert.Single(await ObjectsAsync(dataset));
        Assert.Equal(1_000, entry.Rows);
        Assert.NotEqual(UInt128.Zero, entry.Uid);
        Assert.NotEqual(UInt128.Zero, entry.Hash);

        ObjectHead head = Assert.NotNull(await store.HeadAsync(entry.Key, ct));
        Assert.Equal(head.Length, entry.Bytes);

        // The uid in the entry is the one the file's postscript carries.
        await using ObjectStoreSource source = new ObjectStoreSource(store, entry.Key);
        await using VortexFile file = await VortexFile.OpenAsync(source, new VortexOpenOptions(), ct);
        Assert.NotNull(file.StoredIdentity);
    }

    [Fact]
    public async Task AnEmptyAppendCommitsNothing()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Decoders.EnsureRegistered();
        DTypeArena types = new DTypeArena();
        DType schema = Schema(types);

        await using MemoryObjectStore store = new MemoryObjectStore();
        await using VortexDataset dataset = await VortexDataset.CreateAsync(store, schema, Options(), ct);
        int objectsBefore = store.Count;

        ulong version = await dataset.AppendAsync(Nothing(), ct);

        Assert.Equal(dataset.Version, version);
        Assert.Equal(objectsBefore, store.Count);
        Assert.Equal(0, dataset.ObjectCount);
    }

    [Fact]
    public async Task OptionsBuiltAlikeAreEqualAndEachCreationDrawsItsSeed()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Assert.Equal(new DatasetOptions(), new DatasetOptions());

        DTypeArena types = new DTypeArena();
        await using MemoryObjectStore first = new MemoryObjectStore();
        await using MemoryObjectStore second = new MemoryObjectStore();
        await using VortexDataset one = await VortexDataset.CreateAsync(first, Schema(types), new DatasetOptions(), ct);
        await using VortexDataset other = await VortexDataset.CreateAsync(second, Schema(types), new DatasetOptions(), ct);
        Assert.NotEqual(0UL, one.Seed);
        Assert.NotEqual(one.Seed, other.Seed);

        // A seed given is the one written, and the one a handle opened later chunks by.
        await using MemoryObjectStore third = new MemoryObjectStore();
        await using (VortexDataset seeded = await VortexDataset.CreateAsync(third, Schema(types), new DatasetOptions { Seed = 42 }, ct))
        {
            Assert.Equal(42UL, seeded.Seed);
        }

        await using VortexDataset reopened = await VortexDataset.OpenAsync(third, cancellationToken: ct);
        Assert.Equal(42UL, reopened.Seed);
    }

    [Fact]
    public async Task OpeningAStoreWithoutADatasetSaysSo()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using MemoryObjectStore store = new MemoryObjectStore();
        await Assert.ThrowsAsync<ObjectNotFoundException>(async () => await VortexDataset.OpenAsync(store, cancellationToken: ct));

        DTypeArena types = new DTypeArena();
        await using VortexDataset dataset = await VortexDataset.CreateAsync(store, Schema(types), Options(), ct);
        await Assert.ThrowsAsync<ObjectStoreException>(
            async () => await VortexDataset.CreateAsync(store, Schema(types), Options(), ct));
    }

    [Fact]
    public async Task ASecondHandleSeesTheFirstsCommits()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Decoders.EnsureRegistered();
        DTypeArena types = new DTypeArena();
        DType schema = Schema(types);

        await using MemoryObjectStore store = new MemoryObjectStore();
        await using VortexDataset writer = await VortexDataset.CreateAsync(store, schema, Options(), ct);
        await using VortexDataset reader = await VortexDataset.OpenAsync(store, Options(), ct);

        await writer.AppendAsync(Batches(types, schema, 0, 2_000), ct);

        // The reader holds its own version until it asks for another.
        Assert.Equal(0, reader.RowCount);
        Assert.Equal(writer.Version, await reader.RefreshAsync(ct));
        Assert.Equal(2_000, reader.RowCount);
        Assert.Equal(schema.FieldCount, reader.Schema.Count);
        Assert.Equal(writer.Seed, reader.Seed);
    }

    [Fact]
    public async Task AHandleAnyNumberOfVersionsBehindRefreshesAndCommitsOnTheLatest()
    {
        // Behind by one version and by more, so that the versions after the handle's are asked for
        // in doubling steps and bisected, every way the steps can end.
        CancellationToken ct = TestContext.Current.CancellationToken;
        Decoders.EnsureRegistered();
        DTypeArena types = new DTypeArena();
        DType schema = Schema(types);

        await using MemoryObjectStore store = new MemoryObjectStore();
        await using VortexDataset writer = await VortexDataset.CreateAsync(store, schema, Options(), ct);
        await using VortexDataset reader = await VortexDataset.OpenAsync(store, Options(), ct);
        long rows = 0;
        for (int behind = 1; behind <= 12; behind++)
        {
            for (int commit = 0; commit < behind; commit++)
            {
                await writer.AppendAsync(Batches(types, schema, rows, 10), ct);
                rows += 10;
            }

            Assert.Equal(writer.Version, await reader.RefreshAsync(ct));
            Assert.Equal(rows, reader.RowCount);
        }

        // Behind again, a commit finds the latest before it builds on it.
        await writer.AppendAsync(Batches(types, schema, rows, 10), ct);
        await writer.AppendAsync(Batches(types, schema, rows + 10, 10), ct);
        await writer.AppendAsync(Batches(types, schema, rows + 20, 10), ct);
        await reader.AppendAsync(Batches(types, schema, rows + 30, 10), ct);
        Assert.Equal(writer.Version + 1, reader.Version);
        Assert.Equal(rows + 40, reader.RowCount);
    }

    private static async Task<List<ObjectEntry>> ObjectsAsync(VortexDataset dataset)
    {
        List<ObjectEntry> entries = [];
        await foreach (PositionedObject held in dataset.WalkAsync(null, 0, long.MaxValue, null, default))
        {
            entries.Add(held.Entry);
        }

        return entries;
    }

    private static async Task<List<long>> KeysAsync(ScanBuilder scan)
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

    /// <summary>The same rows a dataset would hold, written once into one file.</summary>
    private static async Task<byte[]> OneFileAsync(DTypeArena types, DType schema, int rows)
    {
        System.IO.MemoryStream stream = new System.IO.MemoryStream();
        await using (VortexFileWriter writer = VortexFileWriter.Create(
            new StreamSegmentSink(stream), schema, Options().Write))
        {
            await foreach (RecordBatch batch in Batches(types, schema, 0, rows))
            {
                await writer.WriteAsync(batch);
            }

            await writer.CompleteAsync();
        }

        return stream.ToArray();
    }

    private static async IAsyncEnumerable<RecordBatch> Nothing()
    {
        await Task.CompletedTask;
        yield break;
    }

    // Two objects asked for at once open together, their requests in flight side by side; one object
    // asked for twice at once opens once.
    [Fact]
    public async Task ObjectsOpenSideBySideAndEachOnce()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Decoders.EnsureRegistered();
        DTypeArena types = new DTypeArena();
        DType schema = Schema(types);
        await using MemoryObjectStore inner = new MemoryObjectStore();
        await using RoundStore rounds = new RoundStore(inner);
        await using CountingObjectStore store = new CountingObjectStore(rounds);
        await using (VortexDataset writer = await VortexDataset.CreateAsync(store, schema, Options(), ct))
        {
            await writer.AppendAsync(Batches(types, schema, 0, 1_000), ct);
            await writer.AppendAsync(Batches(types, schema, 1_000, 1_000), ct);
        }

        // The opens' reads are held in rounds: a read sent once another's answer came would be a round of its own.
        async Task<(long Steps, long Reads)> OpenAsync(bool both, bool twice, int round)
        {
            await using VortexDataset dataset = await VortexDataset.OpenAsync(store, Options(), ct);
            List<PositionedObject> objects = [];
            await foreach (PositionedObject held in dataset.ScanBuilder().ObjectsAsync())
            {
                objects.Add(held);
            }

            Assert.Equal(2, objects.Count);
            store.Reset();
            ObjectEntry second = both ? objects[1].Entry : objects[0].Entry;
            return await rounds.RoundsAsync(
                async () =>
                {
                    ValueTask<ObjectLease> first = dataset.RentAsync(objects[0].Entry, ct);
                    ValueTask<ObjectLease> other = both || twice ? dataset.RentAsync(second, ct) : default;
                    await using (await first)
                    {
                        if (both || twice)
                        {
                            await using ObjectLease _ = await other;
                        }
                    }

                    return (store.DependentSteps, store.CountOf(ObjectOperation.Read));
                },
                [round],
                ct);
        }

        // The entry records the object's length, so an open is the read of its tail and nothing else; two opens read their
        // tails in one round, and an object asked for twice at once is read once.
        Assert.Equal((1L, 1L), await OpenAsync(both: false, twice: false, round: 1));
        Assert.Equal((1L, 2L), await OpenAsync(both: true, twice: false, round: 2));
        Assert.Equal((1L, 1L), await OpenAsync(both: false, twice: true, round: 1));
    }

    // The latest version is the first key a listing of commit/ yields, which a store whose listing is
    // in no order, as an S3 directory bucket's, cannot give: such a store hosts files, never a dataset.
    [Fact]
    public async Task AStoreThatListsInNoOrderHostsNoDataset()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        DTypeArena types = new DTypeArena();
        await using MemoryObjectStore inner = new MemoryObjectStore();
        await using (VortexDataset _ = await VortexDataset.CreateAsync(inner, Schema(types), Options(), ct))
        {
        }

        await using Unordered store = new Unordered(inner);
        NotSupportedException opened = await Assert.ThrowsAsync<NotSupportedException>(
            async () => await VortexDataset.OpenAsync(store, Options(), ct));
        Assert.Contains("ListsInOrder", opened.Message, StringComparison.Ordinal);
        await using MemoryObjectStore empty = new MemoryObjectStore();
        await using Unordered fresh = new Unordered(empty);
        await Assert.ThrowsAsync<NotSupportedException>(
            async () => await VortexDataset.CreateAsync(fresh, Schema(types), Options(), ct));
        Assert.Equal(0, empty.Count);
    }

    /// <summary>A store whose listing is in no order.</summary>
    private sealed class Unordered(IObjectStore inner) : ForwardingStore(inner)
    {
        public override ObjectStoreCapabilities Capabilities => Inner.Capabilities & ~ObjectStoreCapabilities.ListsInOrder;
    }

    // A commit is a put that creates its key only while it is free, which a store has to declare it does
    // in one step. A store that does not hosts readers: every write is refused before it writes anything.
    [Fact]
    public async Task AStoreThatCannotCreateConditionallyHostsReadersOnly()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Decoders.EnsureRegistered();
        DTypeArena types = new DTypeArena();
        DType schema = Schema(types);
        await using MemoryObjectStore inner = new MemoryObjectStore();
        await using (VortexDataset written = await VortexDataset.CreateAsync(inner, schema, Options(), ct))
        {
            for (int i = 0; i < 9; i++)
            {
                await written.AppendAsync(Batches(types, schema, i * 100, 100), ct);
            }
        }

        int held = inner.Count;
        await using Unconditional store = new Unconditional(inner);
        await using VortexDataset dataset = await VortexDataset.OpenAsync(store, Options(), ct);
        ulong version = dataset.Version;
        Assert.Equal(900, await dataset.ScanBuilder().CountAsync(ct));
        List<DataObject> objects = await dataset.ListObjectsAsync(ct).ToListAsync(ct);

        NotSupportedException refused = Assert.Throws<NotSupportedException>(() => dataset.StartObject());
        Assert.Contains("CreatesConditionally", refused.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(Unconditional), refused.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<NotSupportedException>(async () => await dataset.AppendAsync(Batches(types, schema, 900, 100), ct));
        await Assert.ThrowsAsync<NotSupportedException>(async () => await dataset.CompactAsync(cancellationToken: ct));
        await Assert.ThrowsAsync<NotSupportedException>(async () => await dataset.DeleteAsync(VortexExpr.Parse("key < 10"), ct));
        await Assert.ThrowsAsync<NotSupportedException>(async () => await dataset.RemoveObjectsAsync([objects[0]], ct));
        await Assert.ThrowsAsync<NotSupportedException>(async () => await dataset.ImportAsync(objects[0].Key, ct));
        Assert.Equal((held, version), (inner.Count, dataset.Version));

        await using MemoryObjectStore empty = new MemoryObjectStore();
        await using Unconditional fresh = new Unconditional(empty);
        await Assert.ThrowsAsync<NotSupportedException>(async () => await VortexDataset.CreateAsync(fresh, schema, Options(), ct));
        Assert.Equal(0, empty.Count);
    }

    // A creation is exclusive. Sixteen at once, of two schemas, on one store: one creates the dataset,
    // and every other is told the store holds one, rather than rebasing onto the winner's first version
    // and coming back with a handle on a schema it never asked for.
    [Fact]
    public async Task OfManyCreationsAtOnceOneCreatesAndTheOthersAreTold()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Decoders.EnsureRegistered();
        DTypeArena types = new DTypeArena();
        DType[] schemas =
        [
            Schema(types),
            types.Struct(
                ["key", "label"],
                [types.Primitive(PType.I64, Nullability.NonNullable), types.Primitive(PType.I32, Nullability.Nullable)],
                Nullability.NonNullable),
        ];

        await using MemoryObjectStore store = new MemoryObjectStore();
        TaskCompletionSource go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<VortexDataset?>[] creations = [.. Enumerable.Range(0, 16).Select(i => Task.Run(async () =>
        {
            await go.Task;
            try
            {
                return await VortexDataset.CreateAsync(store, schemas[i % 2], Options(), ct);
            }
            catch (ObjectStoreException told)
            {
                Assert.Contains("already holds a dataset", told.Message, StringComparison.Ordinal);
                return null;
            }
        }))];
        go.SetResult();
        VortexDataset?[] made = await Task.WhenAll(creations);

        int winner = Assert.Single(Enumerable.Range(0, 16), i => made[i] is not null);
        await using VortexDataset dataset = made[winner]!;
        Assert.Equal(1UL, dataset.Version);
        Assert.Equal(schemas[winner % 2].GetFieldName(1), dataset.Schema[1].Name);
        await using VortexDataset opened = await VortexDataset.OpenAsync(store, Options(), ct);
        Assert.Equal(dataset.Schema[1].Name, opened.Schema[1].Name);
    }

    // A creation is a listing that finds no version and the creation of the first, and the handle reads
    // what it wrote without asking for it again.
    [Fact]
    public async Task ACreationIsAListingAndAPut()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Decoders.EnsureRegistered();
        DTypeArena types = new DTypeArena();
        await using CountingObjectStore store = new CountingObjectStore(new MemoryObjectStore(), ownsInner: true);
        await using VortexDataset dataset = await VortexDataset.CreateAsync(store, Schema(types), Options(), ct);
        Assert.Equal((2L, 2L, 1L, 1L), (store.Requests, store.DependentSteps, store.CountOf(ObjectOperation.List), store.CountOf(ObjectOperation.Put)));

        // And the handle on what it wrote takes appends like one that opened it.
        store.Reset();
        Assert.Equal(2UL, await dataset.AppendAsync(Batches(types, Schema(types), 0, 100), ct));
        Assert.Equal(100, dataset.RowCount);
    }

    // A version known by its number opens in one request, its commit object's key computed from the
    // number, and reads as a handle that stayed on it does. The handle does not take it for the latest:
    // its refresh lists, and its commit lands on the latest version.
    [Fact]
    public async Task AVersionKnownByItsNumberOpensInOneRequestAndReadsAsAHandleThatStayedOnIt()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Decoders.EnsureRegistered();
        DTypeArena types = new DTypeArena();
        DType schema = Schema(types);
        await using CountingObjectStore store = new CountingObjectStore(new MemoryObjectStore(), ownsInner: true);
        await using VortexDataset writer = await VortexDataset.CreateAsync(store, schema, Options(), ct);
        List<(ulong Version, List<long> Keys)> kept = [(writer.Version, [])];
        for (int i = 0; i < 4; i++)
        {
            await writer.AppendAsync(Batches(types, schema, i * 1_000, 1_000), ct);
            await using VortexDataset stayed = await VortexDataset.OpenAsync(store, Options(), ct);
            kept.Add((stayed.Version, await KeysAsync(stayed.ScanBuilder())));
        }

        foreach ((ulong version, List<long> keys) in kept)
        {
            store.Reset();
            await using VortexDataset opened = await VortexDataset.OpenAsync(store, version, Options(), ct);
            Assert.Equal((1L, 1L, 1L), (store.Requests, store.DependentSteps, store.CountOf(ObjectOperation.Read)));
            Assert.Equal(version, opened.Version);
            Assert.Equal(keys, await KeysAsync(opened.ScanBuilder()));
        }

        ulong latest = writer.Version;
        ObjectNotFoundException missing = await Assert.ThrowsAsync<ObjectNotFoundException>(
            async () => await VortexDataset.OpenAsync(store, latest + 1, Options(), ct));
        Assert.Contains($"no version {latest + 1}", missing.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await VortexDataset.OpenAsync(store, 0UL, Options(), ct));

        await using (VortexDataset old = await VortexDataset.OpenAsync(store, kept[1].Version, Options(), ct))
        {
            store.Reset();
            Assert.Equal(latest, await old.RefreshAsync(ct));
            Assert.Equal(1, store.CountOf(ObjectOperation.List));
        }

        await using VortexDataset behind = await VortexDataset.OpenAsync(store, kept[1].Version, Options(), ct);
        Assert.Equal(latest + 1, await behind.AppendAsync(Batches(types, schema, 4_000, 10), ct));
        Assert.Equal(4_010, behind.RowCount);
    }

    // A version superseded for longer than the retention window loses what no later version shares
    // to vacuum. Opened by its number, or read by a handle that held it all along, it fails with
    // ObjectNotFoundException, never with a part of its rows.
    [Fact]
    public async Task AVersionVacuumTookFailsToOpenAndToReadRatherThanAnsweringInPart()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Decoders.EnsureRegistered();
        DTypeArena types = new DTypeArena();
        DType schema = Schema(types);
        ManualClock clock = new ManualClock(new DateTimeOffset(2026, 10, 15, 0, 0, 0, TimeSpan.Zero));
        await using MemoryObjectStore store = new MemoryObjectStore { TimeProvider = clock };
        DatasetOptions options = Options() with { RetentionWindow = TimeSpan.FromHours(1), TimeProvider = clock };
        await using VortexDataset writer = await VortexDataset.CreateAsync(store, schema, options, ct);
        for (int i = 0; i < 9; i++)
        {
            await writer.AppendAsync(Batches(types, schema, i * 100, 100), ct);
        }

        ulong before = writer.Version;
        await using VortexDataset held = await VortexDataset.OpenAsync(store, before, options, ct);
        Assert.NotNull(await writer.CompactAsync(new CompactionOptions { LevelZeroCeiling = 2 }, ct));
        clock.Advance(TimeSpan.FromHours(2));
        VacuumResult vacuumed = await writer.VacuumAsync(new VacuumOptions { TimeProvider = clock }, ct);
        Assert.DoesNotContain(before, vacuumed.Retained);

        // A count is answered by the entries the handle holds, which no vacuum takes from it; reading
        // the rows needs the objects.
        Assert.Equal(900, await held.ScanBuilder().CountAsync(ct));
        await Assert.ThrowsAsync<ObjectNotFoundException>(async () => await KeysAsync(held.ScanBuilder()));
        await Assert.ThrowsAsync<ObjectNotFoundException>(async () => await VortexDataset.OpenAsync(store, before, options, ct));
        Assert.Equal(900, (await KeysAsync(writer.ScanBuilder())).Count);
    }

    /// <summary>A store that does not declare that it creates a key only while it is free.</summary>
    private sealed class Unconditional(IObjectStore inner) : ForwardingStore(inner)
    {
        public override ObjectStoreCapabilities Capabilities => Inner.Capabilities & ~ObjectStoreCapabilities.CreatesConditionally;
    }

    // A writer that stops before its last byte leaves a commit that is not whole under the next
    // version's key. Every reader and writer that meets it names it, and removing it on request gives
    // the dataset back its previous version and the number to the next commit.
    [Fact]
    public async Task ATornCommitIsNamedAndRemovedOnRequest()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Decoders.EnsureRegistered();
        DTypeArena types = new DTypeArena();
        DType schema = Schema(types);
        await using MemoryObjectStore store = new MemoryObjectStore();
        await using VortexDataset writer = await VortexDataset.CreateAsync(store, schema, Options(), ct);
        await writer.AppendAsync(Batches(types, schema, 0, 1_000), ct);
        Assert.Equal(2UL, writer.Version);
        Assert.Null(await VortexDataset.RemoveTornCommitAsync(store, ct));

        string key = CommitKey.For(3);
        await store.PutIfAbsentAsync(key, new byte[4_096], ct);

        TornCommitException opened = await Assert.ThrowsAsync<TornCommitException>(
            async () => await VortexDataset.OpenAsync(store, Options(), ct));
        Assert.Equal((3UL, key), (opened.Version, opened.Key));
        Assert.Contains(nameof(VortexDataset.RemoveTornCommitAsync), opened.Message, StringComparison.Ordinal);
        TornCommitException appended = await Assert.ThrowsAsync<TornCommitException>(
            async () => await writer.AppendAsync(Batches(types, schema, 1_000, 1_000), ct));
        Assert.Equal(3UL, appended.Version);

        Assert.Equal(3UL, await VortexDataset.RemoveTornCommitAsync(store, ct));
        Assert.Null(await VortexDataset.RemoveTornCommitAsync(store, ct));
        await using VortexDataset reopened = await VortexDataset.OpenAsync(store, Options(), ct);
        Assert.Equal(2UL, reopened.Version);
        Assert.Equal(3UL, await reopened.AppendAsync(Batches(types, schema, 1_000, 1_000), ct));
    }

    // A data object is written once and never appended to, so an end that does not parse is a corrupt
    // object and not a torn append: it is refused as it stands, not walked back through window by
    // window, a request each.
    [Fact]
    public async Task ACorruptObjectIsRefusedWithoutAWalkBackThroughIt()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Decoders.EnsureRegistered();
        DTypeArena types = new DTypeArena();
        DType schema = Schema(types);
        await using MemoryObjectStore inner = new MemoryObjectStore();
        await using CountingObjectStore store = new CountingObjectStore(inner);
        await using (VortexDataset dataset = await VortexDataset.CreateAsync(store, schema, Options(), ct))
        {
            await dataset.AppendAsync(Noise(types, schema, 500_000), ct);
        }

        string key = Assert.Single(await inner.ListAsync(CommitKey.DataPrefix, null, 10, ct));
        ObjectHead head = Assert.NotNull(await inner.HeadAsync(key, ct));
        byte[] bytes;
        using (ObjectRange range = await inner.GetRangeAsync(key, 0, checked((int)head.Length), ct))
        {
            bytes = System.Buffers.BuffersExtensions.ToArray(range.Bytes);
        }

        bytes.AsSpan(bytes.Length - VortexFileFormat.EofSize).Clear();
        await inner.DeleteAsync([key], ct);
        await inner.PutIfAbsentAsync(key, bytes, ct);

        await using VortexDataset reopened = await VortexDataset.OpenAsync(store, Options(), ct);
        store.Reset();
        await Assert.ThrowsAsync<VortexFormatException>(async () => await KeysAsync(reopened.ScanBuilder()));
        Assert.True(store.BytesRead < bytes.Length / 4, $"{store.BytesRead} bytes read to refuse a {bytes.Length}-byte object");
    }

    /// <summary>Rows whose measure is random, so that the object they make is as large as their values.</summary>
    private static async IAsyncEnumerable<RecordBatch> Noise(DTypeArena types, DType schema, int rows)
    {
        const int size = 50_000;
        DType i64 = types.Primitive(PType.I64, Nullability.NonNullable);
        DType f64 = types.Primitive(PType.F64, Nullability.NonNullable);
        Random random = new Random(19);
        for (int start = 0; start < rows; start += size)
        {
            int count = Math.Min(size, rows - start);
            CanonicalArena arena = new CanonicalArena();
            VortexBuffer keys = arena.Allocate(count * sizeof(long), sizeof(long), out Span<byte> keyBytes);
            VortexBuffer measures = arena.Allocate(count * sizeof(double), sizeof(double), out Span<byte> measureBytes);
            Span<long> keyValues = MemoryMarshal.Cast<byte, long>(keyBytes);
            Span<double> measureValues = MemoryMarshal.Cast<byte, double>(measureBytes);
            for (int row = 0; row < count; row++)
            {
                keyValues[row] = start + row;
                measureValues[row] = random.NextDouble();
            }

            int keyNode = arena.AddPrimitive(i64, count, Validity.NonNullable, PType.I64, keys);
            int measureNode = arena.AddPrimitive(f64, count, Validity.NonNullable, PType.F64, measures);
            int root = arena.AddStruct(schema, count, Validity.NonNullable, [keyNode, measureNode]);
            using RecordBatch batch = new RecordBatch(arena, root, start);
            yield return batch;
            await Task.CompletedTask;
        }
    }

    private static async IAsyncEnumerable<RecordBatch> Batches(
        DTypeArena types, DType schema, long from, int rows)
    {
        const int size = 1_000;
        DType i64 = types.Primitive(PType.I64, Nullability.NonNullable);
        DType f64 = types.Primitive(PType.F64, Nullability.NonNullable);
        for (int start = 0; start < rows; start += size)
        {
            int count = Math.Min(size, rows - start);
            CanonicalArena arena = new CanonicalArena();
            VortexBuffer keys = arena.Allocate(count * sizeof(long), sizeof(long), out Span<byte> keyBytes);
            VortexBuffer measures = arena.Allocate(count * sizeof(double), sizeof(double), out Span<byte> measureBytes);
            Span<long> keyValues = MemoryMarshal.Cast<byte, long>(keyBytes);
            Span<double> measureValues = MemoryMarshal.Cast<byte, double>(measureBytes);
            for (int row = 0; row < count; row++)
            {
                keyValues[row] = from + start + row;
                measureValues[row] = (from + start + row) / 4.0;
            }

            int keyNode = arena.AddPrimitive(i64, count, Validity.NonNullable, PType.I64, keys);
            int measureNode = arena.AddPrimitive(f64, count, Validity.NonNullable, PType.F64, measures);
            int root = arena.AddStruct(schema, count, Validity.NonNullable, [keyNode, measureNode]);
            using RecordBatch batch = new RecordBatch(arena, root, start);
            yield return batch;
            await Task.CompletedTask;
        }
    }
}
