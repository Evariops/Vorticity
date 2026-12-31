using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Buffers;
using Vorticity.IO;
using Xunit;
using static Vorticity.Tests.IO.IoTestData;

namespace Vorticity.Tests.IO;

/// <summary>
/// The segments a session keeps across scans: what the cache counts is what it holds, so a segment
/// read as a view of a larger block is kept in a block of its own.
/// </summary>
public sealed class SegmentCacheTests
{
    [Fact]
    public async Task ASegmentReadAsAViewOfARunIsKeptInABlockOfItsOwn()
    {
        byte[] content = Pattern(40_000);
        using TempFile file = new TempFile(content);
        SegmentCache cache = new SegmentCache(1 << 20);
        await using VortexSession session = VortexSession.Create(options => options.SegmentCache = cache);
        FileSegmentSource source = new FileSegmentSource(file.Path_);
        ISegmentReader reader = SessionReader.Wrap(source, session);
        try
        {
            using SegmentRequestSet set = new SegmentRequestSet();
            for (int i = 0; i < 4; i++)
            {
                set.Add(Spec((ulong)(i * 1_024), 1_000));
            }

            await reader.ReadManyAsync(set, CancellationToken.None);

            // One run, read once and published as views of its block.
            Assert.Same(set.GetOwner(0), set.GetOwner(3));
            Assert.True(set.GetOwner(1).Buffer.Length > 1_000);

            Assert.True(cache.TryGet(source, 1_024, 1_000, out SegmentOwner kept, out VortexBuffer view));
            try
            {
                Assert.Equal(1_000, kept.Buffer.Length);
                Assert.True(view.Span.SequenceEqual(content.AsSpan(1_024, 1_000)));
            }
            finally
            {
                kept.Release();
            }

            Assert.Equal(4_000, cache.HeldBytes);
        }
        finally
        {
            await reader.DisposeAsync();
        }
    }

    /// <summary>
    /// A small segment read into a slab of the work's is kept on another, of what is kept alone: the work's goes once its blocks
    /// do. A large one stays where it was read.
    /// </summary>
    [Theory]
    [InlineData(1_000, true)]
    [InlineData(SegmentCache.MostCopied, true)]
    [InlineData(SegmentCache.MostCopied + 1, false)]
    public void ASmallSegmentKeptHoldsNoSlabOfTheWorks(int length, bool moves)
    {
        SegmentCache cache = new SegmentCache(64L << 20);
        object source = new object();
        byte[] content = Pattern(length);
        BlockOwner segment = MemoryAccount.Kept.Rent(length, VortexLimits.MaxAlignment);
        content.CopyTo(segment.WritableSpan);
        Slabs.Slab? slab = segment.Slab;
        nuint read = AddressOf(segment.Buffer);
        cache.Add(source, 0, segment, segment.Buffer);
        segment.Release();

        Assert.True(cache.TryGet(source, 0, length, out SegmentOwner kept, out VortexBuffer view));
        Assert.True(view.Span.SequenceEqual(content));

        // A block of an array of its own, where the heap had no room for a slab, holds nothing else.
        Assert.Equal(moves && slab is not null, AddressOf(view) != read);
        Assert.True(slab is not { Lasts: true }, "The work's block was cut from a slab of what is kept.");
        kept.Release();
        cache.Clear();
    }

    /// <summary>
    /// The segments the synopsis cache serves from files it maps are held by reference up to a number, the others left to
    /// that cache, which serves them again without the store; those read from the store are held as any. A mapped one no scan
    /// read since the timer's turn before goes at the next, below the floor, and its mapping with it once the disk's cache
    /// closed.
    /// </summary>
    [Fact]
    public async Task SegmentsServedByMappedFilesAreHeldUpToANumber()
    {
        byte[] content = Pattern(40_000);
        string directory = Path.Combine(Path.GetTempPath(), $"vorticity-mapped-segments-{Guid.NewGuid():N}");
        try
        {
            SegmentCache cache = new SegmentCache(1 << 20) { MostMapped = 3 };
            await using VortexSession session = VortexSession.Create(options => options.SegmentCache = cache);
            await using (SynopsisCache first = new SynopsisCache(directory, 1 << 20, 1 << 20))
            {
                await using ISegmentReader reader = Reader(first, new File.TestSegmentSource(content), session);
                await ReadAsync(reader, content);
                Assert.Equal((4_000, 0), (cache.HeldBytes, cache.Mapped));
            }

            // Closed, the reader took its segments out of the session's cache; opened again, the disk serves them mapped.
            Assert.Equal(0, cache.HeldBytes);
            List<SegmentOwner> mappings;
            File.TestSegmentSource store = new File.TestSegmentSource(content) { Ranges = [] };
            ISegmentReader again;
            await using (SynopsisCache reopened = new SynopsisCache(directory, 1 << 20, 1 << 20))
            {
                again = Reader(reopened, store, session);
                mappings = await ReadAsync(again, content);
                Assert.All(mappings, static owner => Assert.IsType<MappedFileOwner>(owner));
                Assert.Equal((3_000, 3), (cache.HeldBytes, cache.Mapped));
                long hits = cache.Hits;
                await ReadAsync(again, content);
                Assert.Equal((hits + 3, 3), (cache.Hits, cache.Mapped));
                Assert.Empty(store.Ranges);
            }

            Assert.Equal(3, mappings.Count(static owner => owner.RefCount > 0));
            IHeldMemory held = cache;
            held.LetGoUnused(collection: false);
            Assert.Equal(3, cache.Mapped);
            held.LetGoUnused(collection: false);
            Assert.Equal((0, 0), (cache.HeldBytes, cache.Mapped));
            Assert.All(mappings, static owner => Assert.Equal(0, owner.RefCount));
            await again.DisposeAsync();
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }

        static ISegmentReader Reader(SynopsisCache disk, ISegmentReader store, VortexSession session) =>
            SessionReader.Wrap(SynopsisCacheReader.Over(store, disk, new UInt128(7, 11), contents: null), session);

        static async Task<List<SegmentOwner>> ReadAsync(ISegmentReader reader, byte[] content)
        {
            using SegmentRequestSet set = new SegmentRequestSet();
            for (int i = 0; i < 4; i++)
            {
                set.Add(Spec((ulong)(i * 1_024), 1_000));
            }

            await reader.ReadManyAsync(set, CancellationToken.None);
            List<SegmentOwner> owners = [];
            for (int i = 0; i < 4; i++)
            {
                Assert.True(set.GetBuffer(i).Span.SequenceEqual(content.AsSpan(i * 1_024, 1_000)));
                owners.Add(set.GetOwner(i));
            }

            return owners;
        }
    }

    /// <summary>
    /// A set whose every segment the cache holds reads nothing and waits for no read in flight: completed where it is
    /// asked, with every permit of the session's reads taken by others and its source untouched.
    /// </summary>
    [Fact]
    public async Task ASetTheCacheServesWholeTakesNoPermitAndReadsNothing()
    {
        byte[] content = Pattern(40_000);
        using TempFile file = new TempFile(content);
        SegmentCache cache = new SegmentCache(1 << 20);
        await using VortexSession session = VortexSession.Create(options =>
        {
            options.SegmentCache = cache;
            options.MaxConcurrentReads = 1;
        });
        CountingSegmentSource source = new CountingSegmentSource(new FileSegmentSource(file.Path_));
        ISegmentReader reader = SessionReader.Wrap(source, session);
        try
        {
            using (SegmentRequestSet first = new SegmentRequestSet())
            {
                for (int i = 0; i < 3; i++)
                {
                    first.Add(Spec((ulong)(i * 8_192), 1_000));
                }

                await reader.ReadManyAsync(first, CancellationToken.None);
            }

            long requests = source.Requests;
            await session.ReadGate.WaitAsync(TestContext.Current.CancellationToken);
            try
            {
                using SegmentRequestSet again = new SegmentRequestSet();
                for (int i = 0; i < 3; i++)
                {
                    again.Add(Spec((ulong)(i * 8_192), 1_000));
                }

                ValueTask read = reader.ReadManyAsync(again, CancellationToken.None);
                Assert.True(read.IsCompletedSuccessfully);
                await read;
                Assert.True(again.IsPopulated);
                Assert.Equal(requests, source.Requests);
                Assert.True(again.GetBuffer(2).Span.SequenceEqual(content.AsSpan(16_384, 1_000)));
            }
            finally
            {
                session.ReadGate.Release();
            }
        }
        finally
        {
            await reader.DisposeAsync();
        }
    }

    [Fact]
    public async Task ASlotFilledBeforeTheReadIsNotKept()
    {
        // Filled from memory the caller already holds, a segment its scan kept or the tail its file
        // read: the session did not read it, and keeping it would hold its bytes twice.
        byte[] content = Pattern(40_000);
        using TempFile file = new TempFile(content);
        SegmentCache cache = new SegmentCache(1 << 20);
        await using VortexSession session = VortexSession.Create(options => options.SegmentCache = cache);
        FileSegmentSource source = new FileSegmentSource(file.Path_);
        ISegmentReader reader = SessionReader.Wrap(source, session);
        try
        {
            using SegmentRequestSet set = new SegmentRequestSet();
            int held = set.Add(Spec(0, 1_000));
            set.Add(Spec(8_192, 1_000));
            using (SegmentOwner owner = BlockOwner.CopyOf(content.AsSpan(0, 1_000), 64))
            {
                set.SetSharedResult(held, owner, owner.Buffer);
            }

            await reader.ReadManyAsync(set, CancellationToken.None);

            Assert.False(cache.TryGet(source, 0, 1_000, out _, out _));
            Assert.Equal(1_000, cache.HeldBytes);
        }
        finally
        {
            await reader.DisposeAsync();
        }
    }

    [Fact]
    public async Task ALargeSegmentThatIsAllItsBlockHoldsIsKeptWithoutACopy()
    {
        const int Length = SegmentCache.MostCopied + 1_000;
        byte[] content = Pattern(Length + 4_096);
        using TempFile file = new TempFile(content);
        SegmentCache cache = new SegmentCache(4 << 20);
        await using VortexSession session = VortexSession.Create(options => options.SegmentCache = cache);
        FileSegmentSource source = new FileSegmentSource(file.Path_);
        ISegmentReader reader = SessionReader.Wrap(source, session);
        try
        {
            using SegmentOwner read = await reader.ReadAsync(Spec(2_048, Length), CancellationToken.None);
            Assert.True(cache.TryGet(source, 2_048, Length, out SegmentOwner kept, out VortexBuffer view));
            try
            {
                // The read's own bytes, under the handle the cache made for the entry: no copy of them.
                Assert.True(System.Runtime.CompilerServices.Unsafe.AreSame(
                    ref System.Runtime.InteropServices.MemoryMarshal.GetReference(view.Span),
                    ref System.Runtime.InteropServices.MemoryMarshal.GetReference(read.Buffer.Span)));
                Assert.True(view.Span.SequenceEqual(content.AsSpan(2_048, Length)));
            }
            finally
            {
                kept.Release();
            }
        }
        finally
        {
            await reader.DisposeAsync();
        }
    }

    [Fact]
    public async Task ASessionGivenNoCacheKeepsItsSegmentsInTheProcesssUntilItsFileCloses()
    {
        byte[] content = Pattern(40_000);
        using TempFile file = new TempFile(content);
        await using VortexSession session = VortexSession.Create(_ => { });
        FileSegmentSource source = new FileSegmentSource(file.Path_);
        ISegmentReader reader = SessionReader.Wrap(source, session);
        try
        {
            using SegmentOwner read = await reader.ReadAsync(Spec(2_048, 1_000), CancellationToken.None);
            Assert.True(SegmentCache.Shared.TryGet(source, 2_048, 1_000, out SegmentOwner kept, out VortexBuffer view));
            try
            {
                Assert.True(view.Span.SequenceEqual(content.AsSpan(2_048, 1_000)));
            }
            finally
            {
                kept.Release();
            }
        }
        finally
        {
            await reader.DisposeAsync();
        }

        Assert.False(SegmentCache.Shared.TryGet(source, 2_048, 1_000, out _, out _));
    }

    [Fact]
    public async Task ASessionThatHoldsKeysOrGivesACacheOfNoBytesKeepsNothing()
    {
        // A session with a keyring would leave the plaintext of its sealed files to every session of the process.
        using VortexKeyring keyring = Sealing.SealedObjects.Keyring();
        byte[] content = Pattern(40_000);
        using TempFile file = new TempFile(content);
        foreach (Action<VortexSessionOptions> configure in (Action<VortexSessionOptions>[])[o => o.Keyring = keyring, o => o.SegmentCache = new SegmentCache(0)])
        {
            await using VortexSession session = VortexSession.Create(configure);
            Assert.Null(session.Options.ReadCache);
            FileSegmentSource source = new FileSegmentSource(file.Path_);
            ISegmentReader reader = SessionReader.Wrap(source, session);
            try
            {
                using SegmentOwner read = await reader.ReadAsync(Spec(2_048, 1_000), CancellationToken.None);
                Assert.False(SegmentCache.Shared.TryGet(source, 2_048, 1_000, out _, out _));
            }
            finally
            {
                await reader.DisposeAsync();
            }
        }
    }

    [Fact]
    public void KeptSegmentsLeaveInTheirClockOrderAndWithTheirFile()
    {
        // Keeps, lookups and file closes drawn at random, against a model of what the cache must
        // hold: past the budget the oldest kept leaves first unless a lookup used it since an
        // eviction last passed it, which then passes it over once and makes it the newest
        // (a clock, or second chance); keeping it again changes nothing; and a file that closes
        // takes its segments and no other.
        Random random = new Random(42);
        object[] files = [new object(), new object(), new object(), new object(), new object(), new object()];
        const long capacity = 64 * 40;
        SegmentCache cache = new SegmentCache(capacity);
        List<(object File, long Offset, bool Used)> model = [];
        for (int step = 0; step < 5_000; step++)
        {
            object file = files[random.Next(files.Length)];
            long offset = random.Next(30) * 64L;
            int what = random.Next(10);
            int at = model.FindIndex(entry => ReferenceEquals(entry.File, file) && entry.Offset == offset);
            if (what < 5)
            {
                BlockOwner owner = MemoryAccount.Pool.Rent(TestAccount.Shared, 64, 64);
                cache.Add(file, offset, owner, owner.Buffer);
                owner.Release();
                if (at < 0)
                {
                    while ((model.Count + 1) * 64L > capacity)
                    {
                        (object File, long Offset, bool Used) oldest = model[^1];
                        model.RemoveAt(model.Count - 1);
                        if (oldest.Used)
                        {
                            model.Insert(0, oldest with { Used = false });
                        }
                    }

                    model.Insert(0, (file, offset, false));
                }
            }
            else if (what < 9)
            {
                bool found = cache.TryGet(file, offset, 64, out SegmentOwner kept, out _);
                Assert.Equal(at >= 0, found);
                if (found)
                {
                    kept.Release();
                    model[at] = model[at] with { Used = true };
                }
            }
            else
            {
                cache.Evict(file);
                model.RemoveAll(entry => ReferenceEquals(entry.File, file));
            }

            Assert.Equal(model.Count * 64L, cache.HeldBytes);
        }

        // Each segment the model holds is there.
        Assert.NotEmpty(model);
        foreach ((object file, long offset, _) in model)
        {
            Assert.True(cache.TryGet(file, offset, 64, out SegmentOwner kept, out _));
            kept.Release();
        }

        cache.Clear();
        Assert.Equal(0, cache.HeldBytes);
        Assert.False(cache.TryGet(model[0].File, model[0].Offset, 64, out _, out _));
    }
}
