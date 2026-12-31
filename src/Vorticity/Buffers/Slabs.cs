using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Vorticity.Execution;

namespace Vorticity.Buffers;

/// <summary>
/// The pinned memory the pools' blocks are cut from: slabs, pinned arrays that each fill a region of the collector's
/// pinned heap (<see cref="Regions"/>), split in halves down to a page, a block one piece of a slab (a buddy allocator). A
/// slab whose pieces all came back is let go whole, and its region with it, free for any heap and any generation: the
/// pinned heap keeps no hole of the library's.
/// </summary>
/// <remarks>
/// <para>
/// Each block a pinned array of its own, of every size the classes have, left the pinned heap with holes that only a
/// pinned array of their size could fill: 452 MB free of 1 190 MB, when an allocation of a compaction's writer failed
/// under a heap held to 1.5 GiB, with 700 MiB of blocks in all (2026-11-15). The collector neither compacts the pinned
/// heap nor lends its free space to the other generations, and a hard limit counts what it keeps committed.
/// </para>
/// <para>
/// A slab of 32 MiB less 64 bytes, the size that came first, took a region of 64 MiB that the next slab shared: a slab
/// given back left a hole of its size while its neighbour lived, which a small pinned array then cut into, and under the
/// server collector the next slab went to another heap's region. A host answering for a day kept 2.9 GB of such holes of
/// 4.2 GB of pinned heap, all counted against its limit (2026-11-24). A slab now fills its region but for its last page.
/// </para>
/// <para>
/// A slab spans a large region of the collector, and gives blocks of half of it at most. A larger block, up to the
/// largest class of the pools, takes the first half of a slab twice its size, whose second half serves the smaller
/// blocks: no block of a class is a pinned array of its own. A piece of a slab given back joins its free half, and the
/// two their free half: what a slab holds free serves a block of any size that fits. One lock covers the slabs: a rent
/// reaches them only when its class keeps no block parked, and a block reaches them back only when the pool lets it go.
/// </para>
/// </remarks>
internal static class Slabs
{
    /// <summary>The least piece: a page, the pools' least block.</summary>
    internal const int PageShift = 12;

    /// <summary>The least block a slab gives: a page.</summary>
    internal const int LeastBytes = 1 << PageShift;

    /// <summary>The largest block a slab gives: 32 MiB, the largest class of the process's pool. A larger block is a pinned array of its own, its region's size.</summary>
    internal const int LargestBytes = 1 << 25;

    /// <summary>The span of a slab of the common size: a large region of the collector, 32 MiB but under a small heap shared by many.</summary>
    internal static int SpanBytes { get; } = Regions.LargeBytes;

    private static readonly Lock Gate = new Lock();

    // The slabs, the oldest first: a piece is cut from the first that holds one, so that the blocks pack into the oldest
    // slabs and the newest come back empty first.
    private static readonly List<Slab> s_slabs = [];

    // Those of what a cache keeps, apart: a slab goes once all its pieces are back, and one small segment kept for an hour held
    // 32 MiB of the work's. The oldest first too.
    private static readonly List<Slab> s_lasting = [];

    private static long s_heldBytes;
    private static long s_pieceBytes;

    /// <summary>The bytes of the slabs alive: what the blocks cut from them hold, and what they hold free between them.</summary>
    internal static long HeldBytes => Atomic.Read(ref s_heldBytes);

    /// <summary>
    /// The bytes of the pieces cut from the slabs and not given back: the blocks they are. The slabs of what is kept count whole
    /// (<see cref="TryTakeLasting"/>), since the work's next blocks take nothing of what they hold free.
    /// </summary>
    internal static long PieceBytes => Atomic.Read(ref s_pieceBytes);

    /// <summary>
    /// The bytes the slabs alive hold free between their pieces: what the next blocks are cut from without a new slab, and
    /// what the process's pool counts as kept (<see cref="BlockPool.HeldBytes"/>).
    /// </summary>
    internal static long FreeBytes => Math.Max(0, HeldBytes - PieceBytes);

    /// <summary>
    /// Fills <paramref name="into"/> with the slabs alive, each with its pages taken as they are now and the rest of its census
    /// cleared (<see cref="Slab.CensusTaken"/>): what a pool orders its parked blocks by. Under the caller's census lock.
    /// </summary>
    internal static void Census(List<Slab> into)
    {
        into.Clear();
        lock (Gate)
        {
            foreach (Slab slab in s_slabs)
            {
                slab.CensusTaken = slab.TakenPages;
                slab.CensusParked = 0;
                slab.CensusRank = 0;
                slab.CensusKept = false;
                slab.CensusFreeing = false;
                into.Add(slab);
            }
        }
    }

    /// <summary>Whether <paramref name="slab"/> is alive: some of its pieces are not back.</summary>
    internal static bool IsAlive(Slab slab)
    {
        lock (Gate)
        {
            return s_slabs.Contains(slab);
        }
    }

    /// <summary>Whether a block of <paramref name="capacity"/> bytes is cut from a slab: a power of two from a page to <see cref="LargestBytes"/>.</summary>
    internal static bool Cuts(int capacity) => capacity is >= LeastBytes and <= LargestBytes && BitOperations.IsPow2(capacity);

    /// <summary>
    /// The span of the slab a new piece of <paramref name="bytes"/> is cut from: a region for a piece of half a region or
    /// less; past it, twice the piece, which takes the first half and leaves the second to smaller ones.
    /// </summary>
    internal static int SpanFor(int bytes) => bytes <= SpanBytes / 2 ? SpanBytes : bytes * 2;

    /// <summary>
    /// A piece of <paramref name="bytes"/> (<see cref="Cuts"/>): the slab it is cut from, its array, and where the piece
    /// starts in it, aligned to 64 bytes. A new slab when none holds one; null when the heap has no room for a new slab,
    /// and the block takes an array of its own, of its size.
    /// </summary>
    /// <remarks>
    /// A slab is 32 MiB where the block may be a page: a heap held to 384 MiB and full of what the host held refused a
    /// slab to a block of a few kilobytes that an array of its own would have fitted (2026-11-15). An allocation the
    /// collector refuses leaves the process whole: the block falls back to what it was before the slabs.
    /// </remarks>
    internal static (Slab Slab, byte[] Array, int Offset, bool Made)? TryTake(int bytes)
    {
        int order = BitOperations.Log2((uint)bytes) - PageShift;
        lock (Gate)
        {
            if (TakeHeld(order, bytes) is (Slab held, byte[] array, int offset))
            {
                return (held, array, offset, false);
            }

            // A new slab holds more than the piece rented from it, which its account counts: its free part is counted here,
            // under the gate that makes slabs one at a time, and only when the process's budget has room for it. Counted after
            // the slab was made and outside the gate, eight workers that each made a slab of 64 MiB for a block of 32 passed
            // their budgets together, and the heap held to 1 GiB ran out (2026-11-29, vortex-queries --micro churn).
            int span = SpanFor(bytes);
            if (!QueryMemoryBudget.SlabRoom(span, bytes))
            {
                return null;
            }

            Slab made;
            try
            {
                made = new Slab(span);
            }
            catch (OutOfMemoryException)
            {
                return null;
            }

            s_slabs.Add(made);
            Atomic.Add(ref s_heldBytes, made.Bytes);
            Atomic.Add(ref s_pieceBytes, bytes);
            ProcessHeap.Allocated(made.Bytes);
            return (made, made.Array, made.Base + (made.TryTake(order) << PageShift), true);
        }
    }

    /// <summary>
    /// A piece of <paramref name="bytes"/> (<see cref="Cuts"/>) for what is kept past the work that read it, as
    /// <see cref="TryTake"/> gives it: of slabs that hold nothing else, so that it keeps none of the work's from going.
    /// </summary>
    internal static (Slab Slab, byte[] Array, int Offset)? TryTakeLasting(int bytes)
    {
        int order = BitOperations.Log2((uint)bytes) - PageShift;
        lock (Gate)
        {
            foreach (Slab slab in s_lasting)
            {
                if (slab.Holds(order))
                {
                    return (slab, slab.Array, slab.Base + (slab.TryTake(order) << PageShift));
                }
            }

            int span = SpanFor(bytes);
            if (!QueryMemoryBudget.SlabRoom(span, bytes))
            {
                return null;
            }

            Slab made;
            try
            {
                made = new Slab(span) { Lasts = true };
            }
            catch (OutOfMemoryException)
            {
                return null;
            }

            s_lasting.Add(made);
            Atomic.Add(ref s_heldBytes, made.Bytes);
            Atomic.Add(ref s_pieceBytes, made.Bytes);
            ProcessHeap.Allocated(made.Bytes);
            return (made, made.Array, made.Base + (made.TryTake(order) << PageShift));
        }
    }

    /// <summary>The slabs of what is kept (<see cref="TryTakeLasting"/>).</summary>
    internal static int Lasting
    {
        get
        {
            lock (Gate)
            {
                return s_lasting.Count;
            }
        }
    }

    /// <summary>
    /// A piece of <paramref name="bytes"/> (<see cref="Cuts"/>) of a slab alive, as <see cref="TryTake"/> gives it; null
    /// when none holds one, and no slab is made: what a rent asks for first, bytes the heap holds already
    /// (<see cref="BlockPool.Rent"/>).
    /// </summary>
    internal static (Slab Slab, byte[] Array, int Offset)? TryTakeHeld(int bytes)
    {
        int order = BitOperations.Log2((uint)bytes) - PageShift;
        lock (Gate)
        {
            return TakeHeld(order, bytes);
        }
    }

    /// <summary>
    /// A piece of <paramref name="order"/>, <paramref name="bytes"/>, cut from the oldest slab alive that holds one, or
    /// null when none does. Under the gate.
    /// </summary>
    /// <remarks>
    /// The oldest slab that holds one: the fullest instead was 6 to 10 % slower on a backlog's jobs, and left more slabs
    /// at rest under 4 and 8 GiB (2026-11-16).
    /// </remarks>
    private static (Slab Slab, byte[] Array, int Offset)? TakeHeld(int order, int bytes)
    {
        foreach (Slab slab in s_slabs)
        {
            if (slab.Holds(order))
            {
                int page = slab.TryTake(order);
                Atomic.Add(ref s_pieceBytes, bytes);
                return (slab, slab.Array, slab.Base + (page << PageShift));
            }
        }

        return null;
    }

    /// <summary>
    /// Gives back the piece of <paramref name="bytes"/> at <paramref name="offset"/> in <paramref name="slab"/>: a slab
    /// whose pieces all came back is let go, its region free for the collector to take.
    /// </summary>
    /// <returns>Whether the slab was let go.</returns>
    internal static bool Give(Slab slab, int offset, int bytes)
    {
        bool empty;
        lock (Gate)
        {
            if (!slab.Lasts)
            {
                Atomic.Add(ref s_pieceBytes, -bytes);
            }

            slab.Give((offset - slab.Base) >> PageShift, BitOperations.Log2((uint)bytes) - PageShift);
            empty = slab.IsEmpty;
            if (empty)
            {
                (slab.Lasts ? s_lasting : s_slabs).Remove(slab);
                Atomic.Add(ref s_heldBytes, -slab.Bytes);
                Atomic.Add(ref s_pieceBytes, slab.Lasts ? -slab.Bytes : 0);
                ProcessHeap.LetGo(slab.Bytes);
            }
        }

        return empty;
    }

    /// <summary>
    /// One slab: its pinned array, which fills a region of the collector's pinned heap but for its last page, where its span
    /// starts in it, aligned to 64 bytes, and its free pieces, a list of their first pages for each size, linked through the
    /// pages themselves.
    /// </summary>
    internal sealed class Slab
    {
        private static long s_made;

        // How many sizes of piece the span holds, a page to half the span, and its pages.
        private readonly int _orders;
        private readonly int _pages;

        // For the first page of a free piece, the piece's order plus one; 0 for any other page.
        private readonly sbyte[] _free;

        // The free pieces of each order, a list linked both ways through their first pages; -1 ends a list.
        private readonly int[] _heads;
        private readonly int[] _next;
        private readonly int[] _previous;

        // The pages handed out, and those past the end of the array, which never are.
        private int _taken;
        private readonly int _past;

        // The orders whose list holds a free piece, a bit each: whether a piece fits is one test.
        private int _held;

        /// <summary>A slab of the common span, a region.</summary>
        internal Slab()
            : this(SpanBytes)
        {
        }

        /// <summary>A slab whose span is <paramref name="spanBytes"/>, a power of two and a whole number of regions.</summary>
        internal unsafe Slab(int spanBytes)
        {
            int shift = BitOperations.Log2((uint)spanBytes);
            _orders = shift - PageShift;
            _pages = 1 << _orders;
            _free = new sbyte[_pages];
            _heads = new int[_orders];
            _next = new int[_pages];
            _previous = new int[_pages];
            Id = Atomic.Increment(ref s_made);
            Array = GC.AllocateUninitializedArray<byte>(Regions.ArrayBytes(spanBytes), pinned: true);
            nint address = (nint)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(Array));
            Base = Alignment.LeadOf(address, VortexLimits.MaxAlignment);
            _heads.AsSpan().Fill(-1);

            // The pages the array holds whole, cut in the largest aligned pieces; the pages past them are never free.
            int whole = (Array.Length - Base) >> PageShift;
            _past = _pages - whole;
            _taken = _past;
            for (int page = 0; page < whole;)
            {
                int order = Math.Min(_orders - 1, BitOperations.TrailingZeroCount(page | _pages));
                while (page + (1 << order) > whole)
                {
                    order--;
                }

                Push(order, page);
                page += 1 << order;
            }
        }

        /// <summary>The slab's pinned array.</summary>
        internal byte[] Array { get; }

        /// <summary>The bytes of the slab's array: what the heap holds for it, and gives back with its region once it goes.</summary>
        internal int Bytes => Array.Length;

        /// <summary>Where the slab's span starts in its array: the first byte aligned to 64.</summary>
        internal int Base { get; }

        /// <summary>Whether its pieces are of what a cache keeps, and no block of the work is cut from it (<see cref="TryTakeLasting"/>).</summary>
        internal bool Lasts { get; init; }

        /// <summary>Whether every piece came back.</summary>
        internal bool IsEmpty => _taken == _past;

        /// <summary>The slab's number, in the order the slabs were made: the older, the lower.</summary>
        internal long Id { get; }

        /// <summary>The slabs made since the process started: what a bench tells the churn of slabs by.</summary>
        internal static long Made => Atomic.Read(ref s_made);

        /// <summary>The pages of the pieces handed out and not back, rented or parked.</summary>
        internal int TakenPages => _taken - _past;

        /// <summary>Whether a free piece of <paramref name="order"/>, or of a larger one to cut it from, is left.</summary>
        internal bool Holds(int order) => order < _orders && (_held >> order) != 0;

        /// <summary>
        /// A census's pages taken, read when the census began (<see cref="Census"/>): with the fields below, written and read
        /// under a pool's census lock only.
        /// </summary>
        internal int CensusTaken;

        /// <summary>The census's pages of the slab that the pool it is of keeps parked.</summary>
        internal int CensusParked;

        /// <summary>The slab's rank in the census, from 1 for the first to let go; 0 for none yet.</summary>
        internal int CensusRank;

        /// <summary>Whether a block the pool keeps whatever it is asked, within a class's floor, lies on the slab.</summary>
        internal bool CensusKept;

        /// <summary>Whether the pool is letting go of every block it keeps parked on the slab, to give the slab back whole.</summary>
        internal bool CensusFreeing;

        /// <summary>The first page of a free piece of <paramref name="order"/>, cut from a larger one when need be; -1 when the slab holds none.</summary>
        internal int TryTake(int order)
        {
            if (order >= _orders)
            {
                return -1;
            }

            int above = _held >> order;
            if (above == 0)
            {
                return -1;
            }

            int from = order + BitOperations.TrailingZeroCount(above);
            int page = _heads[from];
            Remove(from, page);

            // The half past the piece goes free, at each cut down to the order asked.
            while (from > order)
            {
                from--;
                Push(from, page + (1 << from));
            }

            _taken += 1 << order;
            return page;
        }

        /// <summary>Gives back the piece of <paramref name="order"/> at <paramref name="page"/>, joined to its free halves.</summary>
        internal void Give(int page, int order)
        {
            _taken -= 1 << order;
            while (order < _orders - 1)
            {
                int buddy = page ^ (1 << order);
                if (_free[buddy] != order + 1)
                {
                    break;
                }

                Remove(order, buddy);
                page = Math.Min(page, buddy);
                order++;
            }

            Push(order, page);
        }

        private void Push(int order, int page)
        {
            int head = _heads[order];
            _next[page] = head;
            _previous[page] = -1;
            if (head >= 0)
            {
                _previous[head] = page;
            }

            _heads[order] = page;
            _free[page] = (sbyte)(order + 1);
            _held |= 1 << order;
        }

        private void Remove(int order, int page)
        {
            int next = _next[page];
            int previous = _previous[page];
            if (previous >= 0)
            {
                _next[previous] = next;
            }
            else
            {
                _heads[order] = next;
                if (next < 0)
                {
                    _held &= ~(1 << order);
                }
            }

            if (next >= 0)
            {
                _previous[next] = previous;
            }

            _free[page] = 0;
        }
    }
}
