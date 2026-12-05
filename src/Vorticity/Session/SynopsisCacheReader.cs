using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Buffers;
using Vorticity.Indexes;
using Vorticity.IO;
using Vorticity.Serialization.Schemas;

namespace Vorticity;

/// <summary>
/// An object's reader through a <see cref="SynopsisCache"/>: a region its table of contents declares, with a
/// checksum, or a page or a segment of an index's run whose reader names it with its checksum, comes from the
/// disk when the cache holds it, and goes into the cache when the store sends it. Every other read, its data and
/// its footer, does so too when the cache keeps data segments (<see cref="SynopsisCache.DataCapacityBytes"/>), and
/// goes to the store untouched otherwise.
/// </summary>
/// <remarks>
/// Readers that miss the same region or segment at once wait for one read of it. A request set whose regions another
/// reader is fetching reads the rest beside that read, so the wait costs no round trip of its own.
/// </remarks>
internal sealed class SynopsisCacheReader : ISegmentReader, IIndexRegionReader, IKeptRanges
{
    private readonly ISegmentReader _inner;
    private readonly SynopsisCache _cache;
    private readonly UInt128 _uid;
    private readonly IReadOnlyDictionary<(ulong Offset, uint Length), IndexSegment> _regions;

    private SynopsisCacheReader(ISegmentReader inner, SynopsisCache cache, UInt128 uid, IReadOnlyDictionary<(ulong, uint), IndexSegment> regions)
    {
        _inner = inner;
        _cache = cache;
        _uid = uid;
        _regions = regions;
    }

    /// <summary>
    /// <paramref name="inner"/> through <paramref name="cache"/> for the regions <paramref name="contents"/>
    /// declares, and for the object's other segments when the cache keeps data; <paramref name="inner"/> itself
    /// without a cache, an object's uid, or anything the cache would keep of it.
    /// </summary>
    /// <param name="inner">
    /// The store's reader of a plain object: a sealed one's reader keeps its frames in the cache itself, as the store holds
    /// them (<see cref="SealedSynopsisCache"/>), and never hands it plaintext.
    /// </param>
    /// <param name="cache">The session's cache, or null.</param>
    /// <param name="uid">The object's uid.</param>
    /// <param name="contents">The object's table of contents, or null when it has none.</param>
    internal static ISegmentReader Over(ISegmentReader inner, SynopsisCache? cache, UInt128 uid, ObjectContents? contents)
    {
        if (cache is null || uid == UInt128.Zero)
        {
            return inner;
        }

        IReadOnlyDictionary<(ulong, uint), IndexSegment> regions = contents?.DeclaredRegions ?? NoRegions;
        return regions.Count == 0 && !cache.KeepsData ? inner : new SynopsisCacheReader(inner, cache, uid, regions);
    }

    private static readonly IReadOnlyDictionary<(ulong, uint), IndexSegment> NoRegions = new Dictionary<(ulong, uint), IndexSegment>();

    /// <summary>The store's reader under the cache's.</summary>
    internal ISegmentReader Inner => _inner;

    /// <summary>What the store's reader reads first of the object's tail.</summary>
    public int TailReadSize => _inner.TailReadSize;

    public ValueTask<long> GetLengthAsync(CancellationToken cancellationToken) => _inner.GetLengthAsync(cancellationToken);

    public ValueTask<SegmentOwner> ReadRangeAsync(long offset, int length, int alignment, CancellationToken cancellationToken) =>
        _cache.KeepsData && length > 0 && offset >= 0 && alignment > 0
            ? ReadDataAsync(
                new IndexSegment((ulong)offset, (uint)length, (byte)BitOperations.Log2((uint)alignment)), default, alignment, cancellationToken)
            : _inner.ReadRangeAsync(offset, length, alignment, cancellationToken);

    [AsyncMethodBuilder(typeof(Execution.KeptAsyncMethodBuilder<>))]
    public async ValueTask<SegmentOwner> ReadAsync(SegmentSpec spec, CancellationToken cancellationToken)
    {
        if (!_regions.TryGetValue((spec.Offset, spec.Length), out IndexSegment region))
        {
            return _cache.KeepsData && spec.Length > 0
                ? await ReadDataAsync(DataOf(spec), spec, alignment: 0, cancellationToken).ConfigureAwait(false)
                : await _inner.ReadAsync(spec, cancellationToken).ConfigureAwait(false);
        }

        _cache.Asked?.Invoke(_uid, region);
        for (bool waited = false; ; waited = true)
        {
            if (await _cache.ReadAsync(_uid, region).ConfigureAwait(false) is { } cached)
            {
                return cached;
            }

            if (!_cache.TryBeginRead(_uid, region, out TaskCompletionSource? mine, out Task? theirs) && !waited)
            {
#pragma warning disable VSTHRD003
                await theirs!.WaitAsync(cancellationToken).ConfigureAwait(false);
#pragma warning restore VSTHRD003
                continue;
            }

            try
            {
                SegmentOwner owner = await _inner.ReadAsync(spec, cancellationToken).ConfigureAwait(false);
                _cache.Admit(_uid, region, owner, owner.Buffer);
                return owner;
            }
            finally
            {
                if (mine is not null)
                {
                    _cache.EndRead(_uid, region, mine);
                }
            }
        }
    }

    /// <summary>
    /// A data segment from the disk when the cache holds it; otherwise read from the store, as the segment
    /// <paramref name="spec"/> names, or as a range of <paramref name="alignment"/> when that is positive, once for the
    /// readers that miss it at once, and handed to the cache.
    /// </summary>
    [AsyncMethodBuilder(typeof(Execution.KeptAsyncMethodBuilder<>))]
    private async ValueTask<SegmentOwner> ReadDataAsync(IndexSegment segment, SegmentSpec spec, int alignment, CancellationToken cancellationToken)
    {
        for (bool waited = false; ; waited = true)
        {
            if (await _cache.ReadDataAsync(_uid, segment, MemoryAccount.Kept).ConfigureAwait(false) is { } cached)
            {
                return cached;
            }

            if (!_cache.TryBeginReadData(_uid, segment, out TaskCompletionSource? mine, out Task? theirs) && !waited)
            {
#pragma warning disable VSTHRD003
                await theirs!.WaitAsync(cancellationToken).ConfigureAwait(false);
#pragma warning restore VSTHRD003
                continue;
            }

            try
            {
                SegmentOwner owner = alignment > 0
                    ? await _inner.ReadRangeAsync((long)segment.Offset, (int)segment.Length, alignment, cancellationToken).ConfigureAwait(false)
                    : await _inner.ReadAsync(spec, cancellationToken).ConfigureAwait(false);
                _cache.AdmitData(_uid, segment, owner, owner.Buffer);
                return owner;
            }
            finally
            {
                if (mine is not null)
                {
                    _cache.EndReadData(_uid, segment, mine);
                }
            }
        }
    }

    /// <summary>A segment of the object's other than its regions, as the cache keeps it: its place, its length, its alignment, no checksum.</summary>
    private static IndexSegment DataOf(SegmentSpec spec) => new IndexSegment(spec.Offset, spec.Length, spec.AlignmentExponent);

    /// <summary>Whether the cache holds the region or the data segment <c>[offset, offset + length)</c> names, without reading it.</summary>
    public bool Keeps(long offset, int length, int alignment)
    {
        if (offset < 0 || length <= 0)
        {
            return length == 0;
        }

        if (_regions.TryGetValue(((ulong)offset, (uint)length), out IndexSegment region))
        {
            return _cache.Holds(_uid, region);
        }

        return _cache.KeepsData && _cache.HoldsData(_uid, new IndexSegment((ulong)offset, (uint)length, (byte)BitOperations.Log2((uint)Math.Max(alignment, 1))));
    }

    public ValueTask ReadManyAsync(SegmentRequestSet requests, CancellationToken cancellationToken) =>
        ReadSetAsync(requests, default, cancellationToken);

    /// <summary>
    /// As <see cref="ReadManyAsync"/>, the regions of an index's runs among the slots kept as those the contents declare:
    /// a lookup of an identifier asked the store for its fence page and its runs' segments at every question, a round
    /// trip each, where the directory before them came from the disk.
    /// </summary>
    public ValueTask ReadRegionsAsync(SegmentRequestSet requests, ReadOnlyMemory<IndexSegment> regions, CancellationToken cancellationToken) =>
        ReadSetAsync(requests, regions, cancellationToken);

    /// <summary>
    /// The region slot <paramref name="slot"/> of a set reads, which the cache keeps: one the contents declare, or the
    /// index region <paramref name="named"/> gives the slot, at its place, with a checksum; or, when the cache keeps data,
    /// the slot's segment as a data segment, which <paramref name="data"/> then says.
    /// </summary>
    private bool TryKept(SegmentSpec spec, int slot, ReadOnlyMemory<IndexSegment> named, out IndexSegment region, out bool data)
    {
        data = false;
        if (_regions.TryGetValue((spec.Offset, spec.Length), out region))
        {
            return true;
        }

        region = slot < named.Length ? named.Span[slot] : default;
        if (region.Checksum is not null && region.Offset == spec.Offset && region.Length == spec.Length)
        {
            return true;
        }

        data = _cache.KeepsData && spec.Length > 0;
        region = data ? DataOf(spec) : default;
        return data;
    }

    // The owner of the memory the region lies in and its view, with no owner made for the region alone: what a set takes.
    private ValueTask<SynopsisCache.CachedView> ReadKeptAsync(IndexSegment region, bool data, MemoryAccount account) =>
        data ? _cache.ReadDataViewAsync(_uid, region, account) : _cache.ReadViewAsync(_uid, region);

    private bool TryBeginRead(IndexSegment region, bool data, out TaskCompletionSource? mine, out Task? theirs) =>
        data ? _cache.TryBeginReadData(_uid, region, out mine, out theirs) : _cache.TryBeginRead(_uid, region, out mine, out theirs);

    private void EndRead(IndexSegment region, bool data, TaskCompletionSource mine)
    {
        if (data)
        {
            _cache.EndReadData(_uid, region, mine);
        }
        else
        {
            _cache.EndRead(_uid, region, mine);
        }
    }

    /// <summary>Reads <paramref name="requests"/>, its slot <c>i</c> the index region <paramref name="named"/>[i] where there is one.</summary>
    /// <remarks>Its state is pooled: every read of an object a dataset opened goes through it, the data's too.</remarks>
    [AsyncMethodBuilder(typeof(Execution.KeptAsyncMethodBuilder))]
    private async ValueTask ReadSetAsync(SegmentRequestSet requests, ReadOnlyMemory<IndexSegment> named, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(requests);
        if (requests.IsPopulated)
        {
            return;
        }

        // The regions kept: those the disk holds fill their slots, those another reader is fetching are waited
        // for, and this reader fetches the rest; the list of those made at the first, a set the cache serves whole
        // making none.
        List<(int Slot, IndexSegment Region, bool Data, TaskCompletionSource Mine)>? mine = null;
        List<(int Slot, IndexSegment Region, bool Data, Task Theirs)>? waited = null;
        try
        {
            for (int slot = 0; slot < requests.Count; slot++)
            {
                SegmentSpec spec = requests.GetSpec(slot);
                if (requests.IsFilled(slot) || !TryKept(spec, slot, named, out IndexSegment region, out bool data))
                {
                    continue;
                }

                if (!data)
                {
                    _cache.Asked?.Invoke(_uid, region);
                }

                if (await ReadKeptAsync(region, data, requests.Account).ConfigureAwait(false) is { Owner: { } cached } kept)
                {
                    requests.SetRetainedResult(slot, cached, kept.Buffer);
                    requests.NoteCacheHit();
                }
                else if (TryBeginRead(region, data, out TaskCompletionSource? reading, out Task? theirs))
                {
                    (mine ??= []).Add((slot, region, data, reading!));
                }
                else
                {
                    (waited ??= []).Add((slot, region, data, theirs!));
                }
            }

            if (waited is null)
            {
                await _inner.ReadManyAsync(requests, cancellationToken).ConfigureAwait(false);
                if (mine is not null)
                {
                    Release(mine, requests, null);
                }
            }
            else
            {
                await ReadBesideAsync(requests, waited, mine ??= [], cancellationToken).ConfigureAwait(false);
            }
        }
        catch
        {
            requests.AbandonPending();
            throw;
        }
        finally
        {
            if (mine is not null)
            {
                foreach ((_, IndexSegment region, bool data, TaskCompletionSource reading) in mine)
                {
                    EndRead(region, data, reading);
                }
            }
        }
    }

    /// <summary>
    /// Hands the regions this reader fetched, <paramref name="mine"/>, to the cache, and lets the readers that wait for them
    /// go; <paramref name="mine"/> is emptied. <paramref name="read"/> is the set they were read in, its slot of each the
    /// one <paramref name="placed"/> gives it, or its own slot without.
    /// </summary>
    private void Release(
        List<(int Slot, IndexSegment Region, bool Data, TaskCompletionSource Mine)> mine, SegmentRequestSet read, List<(int Slot, int Own)>? placed)
    {
        // Both lists follow the slots in order, mine's among placed's: one pass finds each, where a search of placed for each
        // of mine cost the square of a set's regions.
        int p = 0;
        foreach ((int slot, IndexSegment region, bool data, _) in mine)
        {
            int at = slot;
            if (placed is not null)
            {
                while (p < placed.Count && placed[p].Slot < slot)
                {
                    p++;
                }

                if (p < placed.Count && placed[p].Slot == slot)
                {
                    at = placed[p].Own;
                }
            }

            if (data)
            {
                _cache.AdmitData(_uid, region, read.GetOwner(at), read.GetBuffer(at));
            }
            else
            {
                _cache.Admit(_uid, region, read.GetOwner(at), read.GetBuffer(at));
            }
        }

        foreach ((_, IndexSegment region, bool data, TaskCompletionSource reading) in mine)
        {
            EndRead(region, data, reading);
        }

        mine.Clear();
    }

    /// <summary>
    /// Reads the slots of <paramref name="requests"/> no other reader is fetching in a set of their own, beside
    /// the reads <paramref name="waited"/> waits for, and releases the regions it fetched for others, <paramref name="mine"/>,
    /// before it waits; then those slots from the disk, or from the store when the other read did not leave them there.
    /// </summary>
    /// <remarks>
    /// A reader that waited for another's regions before releasing its own could wait on one that waits on it: two lanes
    /// whose sets cross, each fetching a region the other asks, waited for each other for good.
    /// </remarks>
    private async ValueTask ReadBesideAsync(
        SegmentRequestSet requests, List<(int Slot, IndexSegment Region, bool Data, Task Theirs)> waited,
        List<(int Slot, IndexSegment Region, bool Data, TaskCompletionSource Mine)> mine, CancellationToken cancellationToken)
    {
        HashSet<int> theirs = [];
        Task[] others = new Task[waited.Count];
        for (int i = 0; i < waited.Count; i++)
        {
            theirs.Add(waited[i].Slot);
            others[i] = waited[i].Theirs;
        }

        using SegmentRequestSet own = new SegmentRequestSet { Account = requests.Account };
        List<(int Slot, int Own)> placed = [];
        for (int slot = 0; slot < requests.Count; slot++)
        {
            if (!requests.IsFilled(slot) && !theirs.Contains(slot))
            {
                placed.Add((slot, own.Add(requests.GetSpec(slot))));
            }
        }

        // This read's own segments first, while the reads it waits for go on: they are in flight already.
        if (placed.Count > 0)
        {
            await _inner.ReadManyAsync(own, cancellationToken).ConfigureAwait(false);
        }

        foreach ((int slot, int at) in placed)
        {
            requests.SetSharedResult(slot, own.GetOwner(at), own.GetBuffer(at));
        }

        Release(mine, own, placed);
        await Task.WhenAll(others).WaitAsync(cancellationToken).ConfigureAwait(false);

        using SegmentRequestSet late = new SegmentRequestSet { Account = requests.Account };
        List<(int Slot, int Late)> missed = [];
        foreach ((int slot, IndexSegment region, bool data, _) in waited)
        {
            if (await ReadKeptAsync(region, data, requests.Account).ConfigureAwait(false) is { Owner: { } cached } kept)
            {
                requests.SetRetainedResult(slot, cached, kept.Buffer);
                requests.NoteCacheHit();
            }
            else
            {
                missed.Add((slot, late.Add(requests.GetSpec(slot))));
            }
        }

        if (missed.Count > 0)
        {
            await _inner.ReadManyAsync(late, cancellationToken).ConfigureAwait(false);
            foreach ((int slot, int at) in missed)
            {
                requests.SetSharedResult(slot, late.GetOwner(at), late.GetBuffer(at));
            }
        }

        requests.Complete();
    }

    public ValueTask DisposeAsync() => _inner.DisposeAsync();
}
