using System;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Vorticity.Execution;

namespace Vorticity.Buffers;

/// <summary>
/// A <see cref="SegmentOwner"/> over an aligned block of a managed array pinned for its whole life. This is the destination
/// the I/O layer reads into: a random-access file read or a range response from a remote source scatters straight into the
/// aligned block, and the engine reads it through a pointer.
/// </summary>
/// <remarks>
/// <para>
/// The array is allocated on the pinned object heap, which never moves an object, so a pointer into it stays valid for as
/// long as the owner is reachable. The collector counts its bytes, and takes back an array of its own once nothing
/// references the owner. A piece of a slab its holder drops without giving it back goes back to its slab when the
/// collector finalizes the owner: the only blocks with a finalizer, which a block given back suppresses.
/// </para>
/// <para>
/// An instance handed out by <see cref="BlockPool"/> returns itself to that pool when its reference count reaches
/// zero, instead of letting its array go. Its bytes are a piece of a slab (<see cref="Slabs"/>) when its capacity is a
/// class of the pools, a page to 32 MiB, given back to the slab when the block lets them go; a block past the classes, or
/// one allocated apart, is an array of its own, as long as the region it takes once past half a region.
/// </para>
/// </remarks>
internal sealed class BlockOwner : SegmentOwner
{
    // Null once the block let its array go: one exchange takes it, so that two releases cannot both drop it. The slab's
    // array, for a piece of a slab.
    private byte[]? _array;

    // Where the aligned block starts in the array: the array is allocated a cap's worth longer, and the block starts at the
    // first byte aligned to it; for a piece of a slab, where the piece starts.
    private readonly int _offset;

    // The slab the block is a piece of; null for an array of its own.
    private readonly Slabs.Slab? _slab;

    private readonly BlockPool? _pool;
    private readonly int _bucketIndex;
    private readonly int _capacity;
    private readonly byte _alignmentExponent;

    // The account the block's bytes are counted in while it is rented, given its capacity back when the block returns.
    private MemoryAccount? _account;

    // The bytes of every block alive, rented or kept by a pool: what the gauge of rented bytes is worked out from. And those
    // of the blocks that are an array of their own, not a piece of a slab: the rest of the pinned memory the library holds.
    private static long s_liveBytes;
    private static long s_ownBytes;

    /// <summary>
    /// The next block rented by the same arena, while an arena holds this one: the arena chains
    /// its blocks through them rather than listing them in an array it would have to grow.
    /// </summary>
    internal BlockOwner? NextOwned;

    /// <summary>
    /// Whether the arena whose chain holds this block kept it from the batch before, for an
    /// allocation of its size class, and has not handed it out again.
    /// </summary>
    internal bool Idle;

    private BlockOwner(byte[] array, int offset, int capacity, int length, int alignmentExponent, BlockPool? pool, int bucketIndex, Slabs.Slab? slab = null)
    {
        _array = array;
        _offset = offset;
        _slab = slab;
        if (slab is null)
        {
            GC.SuppressFinalize(this);
            Atomic.Add(ref s_ownBytes, Math.Max(capacity, 1));
            ProcessHeap.Allocated(capacity);
        }

        _capacity = capacity;
        _alignmentExponent = (byte)alignmentExponent;
        _pool = pool;
        _bucketIndex = bucketIndex;
        Buffer = BufferOf(array, offset, length, alignmentExponent);
        Atomic.Add(ref s_liveBytes, Math.Max(capacity, 1));
    }

    /// <summary>
    /// The bytes of the blocks alive, rented or kept by a pool, from their allocation to the moment they let their array go.
    /// A block of an array of its own its holder drops without giving it back is taken by the collector, and stays counted
    /// here; a piece of a slab leaves the count when the collector finalizes it.
    /// </summary>
    internal static long LiveBytes => Atomic.Read(ref s_liveBytes);

    /// <summary>
    /// The bytes of the blocks alive that are an array of their own: a block past the pools' classes, one a slab could not
    /// be made for, one allocated apart. With the slabs' (<see cref="Slabs.HeldBytes"/>), every pinned byte the library holds.
    /// </summary>
    internal static long OwnBytes => Atomic.Read(ref s_ownBytes);

    /// <summary>
    /// Allocates <paramref name="length"/> bytes aligned to <paramref name="alignment"/>, in an array of their own: for the
    /// tests and the benches, which build a block apart from any pool. The library rents every block from the pool, under an
    /// account (<see cref="MemoryAccount.Rent"/>), so that its pinned memory is cut from slabs.
    /// </summary>
    /// <param name="length">Length in bytes, non-negative.</param>
    /// <param name="alignment">A power of two in
    /// <c>[1, <see cref="VortexLimits.MaxAlignment"/>]</c>.</param>
    /// <returns>An owner with a reference count of 1.</returns>
    /// <exception cref="VortexFormatException">
    /// <paramref name="length"/> is negative, or <paramref name="alignment"/> is not a power of
    /// two within the supported cap.
    /// </exception>
    /// <exception cref="OutOfMemoryException">The allocation failed.</exception>
    public static BlockOwner Allocate(int length, int alignment)
    {
        int exponent = CheckLengthAndAlignment(length, alignment);
        (byte[] array, int offset, _) = AllocRaw(length, alignment);
        return new BlockOwner(array, offset, length, length, exponent, pool: null, bucketIndex: -1);
    }

    /// <summary>
    /// A block of <paramref name="length"/> bytes aligned to <paramref name="alignment"/>, apart from any pool and counted in
    /// no account: a piece of a slab when its size is a class of the pools, which goes back to its slab when its last
    /// holder lets it go and is never handed out again as the same owner; past the classes, an array as long as its region.
    /// For memory a holder may still reach once it let it go, the copy a source over a caller's bytes makes, which must
    /// refuse a late read (<see cref="SegmentOwner.Retain"/>) rather than hand it the bytes of another rental, as a block a
    /// pool parks and rents again would.
    /// </summary>
    /// <exception cref="VortexFormatException"><paramref name="length"/> is negative or <paramref name="alignment"/> out of range.</exception>
    internal static BlockOwner Apart(int length, int alignment) => Apart(length, alignment, lasts: false);

    /// <summary>
    /// <see cref="Apart(int, int)"/> for what a cache keeps past the work that read it, its size told by the cache: cut from
    /// slabs of what is kept alone, or it would hold one of the work's for as long as it is kept.
    /// </summary>
    internal static BlockOwner Lasting(int length, int alignment) => Apart(length, alignment, lasts: true);

    private static BlockOwner Apart(int length, int alignment, bool lasts)
    {
        int exponent = CheckLengthAndAlignment(length, alignment);
        if (length <= Slabs.LargestBytes)
        {
            int capacity = Math.Max(Slabs.LeastBytes, (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(length, 1)));
            (Slabs.Slab Slab, byte[] Array, int Offset)? piece = lasts ? Slabs.TryTakeLasting(capacity)
                : Slabs.TryTake(capacity) is (Slabs.Slab slab, byte[] slabArray, int start, _) ? (slab, slabArray, start)
                : null;
            if (piece is { } cut)
            {
                return new BlockOwner(cut.Array, cut.Offset, capacity, length, exponent, pool: null, bucketIndex: -1, cut.Slab);
            }
        }

        (byte[] array, int offset, int filled) = AllocRaw(length, alignment);
        return new BlockOwner(array, offset, Math.Max(length, filled), length, exponent, pool: null, bucketIndex: -1);
    }

    /// <summary>A block aligned to <paramref name="alignment"/> holding a copy of <paramref name="data"/>.</summary>
    /// <param name="data">The bytes to copy.</param>
    /// <param name="alignment">A power of two in <c>[1, <see cref="VortexLimits.MaxAlignment"/>]</c>.</param>
    /// <returns>An owner with a reference count of 1.</returns>
    /// <exception cref="VortexFormatException"><paramref name="alignment"/> is out of range.</exception>
    public static BlockOwner CopyOf(ReadOnlySpan<byte> data, int alignment)
    {
        BlockOwner owner = Allocate(data.Length, alignment);
        data.CopyTo(owner.WritableSpan);
        return owner;
    }

    /// <summary>
    /// The bytes <c>[offset, offset + length)</c> of the block as <see cref="Memory{T}"/>, for an asynchronous read to write
    /// into before the reader sees them: a view of the array, which allocates nothing. Valid until the memory is released.
    /// </summary>
    internal Memory<byte> WritableMemory(int offset, int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(length, Length - offset);
        return new Memory<byte>(Array, _offset + offset, length);
    }

    /// <summary>
    /// A writable view over the owned memory, used by the I/O layer to fill the block before the
    /// reader sees it. Valid until the memory is released.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The memory has already been released.</exception>
    public Span<byte> WritableSpan => new Span<byte>(Array, _offset, Length);

    /// <summary>
    /// A writable view over every byte the block holds, its <see cref="Capacity"/>, which its account counts: for a lender
    /// that hands the whole block out. Valid until the memory is released.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The memory has already been released.</exception>
    internal Span<byte> WholeSpan => new Span<byte>(Array, _offset, _capacity);

    /// <summary>Bytes actually allocated, which for a pooled block exceeds <see cref="SegmentOwner.Length"/>.</summary>
    internal int Capacity => _capacity;

    /// <summary>The pool bucket this block belongs to, or -1 when it is not poolable.</summary>
    internal int BucketIndex => _bucketIndex;

    /// <summary>The slab the block is a piece of; null for an array of its own.</summary>
    internal Slabs.Slab? Slab => _slab;

    /// <summary><see langword="true"/> when this owner was rented from <paramref name="pool"/>.</summary>
    /// <param name="pool">The candidate pool.</param>
    internal bool BelongsTo(BlockPool pool) => ReferenceEquals(_pool, pool);

    /// <inheritdoc/>
    private protected override bool IsRecycled => _pool is not null;

    /// <summary>The array, or a throw once the block let it go.</summary>
    private byte[] Array => Volatile.Read(ref _array) ?? ThrowFreed();

    /// <summary>Counts the block's capacity in <paramref name="account"/>, which took it, until the block returns.</summary>
    internal void Charge(MemoryAccount account) => _account = account;

    /// <summary>Whether the block is counted for <paramref name="account"/>.</summary>
    internal bool IsFor(MemoryAccount account) => ReferenceEquals(_account, account);

    /// <summary>
    /// Counts the block with the memory the process keeps from now on (<see cref="MemoryAccount.Kept"/>), for a cache that
    /// holds a reference to it past the work that read it: that work gives its bytes back now, not when the cache lets go.
    /// </summary>
    internal void ChargeKept() => Interlocked.Exchange(ref _account, MemoryAccount.Kept)?.Give(_capacity);

    /// <inheritdoc/>
    protected override void FreeCore()
    {
        MemoryAccount? account = _account;
        _account = null;
        BlockPool? pool = _pool;
        if (pool is not null)
        {
            BlockPool.Watch?.Released(this);
        }

        // A parked owner keeps its array for the next rent; any other lets it go: an array of its own to the collector, a piece
        // back to its slab. The pool holds the block before its account gives it back, so that no reading of the process's
        // memory misses it in both.
        if (pool is null || !pool.TryPark(this))
        {
            Drop(out _);
        }

        account?.Give(_capacity);
    }

    /// <summary>
    /// Lets go of the array of a block that the pool took out of a bucket: the bytes that leave the heap at the next
    /// collection, the array's, or the slab's when this was its last piece out; none while the slab keeps another, the
    /// piece only free in it.
    /// </summary>
    internal long FreeParked() => Drop(out bool slabGone) ? _slab is null ? _capacity : slabGone ? _slab.Bytes : 0 : 0;

    /// <summary>Re-arms a parked owner for a new rental of <paramref name="length"/> bytes.</summary>
    /// <param name="length">The new segment length, at most <see cref="Capacity"/>.</param>
    internal void ResetForRent(int length)
    {
        byte[] array = Array;
        if ((uint)length > (uint)_capacity)
        {
            ThrowCapacity(length, _capacity);
        }

        Buffer = BufferOf(array, _offset, length, _alignmentExponent);
        ResetRefCount();
    }

    /// <summary>
    /// Lets the array go, once, or gives the piece back to its slab: whichever of a release and a trim comes first, the
    /// other finds nothing to drop.
    /// </summary>
    /// <param name="slabGone">Whether the block was the last piece out of its slab, which went with it.</param>
    /// <returns>Whether this call let it go.</returns>
    private bool Drop(out bool slabGone)
    {
        slabGone = false;
        if (Interlocked.Exchange(ref _array, null) is not null)
        {
            Atomic.Add(ref s_liveBytes, -Math.Max(_capacity, 1));
            if (_slab is { } slab)
            {
                slabGone = Slabs.Give(slab, _offset, _capacity);
                GC.SuppressFinalize(this);
            }
            else
            {
                Atomic.Add(ref s_ownBytes, -Math.Max(_capacity, 1));
                ProcessHeap.LetGo(_capacity);
            }

            return true;
        }

        return false;
    }

    /// <summary>A piece of a slab its holder dropped without giving it back: back to its slab, which nothing else would give it.</summary>
    ~BlockOwner() => Drop(out _);

    /// <summary>The view of <paramref name="length"/> bytes of <paramref name="array"/> from <paramref name="offset"/>, which the pinned heap never moves.</summary>
    private static unsafe VortexBuffer BufferOf(byte[] array, int offset, int length, int alignmentExponent) =>
        VortexBuffer.FromPointer((byte*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(array)) + offset, length, alignmentExponent);

    /// <summary>
    /// A pinned array of <paramref name="length"/> bytes and the place in it aligned to <paramref name="alignment"/>, and, for
    /// an array that fills its region, the bytes from there to its end, 0 otherwise: the pinned heap aligns an array to a
    /// pointer only, so the array is longer by the alignment and the block starts at its first aligned byte.
    /// </summary>
    /// <remarks>
    /// An array of more than half a region is as long as the region it takes alone (<see cref="Regions.SpanFor"/>): a block
    /// of 82 MB took a region of 96 MiB, and the 17 MiB past its end held the next pinned arrays of its heap, which kept the
    /// region from going back once the block went. Its bytes past the length asked are the block's, which its account takes.
    /// </remarks>
    private static unsafe (byte[] Array, int Offset, int Filled) AllocRaw(int length, int alignment)
    {
        // A zero-length block keeps a byte of its own, so that its address is real and its alignment meaningful.
        long padded = (long)Math.Max(length, 1) + alignment - 1;
        if (padded > System.Array.MaxLength)
        {
            ThrowTooLarge(length, alignment);
        }

        bool fills = padded > Regions.LargeBytes / 2;
        if (fills)
        {
            padded = Math.Min(System.Array.MaxLength, Math.Max(padded, Regions.ArrayBytes(Regions.SpanFor(padded))));
        }

        byte[] array = GC.AllocateUninitializedArray<byte>((int)padded, pinned: true);
        nint address = (nint)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(array));
        int offset = Alignment.LeadOf(address, alignment);
        return (array, offset, fills ? array.Length - offset : 0);
    }

    /// <summary>
    /// A piece of <paramref name="capacity"/> bytes when the heap had no room for a new slab: the blocks the pool keeps go
    /// back into their slabs, where a piece joins its free half and the two theirs, and the slabs that held nothing else go;
    /// then a piece is cut from a slab alive, or, when what went has to be collected first, from a slab made after one
    /// collection. Null when even that finds no room. Without it, a block of 32 MiB, whose slab spans 64, fell back to an
    /// array of its own of the same 64 MiB and failed the heap: a host held to 1 GiB had 959 MiB of slabs, 279 of them parked
    /// blocks and 228 free between pieces, none of it 32 MiB in one piece, and its process ended on the collector's
    /// OutOfMemoryException (2026-11-29, <c>vortex-queries --micro churn</c>).
    /// </summary>
    private static (Slabs.Slab Slab, byte[] Array, int Offset, bool Made)? MakeRoom(BlockPool pool, int capacity)
    {
        long given = pool.GiveBack(KeptKind.Blocks, Slabs.SpanFor(capacity));
        if (Slabs.TryTakeHeld(capacity) is (Slabs.Slab held, byte[] heldArray, int heldOffset))
        {
            return (held, heldArray, heldOffset, false);
        }

        if (given <= 0)
        {
            return null;
        }

        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        return Slabs.TryTake(capacity);
    }

    /// <summary>A block for a pool's class, of a piece of a slab or of an array of its own.</summary>
    /// <param name="pool">The pool the block returns to.</param>
    /// <param name="bucketIndex">Its class in the pool.</param>
    /// <param name="capacity">Its bytes.</param>
    /// <param name="length">The bytes asked.</param>
    /// <param name="reused">Whether its bytes were in the heap already: a piece of a slab alive, rather than of a new slab or an array of its own.</param>
    internal static BlockOwner AllocatePooled(
        BlockPool pool,
        int bucketIndex,
        int capacity,
        int length,
        out bool reused)
    {
        // The pool always allocates at the 64-byte cap, whatever the caller asked for: a block
        // aligned to 64 satisfies every legal segment alignment, so buckets stay
        // alignment-agnostic and blocks are genuinely interchangeable. A class a slab cuts is a
        // piece of one, aligned to 64 as well.
        if (Slabs.Cuts(capacity))
        {
            using QueryMemoryBudget.Way way = QueryMemoryBudget.MakeWay(Slabs.SpanFor(capacity));
            if ((Slabs.TryTake(capacity) ?? MakeRoom(pool, capacity)) is (Slabs.Slab slab, byte[] slabArray, int start, bool made))
            {
                reused = !made;
                return new BlockOwner(slabArray, start, capacity, length, VortexLimits.MaxAlignmentExponent, pool, bucketIndex, slab);
            }

            // A block of more than half a region has no array of its own but one its whole region's size, twice the block,
            // which the budget never counted: refused, as the budget would, rather than allocated past it.
            if (capacity > Slabs.SpanBytes / 2)
            {
                throw new InsufficientMemoryException($"No room for a slab of {Slabs.SpanFor(capacity):N0} bytes for a block of {capacity:N0}.");
            }
        }

        // A block past the classes whose array fills its region holds every byte of it: the account takes them, and the
        // outsized slot serves a longer read with it. A block of a class keeps its class's size, which its bucket counts.
        reused = false;
        (byte[] array, int offset, int filled) = AllocRaw(capacity, VortexLimits.MaxAlignment);
        return new BlockOwner(array, offset, bucketIndex < 0 && filled > capacity ? filled : capacity, length, VortexLimits.MaxAlignmentExponent, pool, bucketIndex);
    }

    /// <summary>
    /// A block of <paramref name="capacity"/> bytes cut from a slab alive, for the class <paramref name="bucketIndex"/> of
    /// <paramref name="pool"/>: bytes the heap holds already. Null when the class is not one a slab cuts, or no slab alive
    /// holds such a piece: nothing is allocated, neither a slab nor an array.
    /// </summary>
    /// <param name="pool">The pool the block returns to.</param>
    /// <param name="bucketIndex">Its size class there.</param>
    /// <param name="capacity">Its bytes.</param>
    /// <param name="length">The bytes asked.</param>
    internal static BlockOwner? TryCutHeld(BlockPool pool, int bucketIndex, int capacity, int length) =>
        Slabs.Cuts(capacity) && Slabs.TryTakeHeld(capacity) is (Slabs.Slab slab, byte[] slabArray, int start)
            ? new BlockOwner(slabArray, start, capacity, length, VortexLimits.MaxAlignmentExponent, pool, bucketIndex, slab)
            : null;

    internal static int CheckLengthAndAlignment(int length, int alignment)
    {
        if (length < 0)
        {
            ThrowNegativeLength(length);
        }

        if (!Alignment.IsPowerOfTwo(alignment) || alignment > VortexLimits.MaxAlignment)
        {
            ThrowAlignment(alignment);
        }

        return BitOperations.TrailingZeroCount(alignment);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    [DoesNotReturn]
    private static void ThrowNegativeLength(int length) =>
        throw new VortexFormatException($"Segment length {length} is negative.");

    [MethodImpl(MethodImplOptions.NoInlining)]
    [DoesNotReturn]
    private static void ThrowAlignment(int alignment) =>
        throw new VortexFormatException(
            $"Segment alignment {alignment} must be a power of two in [1, " +
            $"{VortexLimits.MaxAlignment}].");

    [MethodImpl(MethodImplOptions.NoInlining)]
    [DoesNotReturn]
    private static void ThrowTooLarge(int length, int alignment) =>
        throw new VortexFormatException(
            $"A {length}-byte segment aligned to {alignment} does not fit in a single managed array.");

    [MethodImpl(MethodImplOptions.NoInlining)]
    [DoesNotReturn]
    private static void ThrowCapacity(int length, int capacity) =>
        throw new InvalidOperationException(
            $"Cannot re-rent {length} bytes from a pooled block of {capacity} bytes.");

    [MethodImpl(MethodImplOptions.NoInlining)]
    [DoesNotReturn]
    private static byte[] ThrowFreed() =>
        throw new ObjectDisposedException(
            nameof(BlockOwner),
            "The block has been released; its memory is no longer addressable.");
}
