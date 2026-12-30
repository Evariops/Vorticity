using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using Vorticity.Buffers;

namespace Vorticity.Arrays;

/// <summary>
/// The chunks one scan has decoded and holds across the batches carved out of them, shared by every
/// context of the scan: its lanes, and the key source of a key-ordered walk.
/// </summary>
/// <remarks>
/// <para>
/// A chunk larger than a batch is decoded once and each batch borrows a window of it. The lanes of
/// a scan take consecutive batches in turn, so a table per lane would decode a chunk once per lane
/// that meets it; one table per scan decodes it once. A context that asks for a chunk another context
/// is decoding at that moment decodes it too, into an entry of its own while it decodes
/// (<see cref="RetainedChunk.Owner"/>), rather than hold its thread for the other's decode: the lanes
/// that reach a chunk at once decode it once each, and every later batch borrows whichever is published,
/// the shared one first.
/// </para>
/// <para>
/// An entry may view another: a window of a dictionary views the dictionary's values, decoded once
/// for every window of the chunk under a key of their own and lent to each window that reads them.
/// A lent entry outlives every entry it is lent to, whatever its own age. A context holds at most
/// two claims, an entry and a child of the node it is decoding.
/// </para>
/// <para>
/// An entry is borrowed by every batch that touched it, and a batch is dead once the scan has
/// delivered a later one. <see cref="Release"/> is told the number of the batch just delivered and
/// drops every entry no batch from it on has touched: a chunk covers a contiguous run of rows and
/// the batches are numbered in the order the scan walks its rows, so an entry the delivered batch
/// did not touch is needed by no later batch, and every earlier batch is dead. A context that runs
/// alone advances the same floor itself, one batch behind, since it learns that a batch is dead only
/// when the next one begins.
/// </para>
/// <para>
/// Evicted entries keep their arena and are refilled, so a scan that walks many chunks allocates
/// none per chunk; an entry claimed and given back without a decode never had one. The entries,
/// two a column or so, are held in a table the scans of the process take in turn, so a scan
/// allocates no table of its own: in order, which a release walks and a lookup walks too while the
/// scan reads a few columns, and past that hashed by key again after them, which a lookup probes, so
/// that a batch looking up each of its columns pays for each column once rather than for every
/// entry before it.
/// </para>
/// <para>
/// A claim is taken under the table's lock, which a table several contexts decode into borrows from the
/// process (see <see cref="Scanning.LaneGates"/>): a monitor allocates the first time two threads meet
/// in it, 40 bytes, so a monitor of the table's own would pay that in every scan, part way, at the first
/// claim two lanes made at once. A table of one context is its own lock, and only a table of several, a
/// class of its own, holds the monitor it borrows, so that a table of one is no larger for it. No
/// context ever waits in it but for the lock.
/// </para>
/// </remarks>
internal class RetainedChunks : IDisposable
{
    private readonly int _capacity;
    private readonly int _lendingCapacity;
    private readonly bool _sideBySide;
    private RetainedChunk?[] _entries = [];

    // How many entries the table has room for, a power of two: in order in the first slots, and past
    // OrderedHeld, hashed by key again in the twice as many after them, so that the probes run over
    // slots at most half full.
    private int _held;
    private int _count;
    private RetainedChunk? _spares;
    private long _floor;
    private bool _prepare;
    private bool _lending;
    private bool _disposed;

    /// <param name="columns">
    /// How many columns the scan reads, from which the table is sized once: two entries a column,
    /// since at a chunk boundary the old chunk is still borrowed while the new one is claimed, and
    /// two for the answers an encoding gives to a pushed comparison. A table that grew instead
    /// would allocate in the middle of a scan.
    /// </param>
    /// <param name="lanes">
    /// How many contexts decode at once. Above one, a lane reaches the next chunk while the batch
    /// that last borrowed the previous one is still in flight, so the previous chunk cannot be
    /// evicted in time to be refilled and a second set of entries is needed at the first boundary:
    /// it is made as the first batch is released, sized by what that batch retained, rather than
    /// in the middle of the scan.
    /// </param>
    private protected RetainedChunks(int columns, int lanes)
    {
        _capacity = Math.Max(2 * columns + 2, 4);

        // A column whose windows view a lent child holds two windows and two children at a chunk
        // boundary; the table grows to that once, at the first loan, which the first window makes.
        _lendingCapacity = Math.Max(4 * columns + 2, 6);
        _prepare = lanes > 1;
        _sideBySide = lanes > 1;
    }

    /// <summary>A table for a scan of <paramref name="lanes"/> contexts, which borrows the process's monitor when they are several.</summary>
    /// <param name="columns">How many columns the scan reads (see the constructor).</param>
    /// <param name="lanes">How many contexts decode at once.</param>
    /// <param name="waits">Whether a context that meets a chunk another is decoding waits for it rather than decode it too (<see cref="Waits"/>).</param>
    internal static RetainedChunks Create(int columns, int lanes, bool waits = false) =>
        lanes <= 1 ? new RetainedChunks(columns, lanes) : waits ? new Awaited(columns, lanes) : new SideBySide(columns, lanes);

    /// <summary>
    /// A table that contexts decoding one after another each hold a share of, and the last of them to be disposed disposes:
    /// the spans a read of an object's rows decodes apart, each its own batch, which lend the chunks' children they all read
    /// whole, decoded once, for as long as any of them lives. No context advances its floor: none of its entries is evicted.
    /// </summary>
    /// <param name="columns">How many columns the spans read (see the constructor).</param>
    /// <param name="holders">How many contexts hold a share.</param>
    internal sealed class Shared(int columns, int holders) : RetainedChunks(columns, lanes: 1)
    {
        private int _holders = holders;

        /// <summary>Gives a share back; whether it was the last.</summary>
        internal bool Leave() => Interlocked.Decrement(ref _holders) == 0;
    }

    /// <summary>
    /// Whether a context that meets a chunk another context is decoding has its split run again once that decode is
    /// published (<see cref="ChunkBusyException"/>), rather than decode the chunk too into an entry of its own: what a scan
    /// whose consumer reserves its memory asks, a compaction's input (<see cref="Awaited"/>). Lanes that reached a chunk at
    /// once each held what a read of it decodes whole: of six inputs of 18 MiB open, the two a merge drained on thirteen
    /// lanes held 72 and 60 MiB (2026-11-21).
    /// </summary>
    internal virtual bool Waits => false;

    /// <summary>
    /// Ends once the claim on <paramref name="key"/> a context met is published or given up, at once when it already is:
    /// what the flow that runs the context's split again awaits, no thread held. A table that does not wait has none.
    /// </summary>
    internal virtual System.Threading.Tasks.Task WhenFreeAsync(long key) => System.Threading.Tasks.Task.CompletedTask;

    /// <summary>A claim was published or given up, under the table's lock: the flows waiting for one look again.</summary>
    private protected virtual void Freed()
    {
    }

    /// <summary>
    /// A table several contexts decode into in which a context that meets a chunk another is decoding waits for it
    /// (<see cref="Waits"/>): what holds the wait, a signal the flows waiting take a turn of each time a claim is published
    /// or given up. Apart from the table of any other scan, which pays nothing for it.
    /// </summary>
    private sealed class Awaited(int columns, int lanes) : SideBySide(columns, lanes)
    {
        // Made at the first wait; and the flows waiting on it now.
        private SemaphoreSlim? _freed;
        private int _waiting;

        internal override bool Waits => true;

        internal override System.Threading.Tasks.Task WhenFreeAsync(long key)
        {
            lock (Gate)
            {
                // Published or given up since it was met: nothing to wait for.
                if (_disposed || Find(key) is not { NodeIndex: < 0 })
                {
                    return System.Threading.Tasks.Task.CompletedTask;
                }

                _waiting++;
                _freed ??= new SemaphoreSlim(0);
            }

            return _freed.WaitAsync();
        }

        private protected override void Freed()
        {
            if (_waiting > 0)
            {
                _freed!.Release(_waiting);
                _waiting = 0;
            }
        }
    }

    /// <summary>The lock the claims are taken under: the table itself, or the monitor a table of several contexts borrows.</summary>
    internal virtual object Gate => this;

    /// <summary>Gives the borrowed monitor back, once the table is disposed.</summary>
    private protected virtual void GiveBackGate()
    {
    }

    /// <summary>A table several contexts decode into, side by side: it locks on a monitor the process lends it.</summary>
    private class SideBySide(int columns, int lanes) : RetainedChunks(columns, lanes)
    {
        private readonly object _gate = Scanning.LaneGates.RentMonitor();
        private bool _lent = true;

        internal override object Gate => _gate;

        private protected override void GiveBackGate()
        {
            if (_lent)
            {
                _lent = false;
                Scanning.LaneGates.ReturnMonitor(_gate);
            }
        }
    }

    /// <summary>
    /// Whether contexts decode side by side into the table and it holds an entry: whether a lane
    /// may find another decoding a chunk it is about to read. Read without the lock, so a lane may
    /// learn it a batch late.
    /// </summary>
    internal bool Contended => _sideBySide && Volatile.Read(ref _count) != 0;

    /// <summary>
    /// The entry under <paramref name="key"/>, when it is published; otherwise a claim on the key
    /// for <paramref name="claimant"/>, who must decode it and <see cref="Publish"/> or
    /// <see cref="Abandon"/> the claim.
    /// </summary>
    /// <param name="key">The retention key.</param>
    /// <param name="claimant">The context asking.</param>
    /// <param name="batch">The number of the batch asking, which the entry is then borrowed by.</param>
    /// <param name="claim">The claim, when the entry is not published.</param>
    /// <param name="arena">The arena holding the entry, when it is published.</param>
    /// <param name="nodeIndex">The node's index in <paramref name="arena"/>, when it is published.</param>
    /// <returns><see langword="true"/> when the entry is published.</returns>
    /// <remarks>
    /// Never waits. While another context holds the claim, the caller is handed a claim of its own, on an entry its
    /// lookups alone find until it is published (<see cref="RetainedChunk.Owner"/>): it decodes the chunk too, where a
    /// wait held its thread for the other's decode inside a synchronous one. Only a scan above one lane meets another's
    /// claim, at a chunk both reach at once; every later batch of the chunk, any context's, borrows whichever of the
    /// two is published.
    /// </remarks>
    internal bool TryGet(
        long key, ScanContext claimant, long batch, out RetainedChunk? claim, out CanonicalArena arena, out int nodeIndex) =>
        TryGetCore(key, claimant, batch, borrower: null, out claim, out arena, out nodeIndex);

    /// <summary>
    /// As <see cref="TryGet(long, ScanContext, long, out RetainedChunk?, out CanonicalArena, out int)"/>,
    /// for a child of the entry <paramref name="borrower"/> whose decode is in flight: a published
    /// entry is lent to it on the spot, so that it cannot be evicted before the borrower is, and a
    /// claim is lent as it is published.
    /// </summary>
    /// <param name="key">The child's retention key.</param>
    /// <param name="claimant">The context asking, which holds <paramref name="borrower"/>'s claim.</param>
    /// <param name="batch">The number of the batch asking.</param>
    /// <param name="borrower">The entry being decoded, whose records will view the child.</param>
    /// <param name="claim">The claim, when the child is not published.</param>
    /// <param name="arena">The arena holding the child, when it is published.</param>
    /// <param name="nodeIndex">The child's node in <paramref name="arena"/>, when it is published.</param>
    /// <returns><see langword="true"/> when the child is published.</returns>
    internal bool TryGetFor(
        long key, ScanContext claimant, long batch, RetainedChunk borrower,
        out RetainedChunk? claim, out CanonicalArena arena, out int nodeIndex) =>
        TryGetCore(key, claimant, batch, borrower, out claim, out arena, out nodeIndex);

    private bool TryGetCore(
        long key, ScanContext claimant, long batch, RetainedChunk? borrower,
        out RetainedChunk? claim, out CanonicalArena arena, out int nodeIndex)
    {
        lock (Gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ScanContext? owned = null;
            if (Find(key, claimant) is { } entry)
            {
                if (entry.NodeIndex >= 0)
                {
                    if (entry.LastTouched < batch)
                    {
                        entry.LastTouched = batch;
                    }

                    borrower?.Borrow(entry);
                    claim = null;
                    arena = entry.Arena!;
                    nodeIndex = entry.NodeIndex;
                    return true;
                }

                if (ReferenceEquals(entry.Claimant, claimant))
                {
                    claim = entry;
                    arena = null!;
                    nodeIndex = -1;
                    return false;
                }

                // Another context is decoding the chunk. A scan that waits runs this context's split again once that decode
                // is published, no thread held meanwhile: the wait is at the split's loop, never here.
                if (Waits)
                {
                    throw new ChunkBusyException(key);
                }

                // Otherwise this one decodes it too, into an entry of its own.
                owned = claimant;
            }

            RetainedChunk taken = Take();
            taken.Key = key;
            taken.Claimant = claimant;
            taken.Owner = owned;
            taken.NodeIndex = -1;
            taken.LastTouched = batch;
            if (_entries.Length == 0)
            {
                // Sized for this scan whatever the size of the table another scan gave back.
                _held = (int)BitOperations.RoundUpToPowerOf2((uint)_capacity);
                _entries = Tables.Rent(3 * _held);
            }

            if (borrower is not null && !_lending)
            {
                _lending = true;
                Reserve(_lendingCapacity);
            }

            Add(taken);
            claim = taken;
            arena = null!;
            nodeIndex = -1;
            return false;
        }
    }

    /// <summary>The published entry under <paramref name="key"/>, without claiming or waiting.</summary>
    /// <param name="key">The retention key.</param>
    /// <param name="batch">The number of the batch asking.</param>
    /// <param name="arena">The arena holding the entry, when it is published.</param>
    /// <param name="nodeIndex">The node's index in <paramref name="arena"/>, when it is published.</param>
    /// <returns><see langword="true"/> when the entry is published.</returns>
    internal bool Peek(long key, long batch, out CanonicalArena arena, out int nodeIndex)
    {
        // An empty table is looked at without the lock: a scan whose batches decode their own rows
        // retains nothing and still looks on every batch. An entry another context is publishing
        // meanwhile is missed as it would have been a moment earlier: a look is followed by a
        // claim, which takes the lock, or by a decode of the caller's own.
        if (Volatile.Read(ref _count) == 0)
        {
            arena = null!;
            nodeIndex = -1;
            return false;
        }

        lock (Gate)
        {
            if (Find(key) is { NodeIndex: >= 0 } entry)
            {
                if (entry.LastTouched < batch)
                {
                    entry.LastTouched = batch;
                }

                arena = entry.Arena!;
                nodeIndex = entry.NodeIndex;
                return true;
            }

            arena = null!;
            nodeIndex = -1;
            return false;
        }
    }

    /// <summary>Publishes a claimed entry, decoded.</summary>
    /// <param name="claim">The claim <see cref="TryGet"/> handed out.</param>
    /// <param name="nodeIndex">The decoded node's index in the claim's arena.</param>
    /// <param name="batch">The number of the batch that decoded it.</param>
    internal void Publish(RetainedChunk claim, int nodeIndex, long batch) =>
        PublishCore(claim, nodeIndex, batch, borrower: null);

    /// <summary>Publishes a claimed child, decoded, and lends it to <paramref name="borrower"/>.</summary>
    /// <param name="claim">The claim <see cref="TryGetFor"/> handed out.</param>
    /// <param name="nodeIndex">The decoded node's index in the claim's arena.</param>
    /// <param name="batch">The number of the batch that decoded it.</param>
    /// <param name="borrower">The entry being decoded, whose records will view the child.</param>
    internal void PublishFor(RetainedChunk claim, int nodeIndex, long batch, RetainedChunk borrower) =>
        PublishCore(claim, nodeIndex, batch, borrower);

    private void PublishCore(RetainedChunk claim, int nodeIndex, long batch, RetainedChunk? borrower)
    {
        lock (Gate)
        {
            claim.Arena?.Seal();
            claim.NodeIndex = nodeIndex;
            claim.Claimant = null;

            // A copy decoded beside another's claim is any context's once published: kept to its owner, it outlived the
            // shared one's borrowers while no other context could take it, and the next context to reach the chunk decoded
            // it once more (a chunk's dictionary decoded 5 times on 4 lanes, against once).
            claim.Owner = null;
            if (claim.LastTouched < batch)
            {
                claim.LastTouched = batch;
            }

            claim.RetainSegments();
            borrower?.Borrow(claim);
            Freed();
        }
    }

    /// <summary>Gives up a claim whose decode did not publish.</summary>
    /// <param name="claim">The claim <see cref="TryGet"/> handed out.</param>
    /// <remarks>What the claim had borrowed is given back, and a lender it was the last to borrow is evicted when its own time has passed.</remarks>
    internal void Abandon(RetainedChunk claim)
    {
        lock (Gate)
        {
            Remove(claim);
            claim.Arena?.Reset();
            claim.Forget();
            ReturnLoans(claim);
            Recycle(claim);
            Freed();
        }
    }

    /// <summary>
    /// Drops every published entry no batch from <paramref name="batch"/> on has touched, once
    /// <paramref name="batch"/> has been executed and every batch before it is dead.
    /// </summary>
    /// <param name="batch">The number of the batch just delivered.</param>
    internal void Release(long batch)
    {
        // Nothing to evict, and no lock to take: an entry another context is publishing meanwhile
        // belongs to a batch not delivered yet, which this release would keep.
        if (Volatile.Read(ref _count) == 0)
        {
            return;
        }

        lock (Gate)
        {
            if (_count == 0)
            {
                return;
            }

            if (_prepare)
            {
                // The second set, for the lanes that reach a chunk boundary ahead of the eviction:
                // one spare per chunk the first batch retained, made now, while the scan is in its
                // first batch.
                _prepare = false;
                int retained = _count;
                for (int i = 0; i < retained; i++)
                {
                    RetainedChunk spare = RetainedChunkPool.Shared.Rent();
                    // Kept until a context claims the spare and names its scan's account.
                    spare.Arena ??= new RetainingArena(MemoryAccount.Kept);
                    Recycle(spare);
                }
            }

            if (batch <= _floor)
            {
                return;
            }

            // From the last entry down, since a removal moves the last entry into the hole: an
            // entry moved below the walk is seen once more, which only asks it again whether it is
            // dead, and a lender the eviction frees is removed wherever it sits.
            _floor = batch;
            for (int i = _count - 1; i >= 0; i--)
            {
                if (i < _count && _entries[i] is { } entry && Dead(entry))
                {
                    RemoveAt(i);
                    Evict(entry);
                }
            }
        }
    }

    /// <summary>
    /// Lets go of every chunk kept, for want of room, while no batch being built reads one: a batch that asks for one decodes
    /// it again. False when none was kept.
    /// </summary>
    internal bool Forget()
    {
        bool any = false;
        lock (Gate)
        {
            // A chunk lent to another goes once that one has.
            for (bool more = true; more;)
            {
                more = false;
                for (int i = _count - 1; i >= 0; i--)
                {
                    if (i < _count && _entries[i] is { NodeIndex: >= 0, Borrowers: 0 } entry)
                    {
                        RemoveAt(i);
                        Evict(entry);
                        any = true;
                        more = true;
                    }
                }
            }
        }

        return any;
    }

    /// <summary>
    /// Whether <paramref name="entry"/> is published, touched by no batch from the floor on, and
    /// viewed by no live entry: what makes it evictable.
    /// </summary>
    private bool Dead(RetainedChunk entry) =>
        entry.NodeIndex >= 0 && entry.Borrowers == 0 && entry.LastTouched < _floor;

    /// <summary>
    /// Releases every entry, and gives it and every spare to <see cref="RetainedChunkPool"/> for the
    /// scans that follow.
    /// </summary>
    public void Dispose()
    {
        // A table its holders share goes with the last of them.
        if (this is Shared shared && !shared.Leave())
        {
            return;
        }

        lock (Gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            for (int i = 0; i < _count; i++)
            {
                RetainedChunk entry = _entries[i]!;
                entry.Arena?.Reset();
                if (entry.NodeIndex >= 0)
                {
                    entry.ReleaseSegments();
                }
                else
                {
                    entry.Forget();
                }

                entry.ForgetLoans();
                Recycle(entry);
                RetainedChunkPool.Shared.Return(entry);
            }

            if (_entries.Length != 0)
            {
                Array.Clear(_entries, 0, _held > OrderedHeld ? 3 * _held : _count);
                Tables.Return(_entries);
                _entries = [];
                _held = 0;
            }

            _count = 0;

            while (_spares is { } spare)
            {
                _spares = spare.NextSpare;
                spare.NextSpare = null;
                RetainedChunkPool.Shared.Return(spare);
            }

            // A flow waiting for a claim finds the table gone, and none.
            Freed();
        }

        GiveBackGate();
    }

    private RetainedChunk Take()
    {
        RetainedChunk? spare = _spares;
        if (spare is null)
        {
            return RetainedChunkPool.Shared.Rent();
        }

        _spares = spare.NextSpare;
        spare.NextSpare = null;
        return spare;
    }

    private void Evict(RetainedChunk entry)
    {
        entry.Arena?.Reset();
        entry.ReleaseSegments();
        ReturnLoans(entry);
        Recycle(entry);
    }

    /// <summary>
    /// Gives back every entry <paramref name="entry"/> borrowed, evicting a lender no one borrows
    /// any more once its own time has passed; the lender is a child, deeper than any entry that
    /// borrows it, so the walk ends.
    /// </summary>
    private void ReturnLoans(RetainedChunk entry)
    {
        if (entry.Borrowed is { } lender)
        {
            entry.Borrowed = null;
            Returned(lender);
        }

        if (entry.MoreBorrowed is { Count: > 0 } more)
        {
            foreach (RetainedChunk other in more)
            {
                Returned(other);
            }

            more.Clear();
        }
    }

    private void Returned(RetainedChunk lender)
    {
        lender.Borrowers--;
        if (Dead(lender) && Remove(lender))
        {
            Evict(lender);
        }
    }

    /// <summary>The slot of the hash part where <paramref name="key"/>'s probe starts, below <paramref name="mask"/>.</summary>
    /// <remarks>
    /// The keys are the file's segment and layout numbers, and a file could number its segments so
    /// that a fixed mix sends them all to one slot. A seed the file cannot know makes such a set
    /// impossible to build; it changes where an entry is stored, never what is found.
    /// </remarks>
    private static int Home(long key, int mask) =>
        (int)((((ulong)key ^ HashSeed) * 0x9E3779B97F4A7C15UL) >> 32) & mask;

    private static readonly ulong HashSeed = DrawHashSeed();

    private static ulong DrawHashSeed()
    {
        Span<byte> bytes = stackalloc byte[16];
        Guid.NewGuid().TryWriteBytes(bytes);
        return BitConverter.ToUInt64(bytes) | 1UL;
    }

    /// <summary>
    /// The most entries a table searches in order rather than by hash: a scan of a few columns, which
    /// a walk over its entries answers sooner than a hash would.
    /// </summary>
    private const int OrderedHeld = 16;

    /// <summary>
    /// The entry under <paramref name="key"/> that <paramref name="asker"/> may borrow, or null: a published one first,
    /// any context's (<see cref="RetainedChunk.Owner"/>), then the asker's claim, then a claim every context shares. The
    /// table's lock is held.
    /// </summary>
    private RetainedChunk? Find(long key, ScanContext? asker = null)
    {
        RetainedChunk?[] entries = _entries;
        int held = _held;
        RetainedChunk? claimed = null;
        if (held <= OrderedHeld)
        {
            for (int i = 0; i < _count; i++)
            {
                RetainedChunk entry = entries[i]!;
                if (entry.Key == key && (entry.Owner is null || ReferenceEquals(entry.Owner, asker)) && Published(entry, asker, ref claimed))
                {
                    return entry;
                }
            }

            return claimed;
        }

        int mask = (2 * held) - 1;
        for (int slot = Home(key, mask); entries[held + slot] is { } entry; slot = (slot + 1) & mask)
        {
            if (entry.Key == key && (entry.Owner is null || ReferenceEquals(entry.Owner, asker)) && Published(entry, asker, ref claimed))
            {
                return entry;
            }
        }

        return claimed;
    }

    /// <summary>
    /// Whether <paramref name="entry"/>, one <see cref="Find"/> may return, is published, which it returns at once; else
    /// a claim, kept in <paramref name="claimed"/> when it is the first seen or the asker's own.
    /// </summary>
    private static bool Published(RetainedChunk entry, ScanContext? asker, ref RetainedChunk? claimed)
    {
        if (entry.NodeIndex >= 0)
        {
            return true;
        }

        if (claimed is null || (ReferenceEquals(entry.Claimant, asker) && !ReferenceEquals(claimed.Claimant, asker)))
        {
            claimed = entry;
        }

        return false;
    }

    /// <summary>Adds <paramref name="entry"/>, doubling the table when it is full; the table's lock is held.</summary>
    private void Add(RetainedChunk entry)
    {
        if (_count == _held)
        {
            Reserve(2 * _count);
        }

        entry.Index = _count;
        _entries[_count++] = entry;
        if (_held > OrderedHeld)
        {
            Hash(_entries, _held, entry);
        }
    }

    /// <summary>Stores <paramref name="entry"/> at the first free slot of its probe, in a table with room for <paramref name="held"/> entries.</summary>
    private static void Hash(RetainedChunk?[] entries, int held, RetainedChunk entry)
    {
        int mask = (2 * held) - 1;
        int slot = Home(entry.Key, mask);
        while (entries[held + slot] is not null)
        {
            slot = (slot + 1) & mask;
        }

        entries[held + slot] = entry;
    }

    /// <summary>Removes <paramref name="entry"/> when the table holds it; the table's lock is held.</summary>
    private bool Remove(RetainedChunk entry)
    {
        int index = entry.Index;
        if ((uint)index < (uint)_count && ReferenceEquals(_entries[index], entry))
        {
            RemoveAt(index);
            return true;
        }

        return false;
    }

    /// <summary>Removes the entry at <paramref name="index"/>, moving the last one into its place.</summary>
    private void RemoveAt(int index)
    {
        RetainedChunk?[] entries = _entries;
        int held = _held;
        if (held > OrderedHeld)
        {
            Unhash(entries, held, entries[index]!);
        }

        RetainedChunk last = entries[--_count]!;
        entries[index] = last;
        last.Index = index;
        entries[_count] = null;
    }

    /// <summary>Clears the slot of <paramref name="removed"/> in a table with room for <paramref name="held"/> entries.</summary>
    private static void Unhash(RetainedChunk?[] entries, int held, RetainedChunk removed)
    {
        int mask = (2 * held) - 1;
        int hole = Home(removed.Key, mask);
        while (!ReferenceEquals(entries[held + hole], removed))
        {
            hole = (hole + 1) & mask;
        }

        // Every entry after the hole whose probe starts at or before it moves back into it, so that
        // no probe meets a free slot before the entry it looks for.
        for (int slot = (hole + 1) & mask; entries[held + slot] is { } moved; slot = (slot + 1) & mask)
        {
            if (((slot - Home(moved.Key, mask)) & mask) >= ((slot - hole) & mask))
            {
                entries[held + hole] = moved;
                hole = slot;
            }
        }

        entries[held + hole] = null;
    }

    /// <summary>Grows the table to hold <paramref name="capacity"/> entries.</summary>
    private void Reserve(int capacity)
    {
        if (_held < capacity)
        {
            int held = (int)BitOperations.RoundUpToPowerOf2((uint)capacity);
            RetainedChunk?[] grown = new RetainedChunk?[3 * held];
            Array.Copy(_entries, grown, _count);
            if (held > OrderedHeld)
            {
                for (int i = 0; i < _count; i++)
                {
                    Hash(grown, held, grown[i]!);
                }
            }

            _entries = grown;
            _held = held;
        }
    }

    /// <summary>
    /// The entry tables scans gave back, for the scans that follow: a table grows once to what the
    /// scans of the process hold, and a scan allocates none.
    /// </summary>
    private static class Tables
    {
        private const int Capacity = 16;

        private static readonly RetainedChunk?[]?[] Kept = new RetainedChunk?[Capacity][];
        private static readonly Lock Gate = new Lock();
        private static int _count;

        /// <summary>A kept table of at least <paramref name="length"/> entries, or a new one.</summary>
        internal static RetainedChunk?[] Rent(int length)
        {
            RetainedChunk?[]? table = null;
            lock (Gate)
            {
                if (_count > 0)
                {
                    table = Kept[--_count];
                    Kept[_count] = null;
                }
            }

            return table is not null && table.Length >= length ? table : new RetainedChunk?[length];
        }

        /// <summary>Keeps <paramref name="table"/>, emptied, for a later scan, or drops it past the bound.</summary>
        internal static void Return(RetainedChunk?[] table)
        {
            lock (Gate)
            {
                if (_count < Capacity)
                {
                    Kept[_count++] = table;
                }
            }
        }
    }

    private void Recycle(RetainedChunk entry)
    {
        entry.NodeIndex = -1;
        entry.Claimant = null;
        entry.Owner = null;
        if (!_disposed)
        {
            entry.NextSpare = _spares;
            _spares = entry;
        }
    }
}

/// <summary>One retained chunk: the arena that owns it, the node, who is decoding it, and when it was last borrowed.</summary>
internal sealed class RetainedChunk
{
    /// <summary>The arena the chunk is decoded into, made when its first decode begins; an entry claimed and given back has none.</summary>
    internal RetainingArena? Arena;

    internal long Key;

    /// <summary>The decoded node, or -1 while the entry is claimed and not yet published.</summary>
    internal int NodeIndex = -1;

    /// <summary>Where the entry sits among the table's entries, while a table holds it.</summary>
    internal int Index;

    /// <summary>The number of the last batch that borrowed this entry.</summary>
    internal long LastTouched;

    /// <summary>The context decoding the chunk, until it is published.</summary>
    internal ScanContext? Claimant;

    /// <summary>
    /// The context the entry is its own while it decodes a chunk another context was decoding, rather than wait for it:
    /// found by its owner's lookups alone, so that no other context takes its claim for the shared one. Null once it is
    /// published, a copy any context borrows, and for an entry every context shares.
    /// </summary>
    internal ScanContext? Owner;

    /// <summary>The next evicted entry, while this one waits to be refilled.</summary>
    internal RetainedChunk? NextSpare;


    /// <summary>
    /// The segment its records view. A decode can hand back views onto the segment it read, a
    /// primitive's values for one, and the batch that read the segment releases it at
    /// <see cref="ScanContext.ResetBatch"/> while this entry lives on, so the entry holds a
    /// reference of its own from the moment it is published until it is evicted.
    /// </summary>
    internal SegmentOwner? Segment;

    /// <summary>Any further segment the decode read, when it read more than one.</summary>
    internal List<SegmentOwner>? MoreSegments;

    /// <summary>How many live entries view this one's arena: it outlives every one of them.</summary>
    internal int Borrowers;

    /// <summary>The first entry this one's records view, a child decoded once for every window of its chunk.</summary>
    internal RetainedChunk? Borrowed;

    /// <summary>Any further entry this one's records view, when it views more than one.</summary>
    internal List<RetainedChunk>? MoreBorrowed;

    /// <summary>Records that this entry views <paramref name="lender"/>, once; the table's lock is held.</summary>
    internal void Borrow(RetainedChunk lender)
    {
        if (ReferenceEquals(lender, this) || ReferenceEquals(Borrowed, lender) ||
            (MoreBorrowed is { } more && more.Contains(lender)))
        {
            return;
        }

        lender.Borrowers++;
        if (Borrowed is null)
        {
            Borrowed = lender;
            return;
        }

        (MoreBorrowed ??= []).Add(lender);
    }

    /// <summary>Clears the loans in both directions without giving anything back, for a table being disposed.</summary>
    internal void ForgetLoans()
    {
        Borrowers = 0;
        Borrowed = null;
        MoreBorrowed?.Clear();
    }

    /// <summary>Adds a segment the decode depends on, once; no reference is taken here.</summary>
    internal void Depend(SegmentOwner? owner)
    {
        if (owner is null || ReferenceEquals(Segment, owner))
        {
            return;
        }

        if (Segment is null)
        {
            Segment = owner;
            return;
        }

        MoreSegments ??= [];
        if (!MoreSegments.Contains(owner))
        {
            MoreSegments.Add(owner);
        }
    }

    /// <summary>Takes a reference on every segment gathered, as the entry is published.</summary>
    internal void RetainSegments()
    {
        Segment?.Retain();
        if (MoreSegments is { } more)
        {
            foreach (SegmentOwner owner in more)
            {
                owner.Retain();
            }
        }
    }

    /// <summary>Drops the references <see cref="RetainSegments"/> took.</summary>
    internal void ReleaseSegments()
    {
        Segment?.Release();
        if (MoreSegments is { } more)
        {
            foreach (SegmentOwner owner in more)
            {
                owner.Release();
            }
        }

        Forget();
    }

    /// <summary>Clears what the entry gathered without releasing it, for a decode that published nothing.</summary>
    internal void Forget()
    {
        Segment = null;
        MoreSegments?.Clear();
    }
}

/// <summary>
/// The entries scans give back when they end, for the scans that follow: an entry keeps its arena's
/// record tables through a reset, so a scan taking one allocates none of what a retained chunk
/// needs, the second set a chunk boundary claims included.
/// </summary>
/// <remarks>
/// Process-wide, because an entry belongs to no file: its arena's storage went back to the memory
/// pool with the reset, and what is kept is its managed tables, a few kilobytes an entry. The pool
/// keeps as many as it is given back, which is what the widest scans so far held at once -- two a
/// column or so -- up to a bound past which an entry is left to the collector. A fixed 256 made
/// every scan of 256 columns build the entries past it anew, 1.8 MB a scan; the bound now lets
/// scans of a couple of thousand columns keep theirs, a few megabytes for the process.
/// </remarks>
internal sealed class RetainedChunkPool : IHeldMemory
{
    private readonly int _maxCapacity;
    private readonly Lock _gate = new Lock();
    private RetainedChunk?[] _entries;
    private int _count;

    // The fewest entries kept since the registry last asked: those at the bottom that no scan took since.
    private int _fewest;

    /// <summary>Creates a pool.</summary>
    /// <param name="initialCapacity">The entries it has room for before it first grows.</param>
    /// <param name="maxCapacity">The most entries it keeps.</param>
    /// <param name="held">Whether the registry of kept memory asks its entries back (<see cref="HeldMemory"/>).</param>
    internal RetainedChunkPool(int initialCapacity, int maxCapacity, bool held = false)
    {
        _entries = new RetainedChunk?[initialCapacity];
        _maxCapacity = maxCapacity;
        if (held)
        {
            HeldMemory.Register(this);
        }
    }

    /// <summary>
    /// The pool the scans of the process share: a holder of the registry of kept memory, whose entries no scan took since
    /// its last turn go, and all of them when a reservation needs room. Outside it, under a low limit, they never came back.
    /// </summary>
    internal static RetainedChunkPool Shared { get; } = new RetainedChunkPool(256, 4096, held: true);

    /// <inheritdoc/>
    public string Holder => "chunks";

    /// <summary>Nothing counted: an entry's arena gave its blocks back with its reset, and its tables are a few kilobytes, which the rest reads.</summary>
    public long HeldBytes => 0;

    /// <summary>Lets go of every entry when a reservation needs room: they rebuild without a request, as blocks do.</summary>
    public long GiveBack(KeptKind kind, long bytes)
    {
        if (kind == KeptKind.Blocks)
        {
            LetGo(int.MaxValue);
        }

        return 0;
    }

    /// <summary>Lets go of the entries no scan took since the registry last asked.</summary>
    public long LetGoUnused(bool collection)
    {
        int unused;
        lock (_gate)
        {
            unused = _fewest;
        }

        LetGo(unused);
        return 0;
    }

    /// <summary>Lets go of up to <paramref name="most"/> entries from the bottom, the longest kept, and starts a new watch.</summary>
    private void LetGo(int most)
    {
        lock (_gate)
        {
            int gone = Math.Min(most, _count);
            if (gone > 0)
            {
                Array.Copy(_entries, gone, _entries, 0, _count - gone);
                Array.Clear(_entries, _count - gone, gone);
                _count -= gone;
            }

            _fewest = _count;
        }
    }

    /// <summary>The entries it keeps now.</summary>
    internal int Count
    {
        get
        {
            lock (_gate)
            {
                return _count;
            }
        }
    }

    /// <summary>An entry given back by an earlier scan, or a new one when none waits.</summary>
    internal RetainedChunk Rent()
    {
        lock (_gate)
        {
            if (_count > 0)
            {
                RetainedChunk entry = _entries[--_count]!;
                _entries[_count] = null;
                if (_count < _fewest)
                {
                    _fewest = _count;
                }

                return entry;
            }
        }

        return new RetainedChunk();
    }

    /// <summary>Keeps an entry for a later scan; its arena is reset and it holds no claim, segment or loan.</summary>
    internal void Return(RetainedChunk entry)
    {
        lock (_gate)
        {
            if (_count == _entries.Length)
            {
                if (_count == _maxCapacity)
                {
                    return;
                }

                Array.Resize(ref _entries, Math.Min(_count * 2, _maxCapacity));
            }

            _entries[_count++] = entry;
        }
    }
}
