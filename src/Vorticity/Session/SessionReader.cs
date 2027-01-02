using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Buffers;
using Vorticity.IO;
using Vorticity.Serialization.Schemas;

namespace Vorticity;

/// <summary>
/// A file's reader as its session sees it: every request waits on the session's bound on reads in
/// flight, and every segment passes through the session's cache.
/// </summary>
/// <remarks>
/// Only a reader that does I/O is wrapped: memory and a mapping have nothing to bound or to cache. The regions of an
/// index's runs its reader names go on to the reader it wraps, which may keep them.
/// </remarks>
internal sealed class SessionReader : ISegmentReader, Indexes.IIndexRegionReader
{
    private readonly ISegmentReader _inner;
    private readonly SemaphoreSlim _gate;
    private readonly SegmentCache? _cache;

    // What its segments are kept under in the cache: the store's reader, under the synopsis cache's, whose regions are the
    // same bytes. A store's reader equals another of the same object, so that a read of an object with no open of it, whose
    // readers are its own and a synopsis cache's made for it, finds what the reads before it kept.
    private readonly ISegmentReader _key;

    private SessionReader(ISegmentReader inner, SemaphoreSlim gate, SegmentCache? cache)
    {
        _inner = inner;
        _gate = gate;
        _cache = cache;
        _key = inner is SynopsisCacheReader cached ? cached.Inner : inner;
    }

    /// <summary>Whether a read costs no round trip: the reader's under the session's, which a scan reads ahead or along by.</summary>
    bool ISegmentReader.CostsNoRoundTrip => _inner.CostsNoRoundTrip;

    internal static ISegmentReader Wrap(ISegmentReader inner, VortexSession session) =>
        inner is MemorySegmentSource or MemoryMappedSegmentSource or SessionReader
            ? inner
            : new SessionReader(inner, session.ReadGate, session.Options.ReadCache);

    /// <summary>
    /// The bytes of a cache that keeps what a question reads ahead until its lanes come to it, at the least: twice what it
    /// reads ahead at once. A smaller one lets it go to what the question reads meanwhile, and the store is asked twice.
    /// </summary>
    private const long LeastKeeping = 2 * Aggregating.AggregationEngine.ReadAheadTarget;

    /// <summary>Whether what <paramref name="reader"/> reads of a store now is kept in the session's cache for the read after it.</summary>
    internal static bool Keeps(ISegmentReader reader) =>
        reader is SessionReader { _cache: { CapacityBytes: >= LeastKeeping } } && !reader.CostsNoRoundTrip && !SegmentCache.Passing;

    /// <summary>Whether the session's cache holds the segment <paramref name="spec"/> of <paramref name="reader"/>; false for a reader with none.</summary>
    internal static bool Holds(ISegmentReader reader, in SegmentSpec spec) =>
        reader is SessionReader { _cache: { } cache } session && cache.Holds(session._key, (long)spec.Offset, (int)spec.Length);

    /// <summary>The bytes of the slots of <paramref name="requests"/> not filled, whose segments the session's cache does not hold for <paramref name="reader"/>.</summary>
    internal static long Unheld(ISegmentReader reader, SegmentRequestSet requests)
    {
        long bytes = 0;
        for (int slot = 0; slot < requests.Count; slot++)
        {
            if (!requests.IsFilled(slot))
            {
                SegmentSpec spec = requests.GetSpec(slot);
                bytes += Holds(reader, in spec) ? 0 : spec.Length;
            }
        }

        return bytes;
    }

    /// <summary>What the bytes <paramref name="reader"/> reads are kept under in a cache.</summary>
    internal static object KeyOf(ISegmentReader reader) => reader is SessionReader session ? session._key : reader;

    /// <summary>The store's reader under the session's, and under the synopsis cache's when there is one.</summary>
    internal static ISegmentReader Unwrap(ISegmentReader reader)
    {
        ISegmentReader under = reader is SessionReader session ? session._inner : reader;
        return under is SynopsisCacheReader cached ? cached.Inner : under;
    }

    public ValueTask<long> GetLengthAsync(CancellationToken cancellationToken) => _inner.GetLengthAsync(cancellationToken);

    [AsyncMethodBuilder(typeof(Execution.KeptAsyncMethodBuilder<>))]
    public async ValueTask<SegmentOwner> ReadAsync(SegmentSpec spec, CancellationToken cancellationToken)
    {
        if (_cache is not null && _cache.TryGet(_key, (long)spec.Offset, (int)spec.Length, out SegmentOwner cached, out VortexBuffer view))
        {
            return Slice(cached, view);
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        SegmentOwner owner;
        try
        {
            owner = await _inner.ReadAsync(spec, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        if (_cache is not null && !SegmentCache.Passing)
        {
            _cache.Add(_key, (long)spec.Offset, owner, owner.Buffer);
        }

        return owner;
    }

    public ValueTask ReadManyAsync(SegmentRequestSet requests, CancellationToken cancellationToken) =>
        ReadSetAsync(requests, default, cancellationToken);

    public ValueTask ReadRegionsAsync(SegmentRequestSet requests, ReadOnlyMemory<Indexes.IndexSegment> regions, CancellationToken cancellationToken) =>
        ReadSetAsync(requests, regions, cancellationToken);

    /// <summary>Reads <paramref name="requests"/>, its slot <c>i</c> the index region <paramref name="regions"/>[i] where there is one.</summary>
    [AsyncMethodBuilder(typeof(Execution.KeptAsyncMethodBuilder))]
    private async ValueTask ReadSetAsync(SegmentRequestSet requests, ReadOnlyMemory<Indexes.IndexSegment> regions, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(requests);
        if (requests.IsPopulated)
        {
            return;
        }

        // Only what the source reads goes into the cache: a slot filled before the read comes from
        // memory the caller holds, a segment its scan kept or the tail its file read, and a slot
        // the cache fills is in it already.
        Block<bool> held = default;
        try
        {
            if (_cache is not null)
            {
                // Every slot held already or served by the cache, looked up under one taking of its lock: nothing is left
                // to read, so no permit of the reads in flight is taken and no reader below walks the set. A warm
                // question's sets are all such.
                if (_cache.Fill(_key, requests))
                {
                    requests.Complete();
                    return;
                }

                for (int slot = 0; slot < requests.Count; slot++)
                {
                    if (requests.IsFilled(slot))
                    {
                        if (held.IsDefault)
                        {
                            // One mark per slot, all clear.
                            held = Blocks.RentCleared<bool>(requests.Count);
                        }

                        held[slot] = true;
                    }
                }
            }

            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (regions.IsEmpty)
                {
                    await _inner.ReadManyAsync(requests, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await Indexes.IndexRegionReads.ReadRegionsAsync(_inner, requests, regions, cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                _gate.Release();
            }

            if (_cache is not null && !SegmentCache.Passing)
            {
                for (int slot = 0; slot < requests.Count; slot++)
                {
                    if (held.IsDefault || !held[slot])
                    {
                        _cache.Add(_key, (long)requests.GetSpec(slot).Offset, requests.GetOwner(slot), requests.GetBuffer(slot));
                    }
                }
            }
        }
        finally
        {
            Blocks.Return(held);
        }
    }

    [AsyncMethodBuilder(typeof(Execution.KeptAsyncMethodBuilder<>))]
    public async ValueTask<SegmentOwner> ReadRangeAsync(long offset, int length, int alignment, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await _inner.ReadRangeAsync(offset, length, alignment, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public ValueTask DisposeAsync()
    {
        _cache?.Evict(_key);
        return _inner.DisposeAsync();
    }

    private static SegmentOwner Slice(SegmentOwner cached, VortexBuffer view)
    {
        try
        {
            return new SliceSegmentOwner(cached, view);
        }
        finally
        {
            cached.Release();
        }
    }
}
