using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.File;
using Vorticity.IO;

namespace Vorticity.Dataset;

/// <summary>
/// Keeps a bounded number of the dataset's data objects open, saving the tail read and footer parse
/// an open costs. Leases are reference-counted, since two scans may hold the same object and one of
/// them finishing must not close the file the other is reading. Opens run outside the gate, side by
/// side for different objects, and a rent that finds its object being opened waits for that open
/// rather than starting another.
/// </summary>
/// <remarks>
/// The gate is a lock held for the dictionaries' work alone, never across an await: opens and closes
/// run outside it. Every rent and return of every question takes it, some 30 s of waiting in a 15 s run
/// at 32 clients when it was a semaphore, waited for asynchronously by those and synchronously by
/// <see cref="Holds"/>, whose blocked threads could hold up the continuation of the waiter the
/// semaphore had passed to (2026-11-08).
/// </remarks>
internal sealed class ObjectCache : IAsyncDisposable
{
    /// <summary>
    /// What an open object keeps besides the tail it read, per byte of its footer: its layout, types, statistics and zone
    /// maps, parsed as questions ask them. Measured at 5 to 7 (2026-11-10): 14.2 KB for a footer of 2.9 KB, 27 KB for one
    /// of 3.9 KB.
    /// </summary>
    internal const int ParsedPerFooterByte = 6;

    private readonly IObjectStore _store;
    private readonly int _capacity;

    // What the open objects may weigh that the cache keeps whatever the registry of kept memory asks.
    private readonly long _floorBytes;
    private readonly VortexSession _session;
    private readonly Lock _gate = new Lock();
    private readonly Dictionary<string, Held> _open = new Dictionary<string, Held>(StringComparer.Ordinal);
    private readonly Dictionary<string, Task<Held>> _opening = new Dictionary<string, Task<Held>>(StringComparer.Ordinal);
    // The objects no lease holds, oldest first: linked through the objects themselves, so that one going idle makes no node.
    private Held? _idleOldest;
    private Held? _idleNewest;
    private int _idleCount;
    // What the open objects weigh (Held.Weight), leased or idle.
    private long _heldBytes;
    private bool _disposed;

    // The closes an eviction started without waiting for them, awaited as the cache is disposed.
    private readonly List<Task> _closing = [];

    // The turn of the registry's slow timer under way: an object that goes idle in it carries it.
    private int _turn;

    // The bytes of an object up to which a read of its rows opens it whole (WholeBytesUnder).
    private readonly long _wholeBytes;

    /// <summary>A cache of <paramref name="capacity"/> open objects at most, which keeps <paramref name="floorBytes"/> of them whatever the registry asks.</summary>
    internal ObjectCache(
        IObjectStore store, int capacity, VortexSession? session = null, long floorBytes = 0, long wholeBytes = 0, PageCache? pages = null)
    {
        _store = store;
        _capacity = Math.Max(1, capacity);
        _floorBytes = Math.Max(0, floorBytes);
        _session = session ?? VortexSession.Default;
        _wholeBytes = wholeBytes;
        _pages = pages;
    }

    // The handle's pages, which the vectors and counts a commit retired leave by the same rule as the views it retired.
    private readonly PageCache? _pages;

    // The pages a commit of the handle retired that a read or a lease of an earlier version may still ask for, each with
    // the version that retired it.
    private readonly List<(PageReference Page, ulong Version)> _retiredPages = [];

    /// <summary>
    /// Lets go of the pages <paramref name="pages"/> name, the deletion vectors and the counts of deleted rows the commit
    /// of <paramref name="version"/> made by this handle wrote anew or took out with their objects, as
    /// <see cref="RetireAsync"/> lets go of the views it retired: at once when no read or lease of an earlier version is
    /// under way, else as the last of them ends.
    /// </summary>
    /// <remarks>
    /// The handle keeps each vector it writes, so that its next reads of the object ask the store for nothing, and nothing
    /// else let go of it: 12 848 such pages, 54 MB, after 10 000 operations of the churn, the registry not passing in
    /// the run (2026-12-07).
    /// </remarks>
    internal void RetirePages(IReadOnlyList<PageReference> pages, ulong version)
    {
        if (_pages is null || pages.Count == 0)
        {
            return;
        }

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            bool older = LentBefore(version);
            foreach (PageReference page in pages)
            {
                if (older)
                {
                    _retiredPages.Add((page, version));
                    DatasetTelemetry.RetiredHeld(1);
                }
                else
                {
                    _pages.Forget(page);
                }
            }
        }
    }

    /// <summary>The reads the session holds in flight at once, at least one: the opens a walk starts side by side.</summary>
    internal int ReadsAtOnce => Math.Max(1, _session.Options.MaxConcurrentReads);

    /// <summary>
    /// The bytes of an object up to which a read of its rows opens it whole, where requests cost what
    /// <paramref name="profile"/> says: the tail an open reads, and the gap the profile reads two ranges across as one. A
    /// read of rows asks for the tail, then for the data ahead of it. An object that goes past the tail by no more than
    /// that gap costs less read whole than a second request: 320 KiB at the remote tier, and no more than the tail
    /// in memory, where a request costs nothing.
    /// </summary>
    internal static long WholeBytesUnder(CostProfile profile) => VortexOpenOptions.DefaultInitialReadBytes + (long)profile.JoinedGap;

    /// <summary>What the open objects weigh, leased or idle (<see cref="Held.Weight"/>).</summary>
    internal long HeldBytes
    {
        get
        {
            lock (_gate)
            {
                return _heldBytes;
            }
        }
    }

    /// <summary>
    /// How a data object opens. An object is written once and never appended to, so an end that does
    /// not parse is a corrupt object, not a torn append with a whole version before it to walk back to.
    /// </summary>
    internal static VortexOpenOptions OpenOptions { get; } = new VortexOpenOptions { TornTail = VortexTornTailPolicy.Refuse };

    /// <summary>The entries the handle's walks parsed, shared by every version that holds their pages.</summary>
    internal EntryMemo Entries { get; } = new EntryMemo();

    /// <summary>How many open objects a lease holds: none once every read has given its objects back.</summary>
    internal int Leased => _open.Count - _idleCount;

    /// <summary>The objects open now, leased or idle.</summary>
    internal int Count
    {
        get
        {
            lock (_gate)
            {
                return _open.Count;
            }
        }
    }

    /// <summary>
    /// <see cref="OpenOptions"/> with the index fragments an object's entry names, which the dataset
    /// vouches for: they come from its commits, sealed whole when it is encrypted, and a session that
    /// refuses plaintext opens no other.
    /// </summary>
    internal static VortexOpenOptions OpenOptionsWith(List<ReadOnlyMemory<byte>> fragments) =>
        fragments.Count == 0
            ? OpenOptions
            : OpenOptions with { Read = new VortexReadOptions { IndexFragments = fragments, IndexFragmentsAuthenticated = true } };

    /// <summary>
    /// <see cref="OpenOptionsWith"/>, with the footer's length when the entry records one: the open
    /// then reads the object's footer in one request where it would take two. An object of
    /// <paramref name="wholeBytes"/> at most is read whole, its rows with its footer.
    /// </summary>
    internal static VortexOpenOptions OpenOptionsOf(ObjectEntry entry, List<ReadOnlyMemory<byte>> fragments, long wholeBytes = 0)
    {
        VortexOpenOptions options = OpenOptionsWith(fragments);
        if (entry.Bytes > VortexOpenOptions.DefaultInitialReadBytes && entry.Bytes <= Math.Min(wholeBytes, int.MaxValue))
        {
            return options with { InitialReadBytes = (int)entry.Bytes };
        }

        return entry.FooterBytes > 0
            ? options with { InitialReadBytes = (int)Math.Min(entry.FooterBytes, int.MaxValue) }
            : options;
    }

    /// <summary>How many rents were answered without opening anything.</summary>
    internal long Hits { get; private set; }

    /// <summary>How many rents had to open the object.</summary>
    internal long Misses { get; private set; }

    /// <summary>
    /// Opens an object with the index fragments its entry names, or hands back the handle already
    /// open on that view of it.
    /// The caller disposes the lease when it is done reading. A caller that will read the object's rows says so
    /// (<paramref name="rows"/>): an open then reads whole an object that goes little past its tail
    /// (<see cref="WholeBytesUnder"/>), where the rows would cost a second request. An object open already is handed
    /// back as it is.
    /// </summary>
    internal async ValueTask<ObjectLease> RentAsync(
        ObjectEntry entry, CommitPageSource pages, CancellationToken cancellationToken, bool rows = false)
    {
        string handle = HandleOf(entry);
        ulong version = pages.Reading;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TaskCompletionSource<Held>? mine = null;
            Task<Held>? theirs;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_open.TryGetValue(handle, out Held? held))
                {
                    Hits++;
                    held.Leases++;
                    Lent(version);
                    if (held.IsIdle)
                    {
                        Unidle(held);
                    }

                    return new ObjectLease(this, held, cached: true, version);
                }

                if (!_opening.TryGetValue(handle, out theirs))
                {
                    Misses++;
                    mine = new TaskCompletionSource<Held>(TaskCreationOptions.RunContinuationsAsynchronously);
                    _opening[handle] = mine.Task;
                }
            }

            if (mine is not null)
            {
                return await OpenAsync(entry, pages, handle, mine, rows, version, cancellationToken).ConfigureAwait(false);
            }

            // Another rent is opening this object, and shares it once open. An open cancelled by its
            // own caller is not this rent's failure: it tries again, as it does once the object is open.
            Task<Held> shared = theirs!.WaitAsync(cancellationToken);
            await ((Task)shared).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            cancellationToken.ThrowIfCancellationRequested();
            if (shared.IsFaulted)
            {
                await shared.ConfigureAwait(false);
            }
        }
    }

    /// <summary>Opens an object outside the gate, then publishes it to the rents waiting on it.</summary>
    private async ValueTask<ObjectLease> OpenAsync(
        ObjectEntry entry, CommitPageSource pages, string handle, TaskCompletionSource<Held> opening, bool rows, ulong version, CancellationToken cancellationToken)
    {
        Held held;
        try
        {
            held = await OpenHeldAsync(entry, pages, handle, rows, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception failure)
        {
            lock (_gate)
            {
                _opening.Remove(handle);
            }

            // Called off by its caller, the open is cancelled for the rents that share it, which try again; failed, it fails them.
            if (failure is OperationCanceledException cancelled)
            {
                opening.TrySetCanceled(cancelled.CancellationToken);
            }
            else
            {
                opening.TrySetException(failure);
            }

            throw;
        }

        bool disposed;
        lock (_gate)
        {
            _opening.Remove(handle);
            disposed = _disposed;
            if (!disposed)
            {
                // No eviction here, only at a return: a walk that rents the objects in the same
                // order every time would close, at each open, the idle object it rents next.
                _open[handle] = held;
                _heldBytes += held.Weight;
                Lent(version);
            }
        }

        if (disposed)
        {
            await CloseAsync(held).ConfigureAwait(false);
            ObjectDisposedException closed = new ObjectDisposedException(nameof(ObjectCache));
            opening.TrySetException(closed);
            throw closed;
        }

        opening.TrySetResult(held);
        return new ObjectLease(this, held, cached: false, version);
    }

    /// <summary>
    /// The table of contents <paramref name="file"/> holds itself (<see cref="Indexes.ObjectContents.MetadataKey"/>), read
    /// from the bytes its open brought; null when it holds none, or none this library reads. A question does not ask for
    /// it: it reads a small object through its open. What sums an object's counts or verifies its indexes does.
    /// </summary>
    internal static async ValueTask<Indexes.ObjectContents?> ContentsInAsync(VortexFile file, CancellationToken cancellationToken)
    {
        if (!file.TryGetMetadataIndex(Indexes.ObjectContents.MetadataKeyUtf8, out int index))
        {
            return null;
        }

        Vorticity.Buffers.SegmentOwner owner = await file.ReadMetadataAsync(index, cancellationToken).ConfigureAwait(false);
        try
        {
            Indexes.ObjectContents? contents = Indexes.ObjectContents.From(owner.Buffer.Span);
            if (contents is null)
            {
                // The table names its schema by a hash this process has not met: the file's own, which its dtype gives.
                Indexes.SchemaInterns.Intern(Vorticity.Types.Serialization.DTypeFlatBuffers.Serialize(file.DType));
                contents = Indexes.ObjectContents.From(owner.Buffer.Span);
            }

            return contents;
        }
        finally
        {
            owner.Release();
        }
    }

    /// <summary>Opens an object with the index fragments its entry names, leased once to the caller.</summary>
    private async ValueTask<Held> OpenHeldAsync(ObjectEntry entry, CommitPageSource pages, string handle, bool rows, CancellationToken cancellationToken)
    {
        // A fragment whose bytes are not what its reference says is left out rather than fatal: an
        // index claims nothing it cannot prove, and the object answers exactly without it. A missing
        // commit object is not that -- the version is gone, and the read says so.
        // They are read side by side, within the reads the session holds in flight, and kept in the entry's order: a column
        // indexed after the object was written is a fragment of its own, and each was a round trip before the open.
        List<ReadOnlyMemory<byte>> fragments = [];
        List<string> refused = [];
        if (entry.Fragments.Count > 0)
        {
            (ReadOnlyMemory<byte> Bytes, string? Refused)[] read = new (ReadOnlyMemory<byte>, string?)[entry.Fragments.Count];
            await Execution.Waits.ForAsync(
                read.Length,
                ReadsAtOnce,
                async (i, token) =>
                {
                    PageReference reference = entry.Fragments[i];
                    await _session.ReadGate.WaitAsync(token).ConfigureAwait(false);
                    try
                    {
                        read[i].Bytes = await pages.ReadFragmentAsync(reference, token).ConfigureAwait(false);
                    }
                    catch (CommitFormatException torn)
                    {
                        read[i].Refused = string.Create(
                            CultureInfo.InvariantCulture,
                            $"the fragment in version {reference.Version} at {reference.Offset}+{reference.Length}: {torn.Message}");
                    }
                    finally
                    {
                        _session.ReadGate.Release();
                    }
                },
                cancellationToken).ConfigureAwait(false);
            foreach ((ReadOnlyMemory<byte> bytes, string? torn) in read)
            {
                if (torn is null)
                {
                    fragments.AddRange(FragmentBundle.Unpack(bytes));
                }
                else
                {
                    refused.Add(torn);
                }
            }
        }

        // Through the session, so the store sees at most its reads in flight and a segment read once
        // is served from its cache to every scan that asks again. An encrypted dataset's object is
        // opened through a sealed reader, its object id checked against the entry's uid.
        // A plain object's regions of indexes, those its table of contents declares and the pages and segments its lookups
        // name, and its data when the cache keeps data, come from the session's synopsis cache as they do with no open: a lookup through an open object asked the
        // store for its fence page and segments at every question. A sealed object's reader keeps its trailer and its frames
        // in that cache when it keeps data, as the store holds them, and decrypts them at each read: its open then reads
        // nothing from the store once the cache holds the object's tail.
        // A sealed object's first read holds what the open reads, the object whole or its footer, as its entry says: it held
        // two frames, and the open asked again for the rest, two requests one after the other for an object read whole.
        SynopsisCache? synopses = _session.Options.SynopsisCache;
        VortexOpenOptions options = OpenOptionsOf(entry, fragments, rows ? _wholeBytes : 0);
        ISegmentReader source = await SealedObjectStore.OpenDataAsync(
            _store, entry.Key, entry.Uid, entry.Bytes, cancellationToken,
            _store is SealedObjectStore { Seals: true } && synopses is { KeepsData: true } ? SealedSynopsisCache.Over(synopses, entry.Uid, entry.Contents) : null,
            tailBytes: options.InitialReadBytes).ConfigureAwait(false);
        try
        {
            ISegmentReader read = source is ObjectStoreSource
                ? SynopsisCacheReader.Over(source, _session.Options.SynopsisCache, entry.Uid, entry.Contents)
                : source;

            // An open that reads no rows reads the object whole when its reader holds it whole, as a read of its rows left it in
            // the cache: the disk answers it, where its footer alone, a range of its own, went to the store. A warm-up opens
            // the objects as a read of rows does (Scan.WarmAsync), and a count after it asked the store for each footer.
            if (!rows && _wholeBytes > 0 && entry.Bytes <= _wholeBytes && read is IKeptRanges kept
                && await read.GetLengthAsync(cancellationToken).ConfigureAwait(false) is > 0 and <= int.MaxValue and var length
                && kept.Keeps(0, (int)length, VortexLimits.MaxAlignment))
            {
                options = OpenOptionsOf(entry, fragments, _wholeBytes);
            }

            VortexFile file = await VortexFile.OpenAsync(SessionReader.Wrap(read, _session), options, cancellationToken).ConfigureAwait(false);
            file.Session = _session;

            // What it keeps while open: the tail it read, and what it parses of its footer (ParsedPerFooterByte).
            long weight = file.RetainedTailBytes + ((long)ParsedPerFooterByte * file.FooterBytes);
            return new Held(file, source, handle) { Leases = 1, FragmentRefusals = refused, Weight = weight };
        }
        catch
        {
            await source.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Gives a lease of <paramref name="held"/> back; the object stays open until something else needs the room. The lease
    /// holds the object itself: no lookup by its handle, no closure over it, and no node to make as it goes idle.
    /// </summary>
    internal ValueTask ReturnAsync(Held held, ulong version)
    {
        List<Held>? closing;
        lock (_gate)
        {
            // An object the cache let go, once disposed, is closed already.
            if (_disposed)
            {
                return ValueTask.CompletedTask;
            }

            bool last = Unlent(version);
            if (held.Gone)
            {
                return ValueTask.CompletedTask;
            }

            held.Leases--;
            closing = null;
            if (held.Leases <= 0 && !held.IsIdle)
            {
                if (held.RetiredAt != 0 && !LentBefore(held.RetiredAt))
                {
                    Drop(held);
                    (closing = []).Add(held);
                }
                else
                {
                    Idle(held);
                }
            }

            // The last lease of a version given back may leave views retired after it that nothing older reads now.
            if (last && (_retired.Count > 0 || _retiredPages.Count > 0))
            {
                Sweep(ref closing);
            }

            if (Evict() is { } evicted)
            {
                (closing ??= []).AddRange(evicted);
            }
        }

        return closing is null ? ValueTask.CompletedTask : CloseAsync(closing);
    }

    /// <summary>
    /// Lets go of the views <paramref name="entries"/> name, which the commit of <paramref name="version"/> made by this
    /// handle took the place of. No read of that version or a later one asks for them again, and a read of an earlier one
    /// that has one leased, or another object leased, may: a view closes once it is idle and no lease taken through an
    /// earlier version is out, at once or as the last of them is given back.
    /// </summary>
    internal ValueTask RetireAsync(IReadOnlyList<ObjectEntry> entries, ulong version)
    {
        List<Held>? closing = null;
        lock (_gate)
        {
            if (_disposed)
            {
                return ValueTask.CompletedTask;
            }

            bool older = LentBefore(version);
            foreach (ObjectEntry entry in entries)
            {
                if (!_open.TryGetValue(HandleOf(entry), out Held? held) || held.RetiredAt != 0)
                {
                    continue;
                }

                if (held.IsIdle && !older)
                {
                    Unidle(held);
                    Drop(held);
                    (closing ??= []).Add(held);
                    continue;
                }

                held.RetiredAt = version;
                _retired.Add(held);
                DatasetTelemetry.RetiredHeld(1);
            }
        }

        return closing is null ? ValueTask.CompletedTask : CloseAsync(closing);
    }

    /// <summary>Counts a lease taken through <paramref name="version"/>, under the gate.</summary>
    private void Lent(ulong version)
    {
        _lent.TryGetValue(version, out int count);
        _lent[version] = count + 1;
    }

    /// <summary>Counts a lease taken through <paramref name="version"/> given back, under the gate: true when it was the version's last.</summary>
    private bool Unlent(ulong version)
    {
        if (!_lent.TryGetValue(version, out int count))
        {
            return false;
        }

        if (count > 1)
        {
            _lent[version] = count - 1;
            return false;
        }

        _lent.Remove(version);
        return true;
    }

    /// <summary>
    /// Whether a read of a version before <paramref name="version"/> is under way, or a lease taken through one is out, under
    /// the gate: either may ask for a view that version's commit retired.
    /// </summary>
    private bool LentBefore(ulong version)
    {
        foreach (ulong lent in _lent.Keys)
        {
            if (lent < version)
            {
                return true;
            }
        }

        foreach (ulong read in _reading.Keys)
        {
            if (read < version)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Whether a read of a version before <paramref name="version"/>, or a lease taken through one, is under way.</summary>
    internal bool ReadBefore(ulong version)
    {
        lock (_gate)
        {
            return LentBefore(version);
        }
    }

    /// <summary>
    /// Counts a read of <paramref name="version"/> under way, from the moment its scan claims its sink, or a cursor, a change
    /// of rows or a job begins, before anything is read: until it ends, no view a later commit retired closes under it.
    /// </summary>
    internal void BeginRead(ulong version)
    {
        lock (_gate)
        {
            _reading.TryGetValue(version, out int count);
            _reading[version] = count + 1;
        }
    }

    /// <summary>
    /// Counts the end of a read of <paramref name="version"/>: the last of a version lets go of the views retired after it
    /// that nothing older reads, closed on a thread of the pool as the registry's turns close theirs, the cache keeping the
    /// close and awaiting it as it is disposed. The scan that ends cannot wait: its end is not asynchronous.
    /// </summary>
    internal void EndRead(ulong version)
    {
        List<Held>? closing = null;
        lock (_gate)
        {
            if (!_reading.TryGetValue(version, out int count))
            {
                return;
            }

            if (count > 1)
            {
                _reading[version] = count - 1;
                return;
            }

            _reading.Remove(version);
            if (!_disposed && (_retired.Count > 0 || _retiredPages.Count > 0))
            {
                Sweep(ref closing);
            }
        }

        if (closing is not null)
        {
            Task closed = Execution.Waits.StartAsync(() => CloseCountedAsync(closing));
            lock (_gate)
            {
                _closing.RemoveAll(static ended => ended.IsCompleted);
                _closing.Add(closed);
            }
        }
    }

    /// <summary>The views and pages the handle's commits retired that a read or a lease of an earlier version keeps.</summary>
    internal int RetiredHeld
    {
        get
        {
            lock (_gate)
            {
                return _retired.Count + _retiredPages.Count;
            }
        }
    }

    // The reads under way, by the version they read: a handful, those of the questions in flight.
    private readonly Dictionary<ulong, int> _reading = [];

    /// <summary>Takes out of the cache the views retired that are idle with no lease of an earlier version out, under the gate.</summary>
    private void Sweep(ref List<Held>? closing)
    {
        for (int i = _retired.Count - 1; i >= 0; i--)
        {
            Held held = _retired[i];
            if (held.Gone)
            {
                _retired.RemoveAt(i);
                DatasetTelemetry.RetiredHeld(-1);
                continue;
            }

            if (held.IsIdle && !LentBefore(held.RetiredAt))
            {
                Unidle(held);
                Drop(held);
                (closing ??= []).Add(held);
                _retired.RemoveAt(i);
                DatasetTelemetry.RetiredHeld(-1);
            }
        }

        for (int i = _retiredPages.Count - 1; i >= 0; i--)
        {
            (PageReference page, ulong version) = _retiredPages[i];
            if (!LentBefore(version))
            {
                _pages!.Forget(page);
                _retiredPages.RemoveAt(i);
                DatasetTelemetry.RetiredHeld(-1);
            }
        }
    }

    // The leases out, by the version they were taken through: a handful of versions, those its reads under way hold.
    private readonly Dictionary<ulong, int> _lent = [];

    // The views a commit of the handle retired that a read or a lease of an earlier version kept open.
    private readonly List<Held> _retired = [];

    /// <summary>Takes <paramref name="held"/>, which no lease holds and is out of the idle objects, out of the cache, under the gate.</summary>
    private void Drop(Held held)
    {
        _open.Remove(held.Handle);
        _heldBytes -= held.Weight;
        held.Gone = true;
    }

    /// <summary>Puts <paramref name="held"/> at the newest end of the idle objects, under the gate.</summary>
    private void Idle(Held held)
    {
        held.IsIdle = true;
        held.IdleTurn = _turn;
        held.IdleOlder = _idleNewest;
        held.IdleNewer = null;
        if (_idleNewest is { } newest)
        {
            newest.IdleNewer = held;
        }
        else
        {
            _idleOldest = held;
        }

        _idleNewest = held;
        _idleCount++;
    }

    /// <summary>Takes <paramref name="held"/> out of the idle objects, under the gate.</summary>
    private void Unidle(Held held)
    {
        if (held.IdleOlder is { } older)
        {
            older.IdleNewer = held.IdleNewer;
        }
        else
        {
            _idleOldest = held.IdleNewer;
        }

        if (held.IdleNewer is { } newer)
        {
            newer.IdleOlder = held.IdleOlder;
        }
        else
        {
            _idleNewest = held.IdleOlder;
        }

        held.IdleOlder = null;
        held.IdleNewer = null;
        held.IsIdle = false;
        _idleCount--;
    }

    public async ValueTask DisposeAsync()
    {
        Task[] opening;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            opening = [.. _opening.Values];
        }

        // An open under way publishes nothing once the cache is disposed: it closes what it opened
        // before its rents hear of it.
        await Task.WhenAll(opening).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        List<Held> open;
        lock (_gate)
        {
            open = [.. _open.Values];
            foreach (Held held in open)
            {
                held.Gone = true;
                held.IdleOlder = null;
                held.IdleNewer = null;
                held.IsIdle = false;
            }

            _open.Clear();
            _idleOldest = null;
            _idleNewest = null;
            _idleCount = 0;
            _heldBytes = 0;

            // What the commits retired goes with the rest, whatever read was left under way.
            DatasetTelemetry.RetiredHeld(-(_retired.Count + _retiredPages.Count));
            _retired.Clear();
            _retiredPages.Clear();
        }

        await CloseAsync(open).ConfigureAwait(false);

        // The closes an eviction started and did not wait for, each counting its own failure.
        Task[] closing;
        lock (_gate)
        {
            closing = [.. _closing];
            _closing.Clear();
        }

        await Task.WhenAll(closing).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    /// <summary>
    /// What one open view of an object is kept under: its key, followed by its fragments' hashes.
    /// An object's bytes are immutable but its fragments are not, so a new set of fragments is a new
    /// view of the same bytes -- a second open, never a stale handle.
    /// </summary>
    /// <summary>Whether the object <paramref name="entry"/> names is open on the view its fragments make, or being opened: a rent of it reads nothing more.</summary>
    internal bool Holds(ObjectEntry entry)
    {
        string handle = HandleOf(entry);
        lock (_gate)
        {
            return _open.ContainsKey(handle) || _opening.ContainsKey(handle);
        }
    }

    private static string HandleOf(ObjectEntry entry)
    {
        if (entry.Fragments.Count == 0)
        {
            return entry.Key;
        }

        // Kept on the entry, which the walks share: the same string whichever rent makes it first.
        if (entry.OpenHandle is { } known)
        {
            return known;
        }

        StringBuilder handle = new StringBuilder(entry.Key);
        foreach (PageReference fragment in entry.Fragments)
        {
            handle.Append('#').Append(fragment.Hash.ToString("x32", CultureInfo.InvariantCulture));
        }

        string made = handle.ToString();
        entry.OpenHandle = made;
        return made;
    }

    /// <summary>
    /// Takes idle objects out, oldest first, until the cache is within its capacity in objects, under the gate, what they
    /// weigh being the registry's to take back (<see cref="LetGo"/>): those to close, which the caller closes once it has let the gate go; null for none. A cache full of leased
    /// objects stays over capacity rather than close a file someone is reading: the capacity is a target, and making it a
    /// hard limit would trade bounded memory for unbounded latency.
    /// </summary>
    private List<Held>? Evict()
    {
        List<Held>? closing = null;
        while (_open.Count > _capacity && _idleOldest is { } oldest)
        {
            Unidle(oldest);
            _open.Remove(oldest.Handle);
            _heldBytes -= oldest.Weight;
            oldest.Gone = true;
            (closing ??= []).Add(oldest);
        }

        return closing;
    }

    /// <summary>
    /// Closes, on a thread of the pool, up to <paramref name="bytes"/> of the idle objects above the floor, the oldest idle
    /// first; only those idle since the timer's turn before when <paramref name="stale"/>, which then starts a turn: the
    /// bytes they weighed. A leased object stays open, as <see cref="Evict"/> leaves it.
    /// </summary>
    internal long LetGo(long bytes, bool stale)
    {
        long given = 0;
        List<Held>? closing = null;
        lock (_gate)
        {
            while (given < bytes && _heldBytes > _floorBytes && _idleOldest is { } oldest && (!stale || oldest.IdleTurn != _turn))
            {
                Unidle(oldest);
                _open.Remove(oldest.Handle);
                _heldBytes -= oldest.Weight;
                given += oldest.Weight;
                oldest.Gone = true;
                (closing ??= []).Add(oldest);
            }

            if (stale)
            {
                _turn++;
            }
        }

        if (closing is not null)
        {
            // Asked by who lacks room or by a sweep, which must not wait for files to close: the cache keeps the close, which
            // counts its own failure, and awaits it as it is disposed.
            Task closed = Execution.Waits.StartAsync(() => CloseCountedAsync(closing));
            lock (_gate)
            {
                _closing.RemoveAll(static ended => ended.IsCompleted);
                _closing.Add(closed);
            }
        }

        return given;
    }

    /// <summary>Closes what an eviction let go, which nobody waits for: a file that will not close is counted.</summary>
    private static async ValueTask CloseCountedAsync(List<Held> closing)
    {
        try
        {
            await CloseAsync(closing).ConfigureAwait(false);
        }
        catch (Exception failure) when (failure is not OutOfMemoryException)
        {
            VortexTelemetry.LetGo(failure, "dataset.cache_close");
        }
    }

    private static async ValueTask CloseAsync(List<Held> closing)
    {
        foreach (Held held in closing)
        {
            await CloseAsync(held).ConfigureAwait(false);
        }
    }

    private static async ValueTask CloseAsync(Held held)
    {
        await held.File.DisposeAsync().ConfigureAwait(false);
        await held.Source.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>One open object: its file, its reader, its handle, its leases, and its place among the idle objects.</summary>
    internal sealed class Held(VortexFile file, ISegmentReader source, string handle)
    {
        internal VortexFile File { get; } = file;

        internal ISegmentReader Source { get; } = source;

        /// <summary>What the cache keeps it under (<see cref="HandleOf"/>).</summary>
        internal string Handle { get; } = handle;

        internal int Leases { get; set; }

        /// <summary>Whether no lease holds it, which puts it among the idle objects.</summary>
        internal bool IsIdle { get; set; }

        /// <summary>The idle object that went idle before it, or null.</summary>
        internal Held? IdleOlder { get; set; }

        /// <summary>The idle object that went idle after it, or null.</summary>
        internal Held? IdleNewer { get; set; }

        /// <summary>The turn of the registry's slow timer it went idle in.</summary>
        internal int IdleTurn { get; set; }

        /// <summary>Whether the cache let it go, evicted or disposed: a lease given back after has nothing to return to.</summary>
        internal bool Gone { get; set; }

        /// <summary>The version whose commit, made by the handle, took its place; 0 while every version since names it.</summary>
        internal ulong RetiredAt { get; set; }

        internal IReadOnlyList<string> FragmentRefusals { get; init; } = [];

        /// <summary>What it keeps while open, as the cache bounds it: the tail its open read, and its footer parsed (<see cref="ParsedPerFooterByte"/>).</summary>
        internal long Weight { get; init; }
    }
}

/// <summary>One borrowing of an open data object.</summary>
internal sealed class ObjectLease : IAsyncDisposable
{
    private readonly Func<ValueTask>? _giveBack;
    private readonly ObjectCache? _cache;
    private readonly ObjectCache.Held? _held;
    private readonly ulong _version;
    private bool _returned;

    /// <summary>
    /// A lease of the object <paramref name="cache"/> holds open as <paramref name="held"/>, taken through
    /// <paramref name="version"/>, which disposing gives back.
    /// </summary>
    internal ObjectLease(ObjectCache cache, ObjectCache.Held held, bool cached, ulong version)
    {
        File = held.File;
        WasCached = cached;
        FragmentRefusals = held.FragmentRefusals;
        _cache = cache;
        _held = held;
        _version = version;
    }

    /// <summary>A lease of <paramref name="file"/>, which disposing gives back through <paramref name="giveBack"/>.</summary>
    internal ObjectLease(VortexFile file, bool cached, Func<ValueTask> giveBack)
    {
        File = file;
        WasCached = cached;
        _giveBack = giveBack;
    }

    /// <summary>The open file. Valid until this lease is disposed.</summary>
    internal VortexFile File { get; }

    /// <summary>Whether the object was already open, so the lease cost no request.</summary>
    internal bool WasCached { get; }

    /// <summary>
    /// Whether <see cref="File"/> is a copy of the object written again, the rows in their order but its chunks its own
    /// (<see cref="LevelZeroMemo"/>), rather than the object as it lies: the regions its entry's table of contents names, its
    /// marks and its sparse index, lie in the object, not in the copy, which is read whole.
    /// </summary>
    internal bool IsCopy { get; init; }

    /// <summary>
    /// The fragments left out because their bytes are not what their references say; the file's own
    /// <see cref="VortexFile.IndexFragmentRefusals"/> covers the fragments it was given.
    /// </summary>
    internal IReadOnlyList<string> FragmentRefusals { get; init; } = [];

    // The question that keeps what it reads of the file while this lease lasts, told when it ends.
    private Indexes.QuestionReads? _question;

    /// <summary>
    /// Makes <paramref name="question"/> keep what it reads of <see cref="File"/> until this lease is given back, and no longer
    /// (<see cref="Indexes.QuestionReads.Hold"/>): this lease.
    /// </summary>
    internal ObjectLease HeldBy(Indexes.QuestionReads question)
    {
        // Held already by a question that read of the object along its open, ahead of the scan that rents it.
        if (!ReferenceEquals(_question, question))
        {
            question.Hold(File);
            _question = question;
        }

        return this;
    }

    public ValueTask DisposeAsync()
    {
        if (_returned)
        {
            return ValueTask.CompletedTask;
        }

        _returned = true;
        _question?.Release(File);
        return _cache is not null ? _cache.ReturnAsync(_held!, _version) : _giveBack!();
    }
}
