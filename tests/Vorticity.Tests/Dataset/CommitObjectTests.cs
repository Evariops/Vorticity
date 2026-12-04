// The commit object of a dataset: header, pages, fragments, table, XXH3-64, and the promise that
// opening it is ONE ranged read.
//
// THE TEAR TEST IS THE POINT OF THIS FILE. A torn or corrupt header must make its version
// unreadable with the reason, and a store cannot tell a truncated object from a short one -- it
// hands back what it has. So the test builds a real commit object and truncates it at EVERY byte,
// requiring a CommitFormatException each time: never a wrong answer, never an index out of range,
// never a silent success. A format whose reader is bounds-checked only where someone thought to
// look fails this test at the byte nobody thought of.
using System;
using System.Collections.Generic;
using System.IO.Hashing;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Dataset;
using Vorticity.IO;
using Vorticity.Serialization.Protobuf;
using Xunit;

namespace Vorticity.Tests.Dataset;

public sealed class CommitObjectTests
{
    private static byte[] Page(byte seed, int length)
    {
        byte[] page = new byte[length];
        for (int i = 0; i < length; i++)
        {
            page[i] = (byte)(seed + (i * 7));
        }

        return page;
    }

    /// <summary>A commit object with two pages, a fragment, an inlined page and a foreign reference.</summary>
    private static (byte[] Bytes, CommitHeader Header, PageReference First, PageReference Second, PageReference Fragment, PageReference Foreign) Build()
    {
        CommitObjectBuilder builder = new CommitObjectBuilder(7);
        PageReference first = builder.AddPage(Page(1, 300));
        PageReference second = builder.AddPage(Page(2, 120));
        PageReference fragment = builder.AddFragment(Page(3, 64));

        // A page an older commit wrote and this one did not change: absolute already, and it must
        // come back exactly as it went in.
        PageReference foreign = new PageReference(3, 4_096, 250, (UInt128)0xDEADBEEF << 64 | 0x1234);

        CommitHeader header = new CommitHeader
        {
            Version = 7,
            Parent = 6,
            Seed = 0x0123_4567_89AB_CDEF,
            Schema = Encoding.UTF8.GetBytes("{struct}"),
            Layout = new DatasetLayout { SortKey = [LayoutValue.Column("tenant"), LayoutValue.Column("stamp")] },
            WritePolicy = new byte[] { 1, 2, 3 },
            Chunker = new ChunkerSettings(64 << 10, 128 << 10, 256 << 10),
            Compaction = new CompactionSettings(4, 128L << 20, 10),
            Retention = new RetentionSettings(16, 86_400),
            CreatedAtUnixMilliseconds = 1_758_000_000_000,
            Levels =
            [
                new CommitLevel(0, 3, first, [new InlinedPage(first, Page(1, 300))]),
                new CommitLevel(1, 900, second),
                new CommitLevel(2, 90_000, foreign),
            ],

            // Where the foreign reference's version keeps its pages, so that reading it is one request.
            Starts = [new PagesStart(3, 18_000), new PagesStart(5, 700)],
            LockedStore = true,
        };

        return (builder.Build(header), header, first, second, fragment, foreign);
    }

    [Fact]
    public void ACommitObjectRoundTrips()
    {
        (byte[] bytes, CommitHeader written, PageReference first, PageReference second, PageReference fragment, PageReference foreign) = Build();
        CommitObject commit = CommitObject.Open(bytes);

        Assert.Equal(written.Version, commit.Header.Version);
        Assert.Equal(written.Parent, commit.Header.Parent);
        Assert.Equal(written.Seed, commit.Header.Seed);
        Assert.Equal(written.Schema.ToArray(), commit.Header.Schema.ToArray());
        Assert.Equal(written.Layout, commit.Header.Layout);
        Assert.Equal(written.WritePolicy.ToArray(), commit.Header.WritePolicy.ToArray());
        Assert.Equal(written.Chunker, commit.Header.Chunker);
        Assert.Equal(written.Compaction, commit.Header.Compaction);
        Assert.Equal(written.Retention, commit.Header.Retention);
        Assert.Equal(written.CreatedAtUnixMilliseconds, commit.Header.CreatedAtUnixMilliseconds);
        Assert.Equal(3, commit.Header.Levels.Count);
        Assert.Equal(bytes.Length, commit.Length);
        Assert.NotNull(commit.Trailer);

        // The references this builder handed out are relative to the pages region, which is what
        // keeps a page's bytes independent of where its object put them.
        PageReference top = commit.Header.Levels[0].Top;
        Assert.Equal(first.Hash, top.Hash);
        Assert.Equal(first.Length, top.Length);
        Assert.Equal(0, top.Offset);
        Assert.Equal(Page(1, 300), commit.Page(bytes, top).ToArray());

        PageReference below = commit.Header.Levels[1].Top;
        Assert.Equal(second.Hash, below.Hash);
        Assert.Equal(300, below.Offset);
        Assert.Equal(Page(2, 120), commit.Page(bytes, below).ToArray());

        // The foreign reference passed through untouched, and where its version's pages start.
        Assert.Equal(foreign, commit.Header.Levels[2].Top);
        Assert.Equal(written.Starts, commit.Header.Starts);
        Assert.True(commit.Header.LockedStore);

        // The inlined page is the header's own copy, and it is the same page.
        InlinedPage inlined = Assert.Single(commit.Header.Levels[0].Inlined);
        Assert.Equal(Page(1, 300), inlined.Bytes.ToArray());
        Assert.Equal(top, inlined.Reference);

        // The table names both pages and the fragment, absolutely.
        Assert.Equal(2, commit.Table.Pages.Count);
        Assert.Equal([top, below], commit.Table.Pages);
        PageReference recorded = Assert.Single(commit.Table.Fragments);
        Assert.Equal(fragment.Hash, recorded.Hash);
        Assert.Equal(300 + 120, recorded.Offset);
        Assert.Equal(Page(3, 64), commit.Page(bytes, recorded).ToArray());
    }

    [Fact]
    public void AStartNoPagesRegionCouldHaveIsRefused()
    {
        foreach (PagesStart wrong in (PagesStart[])[new PagesStart(3, CommitFormat.PreambleBytes - 1), new PagesStart(0, 18_000)])
        {
            CommitHeader header = new CommitHeader { Version = 7, Starts = [wrong] };
            byte[] bytes = new CommitObjectBuilder(7).Build(header);
            Assert.Throws<CommitFormatException>(() => CommitObject.Open(bytes));
        }
    }

    /// <summary>
    /// A header whose level, depth, counts or chunker no writer makes is refused at the open, where it was taken on its word
    /// and sized an array a level and a frame a depth: a level of 64, a depth of 65, entries past a long, a chunker whose
    /// target is under its floor.
    /// </summary>
    [Fact]
    public void AHeaderPastWhatAWriterMakesIsRefused()
    {
        CommitObjectBuilder pages = new CommitObjectBuilder(7);
        PageReference page = pages.AddPage(Page(1, 100));
        foreach (CommitHeader header in (CommitHeader[])
        [
            new CommitHeader { Version = 7, Levels = [new CommitLevel(64, 1, page)] },
            new CommitHeader { Version = 7, Levels = [new CommitLevel(0, 1, page) { Depth = 65 }] },
            new CommitHeader { Version = 7, Levels = [new CommitLevel(0, -1, page)] },
            new CommitHeader { Version = 7, Chunker = new ChunkerSettings(64 << 10, 32 << 10, 256 << 10) },
        ])
        {
            byte[] bytes = new CommitObjectBuilder(7).Build(header);
            Assert.Throws<CommitFormatException>(() => CommitObject.Open(bytes));
        }
    }

    /// <summary>
    /// A page is read whole before its hash is checked: a reference that claims more than any page holds is refused before
    /// the read, where up to 2 GiB was asked of the store.
    /// </summary>
    [Fact]
    public async Task APageReferenceThatClaimsMoreThanAPageHoldsIsRefusedBeforeItIsRead()
    {
        await using MemoryObjectStore store = new MemoryObjectStore();
        PageReference claimed = new PageReference(1, 0, int.MaxValue, 0);
        await Assert.ThrowsAsync<CommitFormatException>(
            async () => await CommitObject.ReadPageAsync(store, "commits/1", claimed, CommitFormat.PreambleBytes, TestContext.Current.CancellationToken));
    }

    /// <summary>
    /// A partition index's directory that declares more objects than its bytes can hold is read as no index, where the
    /// array it sized was allocated first, past what an array holds.
    /// </summary>
    [Fact]
    public void APartitionIndexDeclaringMoreThanItsBytesHoldIsNoIndex()
    {
        byte[] directory = [(byte)PartitionIndex.Version, 0xFF, 0xFF, 0xFF, 0xFF, 0x07, 0, 0, 0];
        Assert.Null(PartitionIndex.Read(directory, System.IO.Hashing.XxHash3.HashToUInt64(directory)));
    }

    [Fact]
    public void AFragmentAddedBeforeAPageIsWhereItsReferenceSays()
    {
        // The order a real indexing commit adds things in: the fragment first, because
        // its reference goes into the leaf entry that a page written after it holds. Every reference
        // handed out is final, whatever follows it.
        CommitObjectBuilder builder = new CommitObjectBuilder(9);
        PageReference fragment = builder.AddFragment(Page(5, 80));
        PageReference page = builder.AddPage(Page(6, 200));
        PageReference later = builder.AddFragment(Page(7, 40));
        byte[] bytes = builder.Build(new CommitHeader
        {
            Version = 9,
            Parent = 8,
            Levels = [new CommitLevel(0, 1, page)],
        });

        CommitObject commit = CommitObject.Open(bytes);
        Assert.Equal((0L, 80L, 280L), (fragment.Offset, page.Offset, later.Offset));
        Assert.Equal(Page(5, 80), commit.Page(bytes, fragment).ToArray());
        Assert.Equal(Page(6, 200), commit.Page(bytes, commit.Header.Levels[0].Top).ToArray());
        Assert.Equal(Page(7, 40), commit.Page(bytes, later).ToArray());
        Assert.Equal([fragment, later], commit.Table.Fragments);
    }

    [Fact]
    public void APageTheBuilderWroteIsFoundByItsReferenceAndNoOtherIs()
    {
        // A walk over the tree a commit is writing reads its pages back from the builder. Each is
        // found by its own reference among pages of every size, empty ones sharing an offset with
        // the page after them and fragments in between; a reference that differs in any field finds
        // nothing.
        Random random = new Random(38);
        CommitObjectBuilder builder = new CommitObjectBuilder(7);
        List<(PageReference Reference, byte[] Bytes)> written = [];
        for (int i = 0; i < 400; i++)
        {
            if (random.Next(4) == 0)
            {
                builder.AddFragment(Page((byte)i, random.Next(0, 50)));
            }

            byte[] page = Page((byte)i, random.Next(4) == 0 ? 0 : random.Next(1, 300));
            written.Add((builder.AddPage(page), page));
        }

        foreach ((PageReference reference, byte[] bytes) in written)
        {
            Assert.True(builder.TryGetPage(reference, out ReadOnlyMemory<byte> found));
            Assert.Equal(bytes, found.ToArray());
            Assert.False(builder.TryGetPage(reference with { Version = 6 }, out _));
            Assert.False(builder.TryGetPage(reference with { Offset = reference.Offset + 1 }, out _));
            Assert.False(builder.TryGetPage(reference with { Length = reference.Length + 1 }, out _));
            Assert.False(builder.TryGetPage(reference with { Hash = reference.Hash + 1 }, out _));
        }

        Assert.Contains(written, page => page.Bytes.Length == 0);
    }

    [Fact]
    public void AnObjectTruncatedAtEveryByteIsRefusedWithAReason()
    {
        (byte[] bytes, _, _, _, _, _) = Build();
        Assert.InRange(bytes.Length, 600, 4_096);

        for (int length = 0; length < bytes.Length; length++)
        {
            byte[] torn = bytes[..length];
            CommitFormatException refused = Assert.Throws<CommitFormatException>(
                () => CommitObject.Open(torn, torn.Length));
            Assert.NotEmpty(refused.Message);
        }

        // And the whole object, one byte longer than it says it is, is refused too: a store that
        // handed back more than the object is as wrong as one that handed back less.
        byte[] grown = [.. bytes, 0];
        Assert.Throws<CommitFormatException>(() => CommitObject.Open(grown, grown.Length));
    }

    [Fact]
    public void AByteChangedInTheHeaderOrTheTableFailsTheChecksum()
    {
        (byte[] bytes, _, _, _, _, _) = Build();
        CommitObject commit = CommitObject.Open(bytes);

        // In the header: every byte of it, one at a time.
        for (int at = CommitFormat.PreambleBytes; at < commit.HeaderEnd; at++)
        {
            byte[] flipped = [.. bytes];
            flipped[at] ^= 0xFF;
            Assert.ThrowsAny<Exception>(() => CommitObject.Open(flipped, flipped.Length));
        }

        // In the table: the checksum covers it as well as the header.
        long tableOffset = commit.Trailer!.Value.TableOffset;
        for (int at = 0; at < commit.Trailer.Value.TableLength; at++)
        {
            byte[] flipped = [.. bytes];
            flipped[(int)tableOffset + at] ^= 0xFF;
            Assert.ThrowsAny<Exception>(() => CommitObject.Open(flipped, flipped.Length));
        }
    }

    [Fact]
    public void AByteChangedInAPageIsCaughtWhenThePageIsRead()
    {
        // NOT at open, and that is the design: the checksum covers the header and the table, and a
        // page is checked against the reference that sent the reader there. Re-hashing every
        // page at open would make opening cost the whole object.
        (byte[] bytes, _, _, _, _, _) = Build();
        CommitObject commit = CommitObject.Open(bytes);
        PageReference top = commit.Header.Levels[0].Top;

        byte[] flipped = [.. bytes];
        flipped[(int)(commit.HeaderEnd + top.Offset) + 17] ^= 0xFF;

        CommitObject reopened = CommitObject.Open(flipped, flipped.Length);
        CommitFormatException refused = Assert.Throws<CommitFormatException>(
            () => reopened.Page(flipped, top).ToArray());
        Assert.Contains("hashes to", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void BytesThatAreNotACommitObjectAreRefused()
    {
        Assert.Throws<CommitFormatException>(() => CommitObject.Open(ReadOnlySpan<byte>.Empty));
        Assert.Throws<CommitFormatException>(() => CommitObject.Open(new byte[64], 64));

        (byte[] bytes, _, _, _, _, _) = Build();
        byte[] wrongFormat = [.. bytes];
        wrongFormat[8] = 9;
        CommitFormatException refused = Assert.Throws<CommitFormatException>(
            () => CommitObject.Open(wrongFormat, wrongFormat.Length));
        Assert.Contains("format", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnObjectOfAnotherFormatIsRefusedWithWhatItIs()
    {
        // A dataset an earlier release wrote is rebuilt from its rows rather than read in part; one a later release wrote,
        // whose header may say what this one would not know to heed, is refused rather than read wrongly.
        (byte[] bytes, CommitHeader header, _, _, _, _) = Build();
        Assert.Equal(CommitFormat.Version, System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(8)));

        byte[] earlier = [.. bytes];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(earlier.AsSpan(8), CommitFormat.Version - 1);
        CommitFormatException old = Assert.Throws<CommitFormatException>(() => CommitObject.Open(earlier, earlier.Length));
        Assert.Contains($"format {CommitFormat.Version - 1} by an earlier release", old.Message, StringComparison.Ordinal);

        byte[] later = [.. bytes];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(later.AsSpan(8), CommitFormat.Version + 1);
        CommitFormatException refused = Assert.Throws<CommitFormatException>(() => CommitObject.Open(later, later.Length));
        Assert.Contains($"format {CommitFormat.Version + 1} by a later release", refused.Message, StringComparison.Ordinal);

        // A header that counts source offsets reads them back whole, in the one format.
        CommitHeader counting = header with { Sources = [new SourceOffset("raw/spans/17", 41_200, 1_700_000_000_000)] };
        byte[] written = new CommitObjectBuilder(counting.Version).Build(counting);
        Assert.Equal(CommitFormat.Version, System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(written.AsSpan(8)));
        Assert.Equal(counting.Sources, CommitObject.Open(written, written.Length).Header.Sources);

        // The fields of retired designs, the periods' among them, are skipped, never read.
        ProtoWriter writer = new ProtoWriter();
        try
        {
            counting.Write(ref writer);
            writer.WriteUInt64(19, 300);
            writer.WriteBytes(21, [8, 3]);
            writer.WriteBytes(22, [8, 1, 16, 2]);
            CommitHeader skipped = CommitHeader.Read(writer.WrittenSpan);
            Assert.Equal(counting.Sources, skipped.Sources);
            Assert.Equal(counting.Layout, skipped.Layout);
        }
        finally
        {
            writer.Dispose();
        }
    }

    /// <summary>
    /// A commit object and an object's entry whose bytes were changed, a few thousand mutations of a fixed seed: each fails
    /// with a format error or reads, its table, its summaries, its last key, its deletions; nothing else comes out.
    /// </summary>
    [Fact]
    public void MutatedCommitsAndEntriesFailCleanlyOrRead()
    {
        byte[] commit = Build().Bytes;
        ObjectSummaries summaries = ObjectSummaries.From(
            [new Vorticity.Scanning.ColumnSummary("k", Vorticity.Expressions.FilterLiteral.From(3L), true, Vorticity.Expressions.FilterLiteral.From(90L), true, true, 0, true)]);
        byte[] entry = new ObjectEntry("data/0001.vortex", 11, 1_000, 5_000_000, 22, [new PageReference(7, 100, 40, 0xFEED)], summaries)
            .WithFooterBytes(300_000)
            .WithDeletions(DeletionVector.Of([4, 5, 6, 7, 8, 40]))
            .ToBytes();
        Random random = new Random(20261124);
        int refused = 0;
        for (int i = 0; i < 3_000; i++)
        {
            bool isCommit = i % 2 == 0;
            byte[] bytes = (byte[])(isCommit ? commit : entry).Clone();
            int at = random.Next(bytes.Length);
            switch (random.Next(3))
            {
                case 0:
                    bytes[at] ^= (byte)(1 << random.Next(8));
                    break;
                case 1:
                    bytes[at] = 0xFF;
                    break;
                default:
                    bytes.AsSpan(at, Math.Min(5, bytes.Length - at)).Fill(0xFF);
                    break;
            }

            try
            {
                if (isCommit)
                {
                    CommitObject opened = CommitObject.Open(bytes);
                    foreach (CommitLevel level in opened.Header.Levels)
                    {
                        _ = level.Top;
                    }
                }
                else
                {
                    ObjectEntry read = ObjectEntry.FromBytes(bytes.AsSpan());
                    _ = read.Summaries;
                    _ = read.Deletions.IsEmpty ? null : read.Deletions;
                    _ = ObjectEntry.SummaryOf(bytes);
                    _ = ObjectEntry.LastKeyOf(bytes);
                }
            }
            catch (Exception expected) when (expected is CommitFormatException or VortexFormatException)
            {
                refused++;
            }
            catch (Exception error)
            {
                Assert.Fail($"mutation {i} of the {(isCommit ? "commit" : "entry")} at byte {at} threw {error.GetType().Name}: {error.Message}\n{error.StackTrace}");
            }
        }

        // Without it, mutations that every reader takes as sound prove nothing of the refusals.
        Assert.True(refused > 0, "no mutation of 3 000 was refused");
    }

    // An entry that records its object's footer length: the same bytes as before up to its summaries, the
    // fields after them, read back whole and read in place, with its deleted rows in line or out of line.
    // Under what an open reads first, nothing is recorded and the entry keeps an earlier format's bytes.
    [Fact]
    public void AnEntryWithAFooterLengthReadsBackAndInPlace()
    {
        ObjectSummaries summaries = ObjectSummaries.From(
            [new Vorticity.Scanning.ColumnSummary("k", Vorticity.Expressions.FilterLiteral.From(3L), true, Vorticity.Expressions.FilterLiteral.From(90L), true, true, 0, true)]);
        PageReference fragment = new PageReference(7, 100, 40, 0xFEED);
        ObjectEntry plain = new ObjectEntry("data/0001.vortex", 11, 1_000, 5_000_000, 22, [fragment], summaries);
        Assert.Same(plain, plain.WithFooterBytes(ObjectEntry.FirstReadBytes));
        Assert.Equal(0, plain.FooterBytes);

        ObjectEntry described = plain.WithFooterBytes(300_000);
        Assert.Equal(300_000, described.FooterBytes);
        byte[] before = plain.ToBytes();
        byte[] after = described.ToBytes();
        Assert.Equal(before, after.AsSpan(0, before.Length).ToArray());

        DeletionVector deleted = DeletionVector.Of([4, 5, 6, 7, 8, 40]);
        foreach (ObjectEntry entry in (ObjectEntry[])[described, described.WithDeletions(deleted), described.WithDeletions(deleted).WithVectorAt(new PageReference(8, 0, 12, 0xBEEF))])
        {
            byte[] bytes = entry.ToBytes();
            ObjectEntry back = ObjectEntry.FromBytes(bytes);
            Assert.Equal(entry, back);
            Assert.Equal(300_000, back.FooterBytes);
            Assert.Equal(bytes, back.ToBytes());
            Assert.Equal(entry.DeletedRows, back.DeletedRows);
            (long bytesOf, long rows, long deletedRows, long fragments, long _, long _) = ObjectEntry.TallyOf(bytes);
            Assert.Equal((entry.Bytes, entry.Rows, entry.DeletedRows, 1L), (bytesOf, rows, deletedRows, fragments));
            Assert.Equal(entry.Summaries.ToBytes(), ObjectEntry.SummaryOf(bytes).ToArray());
            Assert.True(ObjectEntry.NamesAny(bytes, [7]));
            Assert.Equal(entry.VectorAt.Exists, ObjectEntry.NamesAny(bytes, [8]));
        }
    }

    [Fact]
    public void TheBuilderRefusesAHeaderThatCommitsAnotherVersion()
    {
        CommitObjectBuilder builder = new CommitObjectBuilder(4);
        Assert.Throws<CommitFormatException>(() => builder.Build(new CommitHeader { Version = 5 }));
    }

    [Fact]
    public async Task OpeningACommitCostsOneRequest()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        // A reader opens a commit with one ranged read of its first 256 KiB.
        (byte[] bytes, _, _, _, _, _) = Build();
        await using MemoryObjectStore inner = new MemoryObjectStore();
        await using CountingObjectStore store = new CountingObjectStore(inner);
        await store.PutIfAbsentAsync("commit/99999999999999999992.vxc", bytes, ct);
        store.Reset();

        CommitObject commit = await CommitObject.OpenAsync(store, "commit/99999999999999999992.vxc", ct);
        Assert.Equal(7u, commit.Header.Version);
        Assert.Equal(1, store.Requests);
        Assert.Equal(1, store.DependentSteps);

        // A small commit came back whole, so its table and checksum were verified by that one read.
        Assert.NotNull(commit.Trailer);
        Assert.Equal(2, commit.Table.Pages.Count);
    }

    [Fact]
    public async Task ACommitLargerThanTheOpenReadOpensOnItsHeaderAlone()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        // The other shape of the one-read promise: the header is still covered, the table is
        // not, and a page is read by the reference that names it rather than by scanning.
        CommitObjectBuilder builder = new CommitObjectBuilder(11);
        List<PageReference> references = [];
        for (int i = 0; i < 40; i++)
        {
            references.Add(builder.AddPage(Page((byte)i, 16 << 10)));
        }

        byte[] bytes = builder.Build(new CommitHeader
        {
            Version = 11,
            Levels = [new CommitLevel(0, 40, references[^1])],
        });

        Assert.True(bytes.Length > CommitFormat.OpenBytes);

        await using MemoryObjectStore inner = new MemoryObjectStore();
        await using CountingObjectStore store = new CountingObjectStore(inner);
        const string key = "commit/99999999999999999988.vxc";
        await store.PutIfAbsentAsync(key, bytes, ct);
        store.Reset();

        CommitObject commit = await CommitObject.OpenAsync(store, key, ct);
        Assert.Equal(1, store.Requests);
        Assert.Equal(11u, commit.Header.Version);
        Assert.Null(commit.Trailer);
        Assert.Empty(commit.Table.Pages);

        // The last page lies past the open read and is fetched by its reference, checked on arrival.
        PageReference last = commit.Header.Levels[0].Top;
        Assert.True(commit.HeaderEnd + last.Offset > CommitFormat.OpenBytes);
        byte[] page = await CommitObject.ReadPageAsync(store, key, last, commit.HeaderEnd, ct);
        Assert.Equal(Page(39, 16 << 10), page);
        Assert.Equal(2, store.Requests);
    }

    [Fact]
    public async Task APageThatDoesNotHashToItsReferenceIsRefusedOnArrival()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        CommitObjectBuilder builder = new CommitObjectBuilder(3);
        PageReference reference = builder.AddPage(Page(5, 1_024));
        byte[] bytes = builder.Build(new CommitHeader { Version = 3, Levels = [new CommitLevel(0, 1, reference)] });

        await using MemoryObjectStore store = new MemoryObjectStore();
        const string key = "commit/99999999999999999996.vxc";
        CommitObject commit = CommitObject.Open(bytes);
        PageReference absolute = commit.Header.Levels[0].Top;

        byte[] flipped = [.. bytes];
        flipped[(int)(commit.HeaderEnd + absolute.Offset)] ^= 0x01;
        await store.PutIfAbsentAsync(key, flipped, ct);

        await Assert.ThrowsAsync<CommitFormatException>(
            async () => await CommitObject.ReadPageAsync(store, key, absolute, commit.HeaderEnd, ct));
    }

    [Fact]
    public void APageReferenceCarriesTheHashOfItsPage()
    {
        CommitObjectBuilder builder = new CommitObjectBuilder(2);
        byte[] page = Page(9, 77);
        PageReference reference = builder.AddPage(page);
        Assert.Equal(XxHash128.HashToUInt128(page), reference.Hash);
        Assert.Equal(2u, reference.Version);
        Assert.Equal(77, reference.Length);
        Assert.True(reference.Exists);
        Assert.False(PageReference.None.Exists);
    }

    [Fact]
    public void AnEntryReadInPlaceNamesTheVersionsItsDecodedFragmentsName()
    {
        // A repack reads each leaf in place and decodes only the entries that name a version it
        // moves, so the answer read in place is the decoded one, whatever the widths of the varints
        // before the fragments.
        Random random = new Random(36);
        for (int round = 0; round < 500; round++)
        {
            PageReference[] fragments = new PageReference[random.Next(0, 6)];
            for (int i = 0; i < fragments.Length; i++)
            {
                fragments[i] = new PageReference(
                    (ulong)random.Next(1, 9), random.Next(0, 1 << 20), random.Next(1, 4_096), (UInt128)random.NextInt64());
            }

            ObjectEntry entry = new ObjectEntry(
                new string('k', random.Next(1, 300)), (UInt128)random.NextInt64(), random.NextInt64(1L << 40),
                random.NextInt64(1L << 40), (UInt128)random.NextInt64(), fragments);
            HashSet<ulong> versions = [.. Enumerable.Range(0, random.Next(0, 4)).Select(_ => (ulong)random.Next(1, 9))];
            byte[] bytes = entry.ToBytes();
            Assert.Equal(ObjectEntry.FromBytes(bytes).NamesAny(versions), ObjectEntry.NamesAny(bytes, versions));
            Assert.Equal(fragments.Any(fragment => versions.Contains(fragment.Version)), ObjectEntry.NamesAny(bytes, versions));
        }

        // Cut anywhere before the end of its fragments, an entry is refused rather than read short;
        // the summaries after them are not read.
        ObjectEntry held = new ObjectEntry("data/cut.vortex", 1, 10, 100, 2, [new PageReference(3, 0, 64, 4), new PageReference(5, 64, 32, 6)]);
        byte[] whole = held.ToBytes();
        HashSet<ulong> last = [5];
        for (int length = 0; length < whole.Length - 1; length++)
        {
            Assert.Throws<CommitFormatException>(() => ObjectEntry.NamesAny(whole.AsSpan(0, length), last));
        }

        Assert.True(ObjectEntry.NamesAny(whole, last));
    }
}
