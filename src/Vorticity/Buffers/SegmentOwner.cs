using System;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Vorticity.Buffers;

/// <summary>
/// Reference-counted owner of the memory behind one or more <see cref="VortexBuffer"/> views.
/// Returned buffers stay owned by the source that produced them until the batch that asked for
/// them is disposed: a caching source refcounts here, and the reader never frees what it did not
/// allocate.
/// </summary>
/// <remarks>
/// <para>
/// A freshly constructed owner starts at reference count 1, held by whoever created it. Each
/// <see cref="Retain"/> adds one, each <see cref="Release"/> removes one, and the transition to
/// zero frees the memory exactly once. <see cref="Retain"/> and <see cref="Release"/> are
/// thread-safe: two <c>RecordBatch</c>es sharing a coalesced read may release concurrently.
/// </para>
/// <para>
/// <b>Under-release is a bug, not a no-op.</b> A <see cref="Release"/> that would drive the count
/// below zero restores it and throws <see cref="ObjectDisposedException"/>: silently ignoring it
/// would let a later <see cref="Retain"/> resurrect freed memory. For the same reason,
/// <see cref="Retain"/> on an already-freed owner throws instead of returning a dangling view.
/// </para>
/// <para>
/// <b>The owned bytes carry no zero-fill guarantee.</b> The origins disagree about what is there
/// before anyone writes: a recycled pool block holds whatever it last held, and a block allocated
/// uninitialized whatever the heap held there. They are interchangeable behind this type, so no caller
/// may read the difference — whatever produced an owner fills the bytes it means to be read.
/// </para>
/// <para>
/// <b><see cref="Dispose"/> is idempotent</b> — it drops the creator's single initial reference
/// the first time and does nothing on any later call, as <see cref="IDisposable"/> requires. It
/// is <em>not</em> a synonym for an unguarded <see cref="Release"/>: use <see cref="Release"/>
/// to give back a reference obtained from <see cref="Retain"/>.
/// </para>
/// <para>
/// <b>A pooled owner is the exception.</b> Once released it goes back to its pool, and the next
/// rent hands out the same object, so no guard can tell a late <see cref="Dispose"/> or
/// <see cref="Release"/> from the next renter's: it releases the new rental. Its
/// <see cref="Dispose"/> is to be called once, as <c>ArrayPool&lt;T&gt;.Return</c> is: a second
/// call throws while it can still be seen, before the block is rented again.
/// </para>
/// </remarks>
internal abstract class SegmentOwner : IDisposable
{
    private int _refCount = 1;
    private int _disposeGuard;

    /// <summary>Initializes an owner with a reference count of 1 and an empty buffer.</summary>
    /// <remarks>Derived types publish the real memory by assigning <see cref="Buffer"/> once the
    /// allocation has succeeded, so a partially constructed owner never exposes a live pointer.
    /// </remarks>
    protected SegmentOwner()
    {
    }

    /// <summary>The view over the owned memory. Valid until the reference count reaches zero.</summary>
    public VortexBuffer Buffer { get; private protected set; }

    /// <summary>Length in bytes of <see cref="Buffer"/>.</summary>
    public int Length => Buffer.Length;

    /// <summary>
    /// Whether the memory is a file's mapping, or a view of one: pages the system lends, by a mapping whose number it bounds
    /// for the whole process, and a cache that holds them for itself.
    /// </summary>
    internal virtual bool IsMapping => false;

    /// <summary>The current reference count. Diagnostics and tests only.</summary>
    internal int RefCount => Volatile.Read(ref _refCount);

    /// <summary>Adds one reference and returns this owner, so a borrow reads as one expression.</summary>
    /// <returns>This instance.</returns>
    /// <exception cref="ObjectDisposedException">The owner has already been freed.</exception>
    public SegmentOwner Retain()
    {
        // A count at zero means the memory is gone or being freed, and this call is a use-after-free. Compared before it
        // is changed: an increment taken back after would let a stray release on another thread see the count go from one
        // to zero, and free the memory a second time.
        if (!TryRetain())
        {
            ThrowDisposed();
        }

        return this;
    }

    /// <summary>
    /// Adds one reference while the owner holds one at least: false, nothing changed, once its count reached zero. For an
    /// owner another thread may let go of meanwhile, a cache's, which a reader then takes no reference of rather than
    /// failing; never so for a pooled owner, which a rental may count again from one. <see cref="Retain"/> is the same
    /// step for a caller that must hold a reference, and throws where this says false.
    /// </summary>
    /// <returns>Whether the reference was added.</returns>
    internal bool TryRetain()
    {
        int count = Volatile.Read(ref _refCount);
        while (count > 0)
        {
            int seen = Interlocked.CompareExchange(ref _refCount, count + 1, count);
            if (seen == count)
            {
                return true;
            }

            count = seen;
        }

        return false;
    }

    /// <summary>Removes one reference, freeing the memory when the last one goes.</summary>
    /// <exception cref="ObjectDisposedException">
    /// The count was already zero: the caller released a reference it did not hold.
    /// </exception>
    public void Release()
    {
        int updated = Interlocked.Decrement(ref _refCount);

        if (updated == 0)
        {
            FreeCore();
            return;
        }

        if (updated < 0)
        {
            Interlocked.Increment(ref _refCount);
            ThrowDisposed();
        }
    }

    /// <summary>
    /// Drops the initial reference created with this owner. Calling it more than once does nothing
    /// after the first call, but for an owner that goes back to a pool.
    /// </summary>
    /// <exception cref="ObjectDisposedException">A pooled owner is disposed a second time.</exception>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeGuard, 1) != 0)
        {
            if (IsRecycled)
            {
                ThrowDisposedTwice();
            }

            return;
        }

        Release();
    }

    /// <summary>Whether a release gives this owner back to a pool, to serve another rental.</summary>
    private protected virtual bool IsRecycled => false;

    /// <summary>
    /// Releases the underlying memory. Called exactly once, on the transition to reference count
    /// zero, on the thread of the last release.
    /// </summary>
    protected abstract void FreeCore();

    /// <summary>
    /// Resets the count to 1 when a pooled owner is handed out again.
    /// </summary>
    /// <remarks>Only the pool calls this, and only on an owner it has exclusively popped from a
    /// bucket, so no other thread can hold a reference at that moment.</remarks>
    private protected void ResetRefCount()
    {
        Volatile.Write(ref _disposeGuard, 0);
        Volatile.Write(ref _refCount, 1);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    [DoesNotReturn]
    private void ThrowDisposed() =>
        throw new ObjectDisposedException(
            GetType().Name,
            "The segment owner's reference count already reached zero; its memory has been " +
            "released. Retain() a buffer before handing it to code that outlives the batch.");

    [MethodImpl(MethodImplOptions.NoInlining)]
    [DoesNotReturn]
    private void ThrowDisposedTwice() =>
        throw new ObjectDisposedException(
            GetType().Name,
            "A pooled segment owner was disposed twice; its block goes back to the pool at the " +
            "first call and may already serve another rental.");
}
