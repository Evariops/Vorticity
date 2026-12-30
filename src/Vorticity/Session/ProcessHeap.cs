using System;
using System.Threading;
using Vorticity.Buffers;
using Vorticity.Execution;

namespace Vorticity;

/// <summary>
/// The process's heap as its budget reads it: what it holds past the memory of the work and the blocks the pools keep, which
/// are the work's to take again. Read whole from the collector once a full collection is done, and carried from there by two
/// counts that move at an allocation and at a letting go alone.
/// </summary>
/// <remarks>
/// <para>
/// A block lent, given back and lent again moves nothing here: the heap holds it all the while. Counted as let go each time it
/// came back to the pool, and as the pool's again at the next lending, the blocks of a question asked twelve times over came
/// to 6 GB of garbage in a heap of 1.2: the budget left its questions a tenth of the process's memory, and each took the way
/// it keeps for want of room.
/// </para>
/// <para>
/// What the pools keep is no part of the rest either. A reservation it covers takes it as it is, and one it does not has the
/// pools let go of as much before they allocate (<see cref="QueryMemoryBudget.MakeWay"/>): counted as taken, half the memory
/// of a process was lost to the questions once the pools had grown to the other half.
/// </para>
/// <para>
/// What the slabs hold free is, though the pool counts it as kept: a slab goes whole or not at all, and one piece of it in
/// use holds it all. Counted as room, 88 MiB free in two slabs that 7 MiB of blocks held were lent to the tables of eight
/// questions under a heap held to 512 MiB, and the heap refused them.
/// </para>
/// </remarks>
internal sealed class ProcessHeap
{
    // What the library allocated in the heap since the process started, and what of it went to the collector.
    private static long s_allocated;
    private static long s_letGo;

    // The two counts as the last collection of any generation found them, and as the last full one and the one before did:
    // noted by the first of the two to move after it, nothing having moved in between.
    private static readonly Lock s_noteGate = new Lock();
    private static Note s_any = Note.None;
    private static Note s_anyBefore = Note.None;
    private static Note s_full = Note.None;
    private static Note s_fullBefore = Note.None;

    // Taken by every writer of the last reading.
    private readonly Lock _gate = new Lock();
    private Reading _last = new Reading(-1, -1, -1, -1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
    private long _measured;

    /// <summary>The bytes the work measures now, its blocks' for nearly all of them.</summary>
    internal long Measured => Atomic.Read(ref _measured);

    // What the threads that make way for a new block are about to allocate (QueryMemoryBudget.MakeWay).
    private static long s_coming;

    /// <summary>
    /// The bytes of the blocks about to be allocated: each thread's told to the others before it looks at what the heap has
    /// left. Looked at first and told once allocated, twenty-eight lanes that grew their tables at once each found the same
    /// room, and took the heap 83 MiB past the 672 it was to hold.
    /// </summary>
    internal static long Coming => Atomic.Read(ref s_coming);

    /// <summary><paramref name="bytes"/> more are about to be allocated, or as many less, allocated or not after all.</summary>
    internal static void Announce(long bytes) => Atomic.Add(ref s_coming, bytes);

    /// <summary>The library allocated <paramref name="bytes"/> in the heap: a block no pool kept, a slab, a table's own array.</summary>
    internal static void Allocated(long bytes)
    {
        NoteCollections();
        Atomic.Add(ref s_allocated, bytes);
    }

    /// <summary>The library let go of <paramref name="bytes"/> it had allocated: in the heap until a collection takes them.</summary>
    internal static void LetGo(long bytes)
    {
        NoteCollections();
        Atomic.Add(ref s_letGo, bytes);
    }

    /// <summary>The bytes the pools keep for the next blocks, those free in the slabs with them.</summary>
    internal static long Kept => Blocks.KeptBytes + MemoryAccount.Pool.HeldBytes;

    /// <summary>The work measures <paramref name="delta"/> bytes more, or less.</summary>
    internal void Measure(long delta) => Atomic.Add(ref _measured, delta);

    /// <summary>The bytes in use in the heap now, garbage and the pinned heap's holes with them, as far as the counts tell.</summary>
    internal long InUse => InUseOf(Volatile.Read(ref _last)) + Volatile.Read(ref _last).PinnedFree;

    /// <summary>What the heap holds now, by part.</summary>
    internal Parts Read()
    {
        // Measured before kept: a block lent between the two is read in neither, and the rest is a block too large for it.
        long measured = Measured;
        long kept = Kept;
        Reading last = Volatile.Read(ref _last);
        long inUse = InUseOf(last);
        long past = Math.Max(0, inUse - last.Uncertain - measured - kept);
        long pending = Math.Clamp(Atomic.Read(ref s_letGo) - last.LetGo, 0, past);
        long live = past - pending;
        return new Parts(
            live, last.Uncertain, Math.Max(0, last.Committed - inUse - last.PinnedFree), last.PinnedFree, Slabs.FreeBytes, pending, Math.Max(0, live - last.Live));
    }

    /// <summary>
    /// The bytes the collector may hold committed now at the most: what it did after the last collection of any kind, and all
    /// that the process allocated since, the host's objects with the library's, and what is about to be, as if none of it had
    /// gone where the heap was committed and free.
    /// </summary>
    internal long MostCommitted => Volatile.Read(ref _last).Held + AllocatedSince + Coming;

    /// <summary>The bytes the process allocated since the last collection of any kind.</summary>
    internal long AllocatedSince => Math.Max(0, GC.GetTotalAllocatedBytes(precise: false) - Volatile.Read(ref _last).HeldAllocated);

    /// <summary>The bytes the last collection of any kind left committed and free.</summary>
    internal long Spared => Volatile.Read(ref _last).Spared;

    /// <summary>The bytes the collector holds committed for the heap now, as far as the counts tell: what it left so at the last full collection, which the allocations since took first.</summary>
    internal long Committed => Math.Max(Volatile.Read(ref _last).Committed, InUse);

    /// <summary>
    /// The collector's state read again when a collection ran since the last reading: whole from a full one, once it is done;
    /// from one of the youngest generations, what the heap grew by past what the library allocated.
    /// </summary>
    /// <remarks>
    /// A background collection counts from its start, and the collector tells the one before's memory until it ends. So each
    /// note knows the collections it is of by their number: read with the note of one that had just begun, a collection made
    /// as the process started had the heap hold 386 MiB less than it did, and thirty-two questions took it to its limit. What
    /// was allocated while it ran counts as past what it found, which is too much rather than too little.
    /// </remarks>
    /// <param name="ended">Whether a background collection ended that no count tells: read then whatever the counts say.</param>
    internal void Observe(bool ended = false)
    {
        Reading seen = Volatile.Read(ref _last);
        if (!ended && GC.CollectionCount(2) == seen.Full && GC.CollectionCount(0) == seen.Any)
        {
            return;
        }

        lock (_gate)
        {
            Reading last = _last;
            int full = GC.CollectionCount(2);
            int any = GC.CollectionCount(0);
            if (!ended && full == last.Full && any == last.Any)
            {
                return;
            }

            NoteCollections();
            GCMemoryInfo blocking = GC.GetGCMemoryInfo(GCKind.FullBlocking);
            GCMemoryInfo background = GC.GetGCMemoryInfo(GCKind.Background);
            GCMemoryInfo info = background.Index > blocking.Index ? background : blocking;
            if (info.Index > last.FullIndex)
            {
                Note note = Of(info.Index, full: true);
                long inUse = info.HeapSizeBytes - info.FragmentedBytes;
                long live = Math.Max(0, inUse - Measured - Kept);
                long pinnedFree = PinnedFree(info);
                last = new Reading(
                    full, any, info.Index, info.Index, inUse, info.TotalCommittedBytes, pinnedFree, 0, note.Allocated, note.LetGo, live, info.TotalCommittedBytes,
                    note.Total, Math.Max(0, info.TotalCommittedBytes - inUse - pinnedFree));
            }

            GCMemoryInfo ephemeral = GC.GetGCMemoryInfo(GCKind.Ephemeral);
            if (ephemeral.Index > last.Read)
            {
                Note note = Of(ephemeral.Index, full: false);
                long expected = last.InUse + Math.Max(0, note.Allocated - last.Allocated);
                long inUse = ephemeral.HeapSizeBytes - ephemeral.FragmentedBytes;
                last = last with
                {
                    Read = ephemeral.Index,
                    Uncertain = Math.Max(0, inUse - expected),
                    Held = ephemeral.TotalCommittedBytes,
                    HeldAllocated = note.Total,
                    Spared = Math.Max(0, ephemeral.TotalCommittedBytes - inUse - last.PinnedFree),
                };
            }

            Volatile.Write(ref _last, last with { Full = full, Any = any });
        }
    }

    /// <summary>
    /// What was let go held to what the heap can hold of it now. Between two collections, and for as long as a background one
    /// runs, whose memory the collector tells once it ends, what it took already counts as there still. Read when room lacks
    /// alone: the collector adds its heaps up to tell it.
    /// </summary>
    internal void HoldToHeap()
    {
        long total = GC.GetTotalMemory(forceFullCollection: false);
        lock (_gate)
        {
            Reading last = _last;
            long gone = InUseOf(last) - total;
            if (gone > 0)
            {
                Volatile.Write(ref _last, last with { InUse = last.InUse - gone, LetGo = Math.Min(Atomic.Read(ref s_letGo), last.LetGo + gone) });
            }
        }
    }

    /// <summary>
    /// What lives in the heap now as far as the process knows, garbage left out, and what the collector holds committed past
    /// that, but for the holes of the pinned heap.
    /// </summary>
    internal (long Live, long Spare) Now()
    {
        Observe(ended: GC.GetGCMemoryInfo(GCKind.Background).Index > Volatile.Read(ref _last).FullIndex);
        GCMemoryInfo info = GC.GetGCMemoryInfo();
        long live = Math.Max(0, GC.GetTotalMemory(forceFullCollection: false) - Math.Max(0, Atomic.Read(ref s_letGo) - Volatile.Read(ref _last).LetGo));
        return (live, Math.Max(0, info.TotalCommittedBytes - live - PinnedFree(info)));
    }

    /// <summary>The bytes the pinned heap held free between its arrays when <paramref name="info"/>'s collection ended.</summary>
    internal static long PinnedFree(GCMemoryInfo info)
    {
        ReadOnlySpan<GCGenerationInfo> generations = info.GenerationInfo;
        return generations.Length > PinnedGeneration ? Math.Max(0, generations[PinnedGeneration].FragmentationAfterBytes) : 0;
    }

    /// <summary>The generation of the pinned heap in <see cref="GCMemoryInfo.GenerationInfo"/>: the three generations, then the large objects' heap, then it.</summary>
    private const int PinnedGeneration = 4;

    private static long InUseOf(Reading last) => last.InUse + last.Uncertain + Atomic.Read(ref s_allocated) - last.Allocated;

    /// <summary>Notes the two counts when a collection ran since they were last noted, before either moves.</summary>
    private static void NoteCollections()
    {
        int any = GC.CollectionCount(0);
        if (any == Volatile.Read(ref s_any).Collections)
        {
            return;
        }

        lock (s_noteGate)
        {
            if (any <= s_any.Collections)
            {
                return;
            }

            int full = GC.CollectionCount(2);
            long allocated = Atomic.Read(ref s_allocated);
            long letGo = Atomic.Read(ref s_letGo);
            long total = GC.GetTotalAllocatedBytes(precise: false);
            int after = s_any.Collections;
            if (full != s_full.Full)
            {
                s_fullBefore = s_full;
                s_full = new Note(any, after, full, allocated, letGo, total);
            }

            s_anyBefore = s_any;
            Volatile.Write(ref s_any, new Note(any, after, full, allocated, letGo, total));
        }
    }

    /// <summary>
    /// The note of the collection of number <paramref name="index"/>, a <paramref name="full"/> one or any; for one older than
    /// those kept, none allocated, as if all of it had come since: too much, which the heap's own total corrects once room
    /// lacks (<see cref="HoldToHeap"/>).
    /// </summary>
    private static Note Of(long index, bool full)
    {
        lock (s_noteGate)
        {
            (Note last, Note before) = full ? (s_full, s_fullBefore) : (s_any, s_anyBefore);
            return index > last.After ? last : index > before.After ? before : Note.None;
        }
    }

    /// <summary>The heap's parts past the work and the pools.</summary>
    /// <param name="Live">What lives past them, as far as the process knows: the host's memory, the runtime's, a result its caller holds.</param>
    /// <param name="Uncertain">What a collection of the youngest generations saw past that and past what the library allocated: the host's growth, or garbage.</param>
    /// <param name="Reclaimable">What the collector keeps committed and free: no part of the rest, the next allocations taking it.</param>
    /// <param name="PinnedFree">The free space between the arrays of the pinned heap, which no collection gives back.</param>
    /// <param name="SlabsFree">
    /// What the slabs hold free between their pieces: the next pinned blocks are cut from it, whatever the rest is
    /// (<see cref="QueryMemoryBudget.TryReserve"/>), and no table or other block of the work's ever is.
    /// </param>
    /// <param name="Pending">What the library let go of and no collection took yet.</param>
    /// <param name="Grown">What of <paramref name="Live"/> came since the last full collection: blocks their holders dropped, or keep.</param>
    internal readonly record struct Parts(long Live, long Uncertain, long Reclaimable, long PinnedFree, long SlabsFree, long Pending, long Grown)
    {
        /// <summary>The rest of the process's heap.</summary>
        internal long Rest => Live + Uncertain + PinnedFree + SlabsFree + Pending;
    }

    /// <summary>
    /// The library's two counts, and all the process had allocated, as the collections past the number <paramref name="After"/>
    /// and up to <paramref name="Collections"/> found them, one of them but when nothing moved in between; and how many full
    /// ones had run then.
    /// </summary>
    private sealed record Note(int Collections, int After, int Full, long Allocated, long LetGo, long Total)
    {
        internal static Note None { get; } = new Note(-1, int.MaxValue, -1, 0, 0, 0);
    }

    /// <summary>
    /// The heap as last read: the counts of full collections and of all then, the index of the full collection and of the last
    /// one read; what the full one left in use, committed, and free in the pinned heap; what a younger one saw past it; the
    /// library's counts as the full one found them; what lived past the work and the pools; and what the last collection of
    /// any kind left committed, what the process had allocated then, and what of the committed was free.
    /// </summary>
    private sealed record Reading(
        int Full, int Any, long FullIndex, long Read, long InUse, long Committed, long PinnedFree, long Uncertain, long Allocated, long LetGo, long Live,
        long Held, long HeldAllocated, long Spared);
}
