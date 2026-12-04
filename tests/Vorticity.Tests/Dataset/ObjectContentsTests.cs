// The table of contents a sealed partition's entry carries: a granule of the object reads in two round trips, and a key of
// its variant column in two, with no open of the object and no footer read.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Arrays;
using Vorticity.Dataset;
using Vorticity.Indexes;
using Xunit;

namespace Vorticity.Tests.Dataset;

public sealed partial class ObjectContentsTests
{
    private static readonly DateTimeOffset Noon = new(2026, 10, 18, 12, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// Two sealed hours of calls on a store that answers in 100 ms, in granules of 256 rows: a granule of one takes two round
    /// trips, its columns' chunk directories then its chunks, and holds the rows a whole open reads.
    /// </summary>
    [Fact]
    public async Task AGranuleReadsInTwoRoundTrips()
    {
        await using MemoryObjectStore inner = new MemoryObjectStore();
        await using RoundStore rounds = new RoundStore(inner);
        await using CountingObjectStore store = new CountingObjectStore(rounds);

        // A session of its own: the default one gates the reads every test in flight makes, which would
        // queue the objects' requests behind others' and count them as dependent.
        await using VortexSession session = VortexSession.Create(static _ => { });
        await using VortexDataset dataset = await VortexDataset.CreateAsync(store, Call.Schema, new DatasetOptions
        {
            Session = session,
            Layout = new DatasetLayout { Partition = LayoutValue.Column(nameof(Call.At)).Truncate(CalendarUnit.Hour), SortKey = [LayoutValue.Column(nameof(Call.At))], Organization = LayoutOrganization.Leveled }, ContentsObjectBytes = 0,

            // The tables of these small objects stay in their entries, which the test reads with no open.
            TableInFileBytes = 0,
            Write = new VortexWriteOptions { Indexes = IndexPolicy.None.WithBudgetPerMille(1_000), BlockRows = GranuleRows },
        }, Ct);
        Random random = new Random(5);
        for (int part = 0; part < 16; part++)
        {
            Call[] rows = [.. Enumerable.Range(0, 400).Select(i => new Call(
                Noon.AddSeconds((part * 400 + i) * 1.25), $"region-{random.Next(3)}", 200 + (random.Next(5) * 100), random.NextInt64(1_000_000)))];
            await using ObjectDraft draft = dataset.StartObject();
            await draft.Writer.WriteAsync<Call>(rows, Ct);
            await dataset.AppendAsync(draft, Ct);
        }

        while (await dataset.CompactAsync(new CompactionOptions { LevelZeroCeiling = 2 }, Ct) is not null)
        {
        }

        List<ObjectEntry> periods = [];
        await foreach (TreeEntry leaf in dataset.AboveLevelZeroAsync(Ct))
        {
            periods.Add(ObjectEntry.FromBytes(leaf.Value.Span));
        }

        Assert.Equal(3, periods.Count);
        Assert.True(periods[0].Rows > 4 * GranuleRows, $"an hour of {periods[0].Rows} rows");

        // A granule: its columns' chunk directories, two reads side by side, then its chunks, one read. The requests are held
        // in those rounds, which a busy machine cannot part or merge.
        store.Reset();
        const int Granule = 3;
        List<RecordBatch> read = await rounds.RoundsAsync(
            async () => (await dataset.ReadBlocksAsync(periods[0], [Granule], GranuleRows, VortexExpr.Parse("Duration >= 0"), null, Ct))!,
            [2, 1],
            Ct);
        try
        {
            Assert.Equal(2, store.DependentSteps);
            List<(DateTimeOffset At, long Duration)> held = [];
            foreach (RecordBatch batch in read)
            {
                Columns<Call> columns = batch.As<Call>();
                DateTimeOffset[] at = new DateTimeOffset[batch.RowCount];
                long[] durations = new long[batch.RowCount];
                columns.Column<DateTimeOffset>(0).CopyTo(at);
                columns.Column<long>(3).CopyTo(durations);
                held.AddRange(at.Zip(durations));
            }

            await using ObjectLease lease = await dataset.RentAsync(periods[0], Ct);
            List<Call> stored = await lease.File.Scan<Call>().ToRecordsAsync(Ct).ToListAsync(Ct);
            Assert.Equal(stored.GetRange(Granule * GranuleRows, GranuleRows).Select(r => (r.At, r.Duration)), held);
        }
        finally
        {
            foreach (RecordBatch batch in read)
            {
                batch.Dispose();
            }
        }
    }

    /// <summary>The rows of a granule of the objects these tests write.</summary>
    private const int GranuleRows = 256;

    /// <summary>
    /// A small object keeps each fact about it once: no zone map over its one zone, whose bounds its entry's summaries
    /// hold, no geometry of chunks that no read takes a part of, and its table of contents in its own file, which the read
    /// that opens it brings whole. Its entry keeps a lean table, its schema by its hash and its rows, and takes the whole
    /// one from the file when it is asked for. An object of several zones, larger than what an open reads of it, keeps its
    /// zone maps, its geometry and its table in its entry.
    /// </summary>
    [Fact]
    public async Task ASmallObjectKeepsEachFactOnceAndALargeOneKeepsItsMaps()
    {
        await using MemoryObjectStore store = new MemoryObjectStore();
        await using VortexSession session = VortexSession.Create(static _ => { });
        await using VortexDataset dataset = await VortexDataset.CreateAsync(store, Call.Schema, new DatasetOptions
        {
            Session = session,
            Layout = new DatasetLayout { SortKey = [LayoutValue.Column(nameof(Call.At))] },
        }, Ct);
        Random random = new Random(11);
        foreach (int count in (int[])[400, 40_000])
        {
            Call[] rows = [.. Enumerable.Range(0, count).Select(i => new Call(Noon.AddSeconds(i), $"region-{random.Next(50)}", random.Next(600), random.NextInt64()))];
            await using ObjectDraft draft = dataset.StartObject();
            await draft.Writer.WriteAsync<Call>(rows, Ct);
            await dataset.AppendAsync(draft, Ct);
        }

        byte[] schema = dataset.Snapshot.Schema.FileSchema;
        List<ObjectEntry> entries = [.. (await dataset.ListObjectsAsync(Ct).ToListAsync(Ct)).Select(held => held.Entry!).OrderBy(entry => entry.Rows)];
        Assert.Equal([400L, 40_000L], entries.Select(entry => entry.Rows));

        ObjectEntry small = entries[0];
        Assert.True(small.Bytes <= VortexOpenOptions.DefaultInitialReadBytes, $"the small object weighs {small.Bytes} bytes");

        // Its entry keeps a lean table: its schema by its hash and its rows, a few dozen bytes, and no region.
        ObjectContents lean = Assert.IsType<ObjectContents>(small.Contents);
        Assert.True(lean.InFile);
        Assert.True(small.TableInFile);
        Assert.Equal(schema, lean.Schema);
        Assert.Equal(400, lean.Rows);
        Assert.Empty(lean.ChunkDirectories);
        Assert.Null(lean.KeyIndex);
        Assert.True(small.TableOfContents.Length < 40, $"the small object's entry keeps a table of {small.TableOfContents.Length} bytes");
        await using (ObjectLease lease = await dataset.RentAsync(small, Ct))
        {
            Assert.DoesNotContain(lease.File.LayoutEncodings, layout => layout.Id == "vortex.zoned");
            Assert.True(lease.File.TryGetMetadataIndex(ObjectContents.MetadataKeyUtf8, out _), "the small object's file holds no table of contents");
        }

        // Its file holds the whole table, which the entry takes when it is asked for: each column's chunk directory, the
        // sparse index of the key, and no geometry of chunks.
        ObjectContents held = Assert.IsType<ObjectContents>(await dataset.ContentsAsync(small, Ct));
        Assert.Same(held, small.Contents);
        Assert.False(held.InFile);
        Assert.True(small.TableInFile);
        Assert.Equal(schema, held.Schema);
        Assert.Equal(400, held.Rows);
        Assert.Equal(dataset.Snapshot.Schema.DType.FieldCount, held.ChunkDirectories.Count);
        Assert.NotNull(held.KeyIndex);
        Assert.Empty(held.Marks);

        ObjectEntry large = entries[1];
        Assert.True(large.Bytes > VortexOpenOptions.DefaultInitialReadBytes, $"the large object weighs {large.Bytes} bytes");
        ObjectContents whole = Assert.IsType<ObjectContents>(large.Contents);
        Assert.False(whole.InFile);
        Assert.False(large.TableInFile);
        Assert.NotEmpty(whole.Marks);
        Assert.True(large.TableOfContents.Span.IndexOf(schema) >= 0, "the large object's table names its schema by its hash");
        await using (ObjectLease lease = await dataset.RentAsync(large, Ct))
        {
            Assert.Contains(lease.File.LayoutEncodings, layout => layout.Id == "vortex.zoned");
            Assert.False(lease.File.TryGetMetadataIndex(ObjectContents.MetadataKeyUtf8, out _), "the large object's file holds its table of contents");
        }

        // What an entry weighs, which every leaf a commit rewrites carries: a few dozen bytes of table for the small object,
        // where the large one's takes kilobytes.
        Assert.True(
            small.TableOfContents.Length * 20 < large.TableOfContents.Length,
            $"a table of {small.TableOfContents.Length} bytes for the small object, {large.TableOfContents.Length} for the large one");

        Assert.Equal(40_400, await dataset.Scan<Call>().CountAsync(Ct));
    }

    /// <summary>
    /// A read of a small object's regions goes through its open, which brings it whole. Asked for its table, a cold handle
    /// opens the object in one request, its bytes, and its entry takes the table its file holds. The sparse index that
    /// table names is then read with no request, the object still open.
    /// </summary>
    [Fact]
    public async Task ARegionOfASmallObjectIsReadThroughItsOpen()
    {
        await using MemoryObjectStore inner = new MemoryObjectStore();
        await using CountingObjectStore store = new CountingObjectStore(inner);
        DatasetOptions options = new DatasetOptions { Layout = new DatasetLayout { SortKey = [LayoutValue.Column(nameof(Call.At))] } };
        await using (VortexDataset writer = await VortexDataset.CreateAsync(store, Call.Schema, options, Ct))
        {
            Random random = new Random(17);
            Call[] rows = [.. Enumerable.Range(0, 400).Select(i => new Call(Noon.AddSeconds(i), $"region-{random.Next(50)}", random.Next(600), random.NextInt64()))];
            await using ObjectDraft draft = writer.StartObject();
            await draft.Writer.WriteAsync<Call>(rows, Ct);
            await writer.AppendAsync(draft, Ct);
        }

        await using VortexDataset dataset = await VortexDataset.OpenAsync(store, new DatasetOptions(), Ct);
        ObjectEntry entry = Assert.Single(await dataset.ListObjectsAsync(Ct).ToListAsync(Ct)).Entry!;
        Assert.True(entry.TableInFile);
        Assert.Null(entry.Contents!.KeyIndex);

        store.Reset();
        ObjectContents contents = Assert.IsType<ObjectContents>(await dataset.ContentsAsync(entry, Ct));
        Assert.Equal(1, store.Requests);
        Assert.Equal(entry.Bytes, store.BytesRead);
        Assert.NotNull(contents.KeyIndex);

        store.Reset();
        using GranuleKeys? keys = await dataset.KeyIndexAsync(entry, contents, Ct);
        Assert.NotNull(keys);
        Assert.Equal(400, keys.Rows);
        Assert.Equal(0, store.Requests);
    }

    /// <summary>
    /// A table that names its schema by its hash reads as the table that holds it, sixteen bytes in place of the schema's
    /// own, once a handle read a version of that schema: the schema an object's table holds is its dataset's, byte for
    /// byte. A table whose hash names a schema the process never met reads as no table, as it does to a reader that
    /// predates the hash.
    /// </summary>
    [Fact]
    public async Task ATableThatNamesItsSchemaByItsHashReadsAsTheOneThatHoldsIt()
    {
        await using MemoryObjectStore store = new MemoryObjectStore();
        await using VortexSession session = VortexSession.Create(static _ => { });
        await using VortexDataset dataset = await VortexDataset.CreateAsync(store, Call.Schema, new DatasetOptions
        {
            Session = session,
            Layout = new DatasetLayout { SortKey = [LayoutValue.Column(nameof(Call.At))] },
        }, Ct);
        Call[] rows = [.. Enumerable.Range(0, 400).Select(i => new Call(Noon.AddSeconds(i), $"region-{i % 3}", 200 + (i % 5 * 100), i * 7L))];
        await using (ObjectDraft draft = dataset.StartObject())
        {
            await draft.Writer.WriteAsync<Call>(rows, Ct);
            await dataset.AppendAsync(draft, Ct);
        }

        ObjectContents contents = Assert.IsType<ObjectContents>(Assert.Single(await dataset.ListObjectsAsync(Ct).ToListAsync(Ct)).Entry!.Contents);
        Assert.Equal(dataset.Snapshot.Schema.FileSchema, contents.Schema);

        byte[] whole = contents.ToBytes();
        byte[] named = contents.ToBytes(schemaByHash: true);
        Assert.True(named.Length <= whole.Length - contents.Schema.Length + 20, $"{named.Length} bytes named, {whole.Length} whole, a schema of {contents.Schema.Length}");
        ObjectContents read = Assert.IsType<ObjectContents>(ObjectContents.From(named));
        Assert.Equal(contents.Schema, read.Schema);
        Assert.Equal(whole, read.ToBytes());

        // The same table under a hash that names nothing.
        byte[] hash = new byte[16];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt128LittleEndian(hash, SchemaInterns.HashOf(contents.Schema));
        int at = named.AsSpan().IndexOf(hash);
        Assert.True(at >= 0, "the table does not hold its schema's hash");
        named[at] ^= 0xFF;
        Assert.Null(ObjectContents.From(named));
    }

    /// <summary>
    /// A hash two different schemas are interned under names neither from then on, whichever came first, where the first
    /// kept answered for both: a table that names it reads as no table, and its object is opened. The same bytes interned
    /// again are no collision. The hash is drawn at random, no schema's.
    /// </summary>
    [Fact]
    public void AHashTwoSchemasAreInternedUnderNamesNeither()
    {
        UInt128 hash = new UInt128((ulong)Random.Shared.NextInt64(), (ulong)Random.Shared.NextInt64());
        byte[] first = [1, 2, 3, 4];
        SchemaInterns.Intern(hash, first);
        SchemaInterns.Intern(hash, [1, 2, 3, 4]);
        Assert.Same(first, SchemaInterns.Find(hash));

        SchemaInterns.Intern(hash, [5, 6, 7, 8]);
        Assert.Null(SchemaInterns.Find(hash));
        SchemaInterns.Intern(hash, first);
        Assert.Null(SchemaInterns.Find(hash));
    }

    /// <summary>
    /// An hour of calls whose attributes hold a route, and on about one row in a hundred a rare key: a question on that key
    /// reads, cold, the path directory beside the column's chunk directory, then the slices that may hold the key, two round
    /// trips, and warm none at all, whether the session keeps the declared regions in a synopsis cache as well or not; it
    /// finds every row that holds the key.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APathReadsInTwoRoundTripsColdAndNoneWarm(bool synopsisCache)
    {
        string directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "vorticity-path-cache-" + Guid.NewGuid().ToString("N"));
        try
        {
            await PathReadsAsync(directory, synopsisCache);
        }
        finally
        {
            if (System.IO.Directory.Exists(directory))
            {
                System.IO.Directory.Delete(directory, recursive: true);
            }
        }
    }

    private static async Task PathReadsAsync(string directory, bool synopsisCache)
    {
        await using MemoryObjectStore inner = new MemoryObjectStore();
        await using RoundStore rounds = new RoundStore(inner);
        await using CountingObjectStore store = new CountingObjectStore(rounds);

        // A session of its own, with a cache that keeps what a read fetched for the next.
        await using VortexSession session = VortexSession.Create(options =>
        {
            options.SegmentCache = new SegmentCache(64 << 20);
            options.SynopsisCache = synopsisCache ? new SynopsisCache(directory, 64 << 20) : null;
        });
        await using VortexDataset dataset = await VortexDataset.CreateAsync(store, Tagged.Schema, new DatasetOptions
        {
            Session = session,
            Layout = new DatasetLayout { Partition = LayoutValue.Column(nameof(Tagged.At)).Truncate(CalendarUnit.Hour), SortKey = [LayoutValue.Column(nameof(Tagged.At))], Organization = LayoutOrganization.Leveled }, ContentsObjectBytes = 0,

            // The tables of these small objects stay in their entries, which the test reads with no open.
            TableInFileBytes = 0,
        }, Ct);
        Random random = new Random(3);
        for (int part = 0; part < 16; part++)
        {
            Tagged[] rows = [.. Enumerable.Range(0, 400).Select(i =>
            {
                List<(string, Variant)> fields = [("route", Variant.From($"/r/{random.Next(9)}"))];
                if (random.Next(97) == 0)
                {
                    fields.Add(("rare", Variant.From($"v{random.Next(3)}")));
                }

                return new Tagged(Noon.AddSeconds((part * 400 + i) * 1.25), Variant.Object([.. fields]));
            })];
            await using ObjectDraft draft = dataset.StartObject();
            await draft.Writer.WriteAsync<Tagged>(rows, Ct);
            await dataset.AppendAsync(draft, Ct);
        }

        while (await dataset.CompactAsync(new CompactionOptions { LevelZeroCeiling = 2 }, Ct) is not null)
        {
        }

        ObjectEntry hour = default!;
        await foreach (TreeEntry leaf in dataset.AboveLevelZeroAsync(Ct))
        {
            hour = ObjectEntry.FromBytes(leaf.Value.Span);
            break;
        }

        int field = Call.Schema.Count;
        await using (ObjectLease lease = await dataset.RentAsync(hour, Ct))
        {
            field = lease.File.DType.IndexOfField(nameof(Tagged.Attributes));
            List<Tagged> stored = await lease.File.Scan<Tagged>().ToRecordsAsync(Ct).ToListAsync(Ct);
            long expected = stored.Count(r => r.Attributes.Has("rare"));
            Assert.True(expected > 0);

            // Cold: the directories, three requests sent together, then the slices, one. The requests are held in rounds, each
            // let go once all of it is in: a round is a round trip, however late a busy thread sends a request of it, where a
            // latency of 20 ms counted a third step under the load of the whole suite.
            store.Reset();
            List<RecordBatch> cold = (await rounds.RoundsAsync(() => dataset.ReadPathAsync(hour, field, "rare", Ct).AsTask(), [3, 1], Ct))!;
            Assert.Equal(expected, Held(cold, "rare"));

            // Warm: the session's cache holds every region.
            store.Reset();
            List<RecordBatch> warm = (await rounds.RoundsAsync(() => dataset.ReadPathAsync(hour, field, "rare", Ct).AsTask(), [], Ct))!;
            Assert.Equal(0, store.Requests);
            Assert.Equal(expected, Held(warm, "rare"));
        }
    }

    /// <summary>The rows of <paramref name="batches"/>, each holding its variant column alone, whose object holds <paramref name="key"/> as a text.</summary>
    private static long Held(List<RecordBatch> batches, string key)
    {
        long held = 0;
        foreach (RecordBatch batch in batches)
        {
            using (batch)
            {
                CanonicalArena arena = batch.Arena;
                int column = arena.GetNode(batch.RootIndex).GetFieldIndex(0);
                CanonicalNode metadata = arena.GetNode(Vorticity.Writing.ArrayBlobWriter.Materialize(arena, arena.GetNode(column).GetFieldIndex(0)));
                int value = Vorticity.Writing.ArrayBlobWriter.Materialize(arena, arena.GetNode(column).GetFieldIndex(1));
                for (int row = 0; row < batch.RowCount; row++)
                {
                    if (ArenaWords.IsValid(arena, column, row) && ArenaWords.IsValid(arena, value, row)
                        && Variant.FromBytes(Vorticity.Compute.LiteralReader.ViewAt(metadata, row), Vorticity.Compute.LiteralReader.ViewAt(arena.GetNode(value), row))
                            is { Kind: VariantKind.Object } document
                        && document[key] is { } text
                        && Vorticity.Types.Variants.VariantClasses.Of(text.Kind) == Vorticity.Types.Variants.VariantClass.String)
                    {
                        held++;
                    }
                }
            }
        }

        return held;
    }

    /// <summary>
    /// A table of contents reads back as it was written, an entry carries it through its bytes, and contents of the version
    /// that held the synopsis tables are no contents.
    /// </summary>
    [Fact]
    public void TheContentsAndTheEntryRoundTrip()
    {
        ObjectContents contents = new ObjectContents(
            Vorticity.Types.Serialization.DTypeFlatBuffers.Serialize(Vorticity.VortexTypes.ToDType(Call.Schema, new Vorticity.Types.DTypeArena())),
            ["vortex.primitive", "vortex.runend"],
            15,
            [new IndexSegment(100, 20, 0, 7), new IndexSegment(120, 30, 0, 8)],
            [(2, new IndexSegment(150, 40, 0, 9))]);
        ObjectContents back = ObjectContents.From(contents.ToBytes())!;
        Assert.Equal(contents.Schema, back.Schema);
        Assert.Equal(contents.Encodings, back.Encodings);
        Assert.Equal(contents.Rows, back.Rows);
        Assert.Equal(contents.ChunkDirectories, back.ChunkDirectories);
        Assert.Equal(contents.PathDirectories, back.PathDirectories);
        Assert.Null(ObjectContents.From([1, 2, 3]));

        // The first version's contents, the same fields behind version 1, are none this library reads.
        byte[] first = contents.ToBytes();
        Assert.Equal(0x08, first[0]);
        Assert.Equal(2, first[1]);
        first[1] = 1;
        Assert.Null(ObjectContents.From(first));

        ObjectEntry entry = new ObjectEntry("data/a.vortex", 7, 15, 9_000, 11, (ObjectSummaries?)null).WithFooterBytes(80_000).WithTableOfContents(contents.ToBytes());
        ObjectEntry read = ObjectEntry.FromBytes(entry.ToBytes());
        Assert.Equal(entry, read);
        Assert.Equal(80_000, read.FooterBytes);
        Assert.Equal(contents.ToBytes(), read.TableOfContents.ToArray());
        Assert.Equal(read.TableOfContents.ToArray(), read.WithMarkedAt(1_000).TableOfContents.ToArray());
    }

    [VortexRecord]
    public partial record struct Call(DateTimeOffset At, string Region, int Status, long Duration);

    [VortexRecord]
    public partial record struct Tagged(DateTimeOffset At, Variant Attributes);
}
