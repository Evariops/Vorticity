using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using Vorticity.Buffers;
using Vorticity.Execution;
using Vorticity.IO;

namespace Vorticity;

/// <summary>
/// Segments kept across scans, the oldest kept first out unless a lookup used it since (a clock, or second chance),
/// within one budget in bytes for every file of the sessions that share it.
/// </summary>
/// <remarks>
/// <para>
/// A scan reads each segment it needs once whether or not a cache is set; the cache is what makes a
/// second scan, or a scan of the same footer and index regions from another request, read nothing.
/// The budget counts what the cache holds: a segment read as a view of a larger block, one run of
/// a coalesced read, is copied into a block of its own as it is kept. Thread-safe.
/// </para>
/// <para>
/// A lookup takes no lock. Each source's segments are in a table of their own, found once per request set, and a hit
/// takes its reference on the entry's handle with <see cref="SegmentOwner.TryRetain"/>: a handle is a slice owner made
/// for the entry and never pooled, so one that an eviction let go of stays at zero and the hit becomes a miss, where a
/// pooled block let go of could have been rented again. Only keeping a segment and letting segments go take the cache's
/// lock. Every lane of the process looked its splits up under that one lock, and 32 lanes reading files of their own
/// found a segment 36 times slower than one lane did.
/// </para>
/// <para>
/// A hit marks its entry used, and moves nothing: an eviction that meets a used entry at the tail puts it back at the
/// head, unmarked, and goes on. The mark and the turn are written only when they change, so that the entries every
/// question reads (dictionaries, zone maps) are not written by each lane at each split.
/// </para>
/// <para>
/// A segment served by a file's mapping is kept by a reference to the mapping, <see cref="MostMapped"/> of them at most:
/// the system bounds the mappings of a process, 65,530 on Linux by default, and the heap maps its own. The
/// <see cref="SynopsisCache"/> that maps the files of its regions bounds them too, but closing one unmaps nothing while a
/// segment here holds it. Past the bound a region is left to that cache, which serves it again with no copy and no request;
/// one no scan read since the timer's turn before is let go whatever the floor, the memory being the system's.
/// </para>
/// <para>
/// What it holds is memory kept: the registry of kept memory takes back what it holds above its floor, the oldest
/// segments first, when the work needs the room, and at each turn of its slow timer the segments no scan read
/// since the turn before.
/// </para>
/// </remarks>
public sealed class SegmentCache : IHeldMemory
{
    /// <summary>
    /// The bytes a cache keeps whatever the registry of kept memory asks, its budget when that is less. Rebuilding what a
    /// cache held costs the reads that filled it. A question by service over a file of 4 million log records, 95 MB, made 489
    /// requests the first time, left 2 MiB in the cache, far under the floor, and asked nothing of the store after two turns
    /// of the slow timer (<c>vortex-queries --micro reader --file-rows</c>, 2026-11-16).
    /// </summary>
    internal const long FloorBytes = 64L << 20;

    /// <inheritdoc/>
    string IHeldMemory.Holder => "segments";

    // Whether the reads of the flow under way keep nothing new: a dataset's job's (Pass).
    private static readonly AsyncLocal<bool> s_passing = new AsyncLocal<bool>();

    // Taken to keep a segment and to let segments go, never by a lookup.
    private readonly Lock _gate = new Lock();

    // Each source's table, by the source's equality: readers of one store's object that equal each other share theirs.
    // Changed under the lock only, read by lookups without it.
    private readonly ConcurrentDictionary<object, SourceTable> _tables = new ConcurrentDictionary<object, SourceTable>(concurrencyLevel: 1, capacity: 16);

    // Each source's most recently kept entry, the head of its chain, by the reader that kept it: a file that closes drops
    // the entries it chains, and walks none of the others.
    private readonly Dictionary<object, Entry> _sources = new Dictionary<object, Entry>(ReferenceEqualityComparer.Instance);
    private Entry? _newest;
    private Entry? _oldest;
    private long _size;
    private int _count;
    private int _mapped;

    // Hits and misses, counted by processor in lines of their own: one shared count was written by every lane at each split.
    private readonly StripedCounts _counts = new StripedCounts();

    // The turn of the registry's slow timer under way: an entry read or kept in it carries it.
    private int _turn;

    /// <summary>A cache of at most <paramref name="capacityBytes"/> bytes.</summary>
    /// <param name="capacityBytes">The budget; a segment larger than it is never kept.</param>
    public SegmentCache(long capacityBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(capacityBytes);
        CapacityBytes = capacityBytes;
        HeldMemory.Register(this);
    }

    /// <summary>
    /// The process's cache, which every session that gives none shares (<see cref="VortexSessionOptions.SegmentCache"/>):
    /// with no budget of its own, it keeps what the work leaves, and gives back what it holds above its floor when the
    /// work needs the room or no scan read it of late.
    /// </summary>
    /// <remarks>
    /// Its segments are keyed by the reader that read them, as any cache's: a file opened by one session finds nothing
    /// another kept, except the objects of one store a dataset reads, whose bytes a key names once. A file that closes
    /// takes its segments with it.
    /// </remarks>
    public static SegmentCache Shared => Process.Cache;

    /// <summary>The budget in bytes: <see cref="long.MaxValue"/> for the process's cache, which has none.</summary>
    public long CapacityBytes { get; }

    /// <summary>
    /// The segments of files' mappings held at most, but for a few that scans add at once; each may be a mapping of its own:
    /// with as many the <see cref="SynopsisCache"/> holds itself, an eighth of what Linux grants a process.
    /// </summary>
    internal int MostMapped { get; init; } = 4_096;

    /// <summary>The segments of files' mappings held now.</summary>
    internal int Mapped => Volatile.Read(ref _mapped);

    /// <summary>Whether the reads of the flow under way keep nothing new in a cache (<see cref="Pass"/>).</summary>
    internal static bool Passing => s_passing.Value;

    /// <summary>The bytes held now.</summary>
    public long HeldBytes => Atomic.Read(ref _size);

    /// <summary>Segments served from the cache since it was created.</summary>
    public long Hits => _counts.Sum(StripedCounts.Hits);

    /// <summary>Segments looked up and not found since it was created.</summary>
    public long Misses => _counts.Sum(StripedCounts.Misses);

    /// <summary>
    /// Has the reads of the flow under way, and of the tasks it starts, keep nothing new in a cache until the scope ends,
    /// what a cache holds still serving them: a merge or a consolidation reads each of its objects once, and what it kept
    /// would push out what questions read again. A consolidation of four hours of log records read 1.8 GB through a cache
    /// of 1 GiB, which it held full of segments no question would ask.
    /// </summary>
    internal static PassingScope Pass()
    {
        bool was = s_passing.Value;
        s_passing.Value = true;
        return new PassingScope(was);
    }

    /// <summary>Drops every segment.</summary>
    public void Clear()
    {
        List<SegmentOwner> released;
        lock (_gate)
        {
            released = new List<SegmentOwner>(_count);
            for (Entry? entry = _newest; entry is not null; entry = entry.Older)
            {
                released.Add(entry.Handle);
            }

            _newest = null;
            _oldest = null;
            _tables.Clear();
            _sources.Clear();
            _count = 0;
            _mapped = 0;
            Atomic.Exchange(ref _size, 0);
        }

        foreach (SegmentOwner owner in released)
        {
            owner.Release();
        }
    }

    /// <summary>The segment at <paramref name="offset"/> of <paramref name="source"/>, its owner retained for the caller.</summary>
    internal bool TryGet(object source, long offset, int length, out SegmentOwner owner, out VortexBuffer buffer)
    {
        if (_tables.TryGetValue(source, out SourceTable? table)
            && table.Entries.TryGetValue(new Place(offset, length), out Entry? entry)
            && entry.Handle.TryRetain())
        {
            Touch(entry);
            owner = entry.Handle;
            buffer = entry.Handle.Buffer;
            _counts.Add(StripedCounts.Hits, 1);
            VortexTelemetry.CacheHit(1);
            return true;
        }

        owner = null!;
        buffer = default;
        _counts.Add(StripedCounts.Misses, 1);
        VortexTelemetry.CacheMiss(1);
        return false;
    }

    /// <summary>Whether the cache holds the segment at <paramref name="offset"/> of <paramref name="source"/>: a look, no use of it.</summary>
    internal bool Holds(object source, long offset, int length) =>
        _tables.TryGetValue(source, out SourceTable? table) && table.Entries.ContainsKey(new Place(offset, length));

    /// <summary>
    /// Fills from the cache every slot of <paramref name="requests"/> no one filled yet, the segments of <paramref name="source"/>,
    /// with no lock taken; whether every slot is filled after it.
    /// </summary>
    /// <remarks>
    /// A scan's request set asks for each segment of a split at once: the source's table is found once for the set, each
    /// hit marks its entry used (<see cref="Entry.Referenced"/>) when it was not, and the set's hits and misses are counted
    /// once.
    /// </remarks>
    internal bool Fill(object source, SegmentRequestSet requests)
    {
        int hits = 0;
        int misses = 0;
        _tables.TryGetValue(source, out SourceTable? table);
        for (int slot = 0; slot < requests.Count; slot++)
        {
            if (requests.IsFilled(slot))
            {
                continue;
            }

            Serialization.Schemas.SegmentSpec spec = requests.GetSpec(slot);
            if (table is not null
                && table.Entries.TryGetValue(new Place((long)spec.Offset, (int)spec.Length), out Entry? entry)
                && entry.Handle.TryRetain())
            {
                Touch(entry);
                requests.SetRetainedResult(slot, entry.Handle, entry.Handle.Buffer);
                requests.NoteCacheHit();
                hits++;
            }
            else
            {
                misses++;
            }
        }

        Counted(hits, misses);
        return misses == 0;
    }

    /// <summary>Marks <paramref name="entry"/> used in the turn under way, writing only what changes.</summary>
    private void Touch(Entry entry)
    {
        if (!entry.Referenced)
        {
            entry.Referenced = true;
        }

        int turn = Volatile.Read(ref _turn);
        if (entry.Turn != turn)
        {
            entry.Turn = turn;
        }
    }

    /// <summary>Adds hits and misses to the cache's counts and to the process's meters.</summary>
    private void Counted(int hits, int misses)
    {
        if (hits > 0)
        {
            _counts.Add(StripedCounts.Hits, hits);
            VortexTelemetry.CacheHit(hits);
        }

        if (misses > 0)
        {
            _counts.Add(StripedCounts.Misses, misses);
            VortexTelemetry.CacheMiss(misses);
        }
    }

    /// <summary>
    /// Keeps the segment <paramref name="buffer"/>, evicting the least recently used to make room: a
    /// reference to <paramref name="owner"/> when the segment is all it holds, and a copy when the
    /// segment is a view of a larger block, which the budget would count at the segment's length
    /// while the block stayed whole. A segment of a file's mapping past <see cref="MostMapped"/> is left
    /// to who mapped it.
    /// </summary>
    internal void Add(object source, long offset, SegmentOwner owner, VortexBuffer buffer)
    {
        int length = buffer.Length;
        bool view = owner.Buffer.Length > length;
        bool mapped = !view && owner.IsMapping;
        if (length > CapacityBytes || length == 0 || (mapped && Mapped >= MostMapped))
        {
            return;
        }

        // The cache's own copy: memory it keeps, given back in the order the caches let go of theirs. A small segment is copied
        // though its block holds nothing else, a piece of a slab of the work's, which would last as long as the segment.
        bool pins = !mapped && length <= MostCopied && owner is BlockOwner { Slab.Lasts: false };
        BlockOwner? copy = view || pins ? Lasting(buffer) : null;
        Keep(source, new Place(offset, length), owner, buffer, copy, mapped, isAscii: false);
    }

    /// <summary>
    /// Keeps at <paramref name="place"/> a reference to <paramref name="owner"/>, whose <paramref name="buffer"/> it is, or
    /// <paramref name="copy"/> in its stead, which is the cache's from then on; nothing when one is kept there already.
    /// </summary>
    private void Keep(object source, Place place, SegmentOwner owner, VortexBuffer buffer, BlockOwner? copy, bool mapped, bool isAscii)
    {
        int length = place.Length;
        List<SegmentOwner>? evicted = null;
        lock (_gate)
        {
            if (!_tables.TryGetValue(source, out SourceTable? table) || !table.Entries.ContainsKey(place))
            {
                while (_size + length > CapacityBytes && _oldest is { } last)
                {
                    // A second chance (clock): an entry used since it was last passed goes back to the head, unmarked,
                    // which a hit no longer does itself. Every entry passed is unmarked, so the walk ends.
                    Unlink(last);
                    if (last.Referenced)
                    {
                        last.Referenced = false;
                        LinkNewest(last);
                        continue;
                    }

                    Drop(last);
                    (evicted ??= []).Add(last.Handle);
                }

                // Found again: the eviction may have emptied and dropped the table.
                if (!_tables.TryGetValue(source, out table))
                {
                    table = new SourceTable();
                    _tables[source] = table;
                }

                // The handle holds the cache's reference to the block, and is the owner a hit takes its reference on.
                SegmentOwner handle = copy is null ? new SliceSegmentOwner(owner, buffer) : new SliceSegmentOwner(copy, copy.Buffer);

                // Memory the process keeps from now on, as the copy is: counted for the question that read it, the segments
                // kept of a file read by copy were its own to its end, 6 MiB held under a budget of 4 (2026-12-29).
                if (copy is null)
                {
                    (owner as BlockOwner)?.ChargeKept();
                }

                copy?.Release();
                copy = null;
                Entry entry = new Entry(source, place, table, handle) { Turn = _turn, Mapped = mapped, IsAscii = isAscii };
                table.Entries[place] = entry;
                LinkNewest(entry);
                if (_sources.TryGetValue(source, out Entry? head))
                {
                    entry.NextOfSource = head;
                    head.PreviousOfSource = entry;
                }

                _sources[source] = entry;
                _count++;
                _mapped += mapped ? 1 : 0;
                Atomic.Add(ref _size, length);
            }
        }

        // Another scan kept the segment first.
        copy?.Release();
        if (evicted is not null)
        {
            foreach (SegmentOwner old in evicted)
            {
                old.Release();
            }
        }
    }

    /// <summary>The bits of the places remembered as decompressed once (<see cref="IsAgain"/>).</summary>
    private const int SeenBits = 14;

    // A mark of each place whose text was decompressed and not kept, by its hash; made at the first.
    private int[]? _seen;
    private long _textsServed;
    private long _textsKept;

    /// <summary>The texts served that were decompressed before.</summary>
    internal long TextsServed => Atomic.Read(ref _textsServed);

    /// <summary>The texts kept decompressed since the cache was created.</summary>
    internal long TextsKept => Atomic.Read(ref _textsKept);

    /// <summary>
    /// The text decompressed at <paramref name="place"/> of <paramref name="source"/>, its owner retained for the caller, and whether
    /// it is of ASCII alone.
    /// </summary>
    internal bool TryGetText(object source, in Place place, out SegmentOwner owner, out bool isAscii)
    {
        if (_tables.TryGetValue(source, out SourceTable? table) && table.Entries.TryGetValue(place, out Entry? entry) && entry.Handle.TryRetain())
        {
            Touch(entry);
            Atomic.Increment(ref _textsServed);
            owner = entry.Handle;
            isAscii = entry.IsAscii;
            return true;
        }

        owner = null!;
        isAscii = false;
        return false;
    }

    /// <summary>
    /// Whether the text at <paramref name="place"/> of <paramref name="source"/>, which was not kept, was decompressed before as far as
    /// the cache remembers: it is then worth keeping. A question asked once would push out what others ask again.
    /// </summary>
    internal bool IsAgain(object source, in Place place)
    {
        if (place.Length > CapacityBytes || Passing)
        {
            return false;
        }

        int[] seen = Volatile.Read(ref _seen) ?? (Interlocked.CompareExchange(ref _seen, new int[1 << SeenBits], null) ?? _seen);

        // Another place may have the mark's: the text is then kept a question early, or late.
        int hash = HashCode.Combine(source, place) | 1;
        ref int mark = ref seen[(uint)hash >> (32 - SeenBits)];
        bool isAgain = Volatile.Read(ref mark) == hash;
        Volatile.Write(ref mark, hash);
        return isAgain;
    }

    /// <summary>Keeps the text decompressed at <paramref name="place"/>, the whole of <paramref name="text"/>, by a reference of the cache's own.</summary>
    internal void AddText(object source, in Place place, BlockOwner text, bool isAscii)
    {
        Atomic.Increment(ref _textsKept);
        Keep(source, place, text, text.Buffer, copy: null, mapped: false, isAscii);
    }

    /// <summary>Drops every segment of <paramref name="source"/>, whose file is closing.</summary>
    internal void Evict(object source)
    {
        List<SegmentOwner>? released = null;
        lock (_gate)
        {
            if (_sources.TryGetValue(source, out Entry? entry))
            {
                while (entry is not null)
                {
                    Entry? next = entry.NextOfSource;
                    Unlink(entry);
                    Drop(entry);
                    (released ??= []).Add(entry.Handle);
                    entry = next;
                }
            }
        }

        if (released is not null)
        {
            foreach (SegmentOwner owner in released)
            {
                owner.Release();
            }
        }
    }

    /// <summary>Lets go of up to <paramref name="bytes"/> of the segments held above the floor, the oldest first: the bytes let go.</summary>
    long IHeldMemory.GiveBack(KeptKind kind, long bytes) =>
        kind == KeptKind.Segments && bytes > 0 ? LetGo(bytes, stale: false) : 0;

    /// <summary>
    /// At a turn of the registry's slow timer, lets go of the segments no scan read since the turn before, above the floor:
    /// none of their bytes leaves the heap, their blocks going back to the pool, which tells what it lets go itself.
    /// </summary>
    long IHeldMemory.LetGoUnused(bool collection)
    {
        if (!collection)
        {
            LetGo(long.MaxValue, stale: true);
        }

        return 0;
    }

    /// <summary>
    /// Lets go of up to <paramref name="bytes"/> of the segments held above the floor, the oldest first, only those no scan
    /// read since the timer's turn before when <paramref name="stale"/>, which then starts a turn and lets go of those of
    /// files' mappings below the floor too: the bytes let go.
    /// </summary>
    private long LetGo(long bytes, bool stale)
    {
        long floor = Math.Min(FloorBytes, CapacityBytes);
        long given = 0;
        List<SegmentOwner>? released = null;
        lock (_gate)
        {
            Entry? entry = _oldest;
            while (entry is not null && given < bytes && (_size > floor || (stale && _mapped > 0)))
            {
                Entry? newer = entry.Newer;
                if ((!stale || entry.Turn != _turn) && (_size > floor || entry.Mapped))
                {
                    Unlink(entry);
                    Drop(entry);
                    given += entry.Length;
                    (released ??= []).Add(entry.Handle);
                }

                entry = newer;
            }

            if (stale)
            {
                Volatile.Write(ref _turn, _turn + 1);
            }
        }

        if (released is not null)
        {
            foreach (SegmentOwner owner in released)
            {
                owner.Release();
            }
        }

        return given;
    }

    /// <summary>
    /// The bytes up to which a segment is copied to be kept, a thirty-second of a slab: past it, what its block keeps of its slab
    /// is worth the copy. Fifty-three segments of a kibibyte held seven slabs of 32 MiB.
    /// </summary>
    internal const int MostCopied = 1 << 20;

    /// <summary>The bytes of <paramref name="segment"/> in a block of the cache's, of the slabs of what is kept (<see cref="BlockOwner.Lasting"/>).</summary>
    private static BlockOwner Lasting(VortexBuffer segment)
    {
        BlockOwner copy = BlockOwner.Lasting(segment.Length, VortexLimits.MaxAlignment);
        segment.Span.CopyTo(copy.WritableSpan);
        return copy;
    }

    /// <summary>
    /// The bytes of <paramref name="segment"/> in a 64-byte aligned block of their own, which keeps every alignment a segment
    /// may declare, counted for <paramref name="account"/>: the scan that reads them.
    /// </summary>
    internal static BlockOwner Copy(VortexBuffer segment, MemoryAccount account)
    {
        BlockOwner copy = account.Rent(segment.Length, VortexLimits.MaxAlignment);
        segment.Span.CopyTo(copy.WritableSpan);
        return copy;
    }

    /// <summary>
    /// Takes <paramref name="entry"/>, out of the order of use already, out of its source's chain and its table, the table
    /// out of the cache once empty; the caller releases its handle once out of the lock.
    /// </summary>
    private void Drop(Entry entry)
    {
        UnlinkFromSource(entry);
        SourceTable table = entry.Table;
        table.Entries.TryRemove(entry.Place, out _);
        if (table.Entries.IsEmpty && _tables.TryGetValue(entry.Source, out SourceTable? kept) && ReferenceEquals(kept, table))
        {
            _tables.TryRemove(entry.Source, out _);
        }

        _count--;
        _mapped -= entry.Mapped ? 1 : 0;
        Atomic.Add(ref _size, -entry.Length);
    }

    /// <summary>Puts <paramref name="entry"/>, out of the order of use, at its head: the most recently used.</summary>
    private void LinkNewest(Entry entry)
    {
        entry.Older = _newest;
        entry.Newer = null;
        if (_newest is not null)
        {
            _newest.Newer = entry;
        }

        _newest = entry;
        _oldest ??= entry;
    }

    /// <summary>Takes <paramref name="entry"/> out of the order of use.</summary>
    private void Unlink(Entry entry)
    {
        if (entry.Newer is null)
        {
            _newest = entry.Older;
        }
        else
        {
            entry.Newer.Older = entry.Older;
        }

        if (entry.Older is null)
        {
            _oldest = entry.Newer;
        }
        else
        {
            entry.Older.Newer = entry.Newer;
        }

        entry.Newer = null;
        entry.Older = null;
    }

    /// <summary>Takes <paramref name="entry"/> out of its source's chain.</summary>
    private void UnlinkFromSource(Entry entry)
    {
        if (entry.PreviousOfSource is null)
        {
            if (entry.NextOfSource is null)
            {
                _sources.Remove(entry.Source);
            }
            else
            {
                _sources[entry.Source] = entry.NextOfSource;
            }
        }
        else
        {
            entry.PreviousOfSource.NextOfSource = entry.NextOfSource;
        }

        if (entry.NextOfSource is not null)
        {
            entry.NextOfSource.PreviousOfSource = entry.PreviousOfSource;
        }

        entry.PreviousOfSource = null;
        entry.NextOfSource = null;
    }

    /// <summary>
    /// Where a segment is in its source; with a <paramref name="Node"/>, the text of <paramref name="Length"/> bytes that the
    /// <paramref name="Frames"/> frames of a node of its array hold, from <paramref name="Frame"/> on, decompressed.
    /// </summary>
    internal readonly record struct Place(long Offset, int Length, int Node = -1, int Frame = 0, int Frames = 0);

    /// <summary>The scope of <see cref="Pass"/>, which gives the flow back what it kept before.</summary>
    internal readonly struct PassingScope(bool was) : IDisposable
    {
        public void Dispose() => s_passing.Value = was;
    }

    // Made at its first use, so that a process whose sessions each give their own makes none.
    private static class Process
    {
        internal static readonly SegmentCache Cache = new SegmentCache(long.MaxValue);
    }

    /// <summary>One source's segments, by place: written under the cache's lock, read without it.</summary>
    private sealed class SourceTable
    {
        internal ConcurrentDictionary<Place, Entry> Entries { get; } = new ConcurrentDictionary<Place, Entry>(concurrencyLevel: 1, capacity: 16);
    }

    /// <summary>A segment kept, in the order of use, in its source's chain and in its source's table.</summary>
    private sealed class Entry(object source, Place place, SourceTable table, SegmentOwner handle)
    {
        /// <summary>The reader that kept it, which its chain is under.</summary>
        internal object Source { get; } = source;

        internal Place Place { get; } = place;

        internal SourceTable Table { get; } = table;

        /// <summary>The cache's reference to the segment's block, and the owner every hit retains.</summary>
        internal SegmentOwner Handle { get; } = handle;

        internal int Length => Place.Length;

        /// <summary>Whether its block is a file's mapping.</summary>
        internal bool Mapped { get; init; }

        internal Entry? Newer { get; set; }

        internal Entry? Older { get; set; }

        internal Entry? NextOfSource { get; set; }

        internal Entry? PreviousOfSource { get; set; }

        /// <summary>Whether a text decompressed was seen to be of ASCII alone.</summary>
        internal bool IsAscii { get; init; }

        /// <summary>Whether a hit used the entry since an eviction last passed it, which then passes it over once.</summary>
        internal bool Referenced { get; set; }

        /// <summary>The timer's turn the entry was last kept or read in.</summary>
        internal int Turn { get; set; }
    }

    /// <summary>Counts kept by processor, each in a line of its own, summed when read.</summary>
    private sealed class StripedCounts
    {
        internal const int Hits = 0;
        internal const int Misses = 1;

        // Sixteen longs, 128 bytes, a stripe: two lines, so that no prefetcher pairs two stripes.
        private const int Stride = 16;

        private readonly long[] _counts;
        private readonly int _mask;

        internal StripedCounts()
        {
            int stripes = (int)Math.Min(64, System.Numerics.BitOperations.RoundUpToPowerOf2((uint)Environment.ProcessorCount));
            _mask = stripes - 1;
            _counts = new long[(stripes * Stride) + Stride];
        }

        internal void Add(int which, long count) =>
            Atomic.Add(ref _counts[Stride + ((Thread.GetCurrentProcessorId() & _mask) * Stride) + which], count);

        internal long Sum(int which)
        {
            long sum = 0;
            for (int i = Stride + which; i < _counts.Length; i += Stride)
            {
                sum += Atomic.Read(ref _counts[i]);
            }

            return sum;
        }
    }
}
