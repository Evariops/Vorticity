using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Hashing;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using Vorticity.Buffers;
using Vorticity.Indexes;

namespace Vorticity;

/// <summary>
/// A cache on the local disk of what a question reads of a dataset's objects without the rest of their
/// data: their slices' chunk directories, their index directories, their variant columns' path
/// directories, and the pages and segments of their indexes' runs a lookup reads;
/// and the pages of the dataset's tree, which say what objects it holds. A question over a month answers
/// from the disk once those regions have been read, and makes no request to the store for them.
/// </summary>
/// <remarks>
/// <para>
/// An object never changes, so an entry needs no invalidation: its key is the object's uid, the region's
/// place in it and the region's checksum, all known before it is read. Only a region of an index enters the
/// cache, never the data nor the footer: one its object's table of contents declares, with a checksum, or a
/// page or a segment of a run its reader names with the checksum its directory or its parent page gave.
/// Every read from the disk checks the checksum, and a region that fails it is dropped and read again from
/// the store.
/// </para>
/// <para>
/// Given a quota of its own (<see cref="DataCapacityBytes"/>), the cache keeps besides the other segments its readers
/// read of a plain object, its data and its footer, under the object's uid and the segment's place alone: no directory
/// gives their checksum, so their file holds their XXH3-64 after them, which every read from the disk checks. Of a sealed
/// object it keeps, within the same quota, the frames those segments lie in, as the store holds them (below). They leave
/// as the regions do, within their quota, and never push a region out. Those whose writes would hold up the read past
/// the bytes waiting are not kept: no question waits on the cache's writes for its data.
/// </para>
/// <para>
/// A page of a dataset's tree is kept by the XXH3-128 hash of its bytes, which the page or the header naming
/// it gives: a page never changes, and every version that names it holds the same bytes, so a handle opened
/// later, whose own pages start empty, reads the tree from the disk. Its reader checks the hash at each read.
/// A sealed dataset's pages are plaintext of its commit objects: the cache keeps, under the same hash, the header of
/// the commit object that holds a page and the frames that hold it, as the store holds them, which the page's reader
/// decrypts at each read.
/// </para>
/// <para>
/// A region read from the store enters the cache behind the question that read it: the buffer its reader
/// read it into is held until a writer of the cache's own has written it, and a read of the region meanwhile
/// is served from that buffer. A file costs about 1.7 ms to create, close and rename on Windows, which the
/// question paid for each region it read: past a quarter of a second of a cold question that read 104 MB of
/// tables. Past <see cref="MaxPendingBytes"/> waiting, a region is written before its reader goes on. A page of
/// a tree waits so too, its array its own, which never changes. A sealed object's frames are written at once.
/// </para>
/// <para>
/// A sealed object leaves no plaintext on the disk. The cache keeps its trailer and the frames that hold a
/// region its table of contents declares, the bytes its store holds, and its reader decrypts them at each
/// read: a frame whose tag fails, or a region whose plaintext fails its checksum, is dropped and read again
/// from the store. No key is kept: the session unwraps the object's data key as it does for a read from the
/// store. With a quota for data, the frames of the object's other segments are kept so too, within that quota,
/// written behind their reader as a plain object's data is, their file named apart (<c>-sealed-data</c>) so
/// that the walk of the directory knows their quota. A frame's tag authenticates it, its place in the object
/// with it: no checksum follows it.
/// </para>
/// <para>
/// An entry is a file, in directories sharded by the object's uid, written under a temporary name and
/// then renamed, so a reader never sees half a file. The cache walks its directory when it opens to know
/// what it holds. One cache owns a directory, through a lock of the operating system: a second one, in
/// this process or another, is refused. Questions that miss the same region of a plain object at once wait
/// for one read, and so do those that miss the same frames of a sealed object, when the cache keeps them.
/// </para>
/// <para>
/// The caches of several processes share a root through <see cref="OpenShared(string, long)"/>: each owns a directory under
/// it, and reads from the others' what they keep before it asks the store, keeping none of it again.
/// </para>
/// <para>
/// The cache trusts its disk. What it keeps of a plain object is checked at each read against a checksum, which catches
/// a file torn or flipped, not one written in its place: whoever can write its directory can make a question read the
/// bytes they choose, and whoever can read it reads the regions and the data kept there, as their store holds them. The
/// processes whose caches share a root trust each other the same way. On Unix the cache creates its directories readable
/// and writable by its user alone; a directory that exists keeps its mode, and on Windows a directory takes its parent's
/// access rules. A sealed object is apart: its frames are authenticated at each read, and no plaintext of it is kept.
/// </para>
/// <para>
/// Past its capacity, the cache drops entries as S3-FIFO does, by their bytes: a new entry waits in a small
/// queue, a tenth of the capacity, and only one read again there moves on to the main queue, so a sweep of a
/// long window passes through without pushing
/// out what is read often. An entry dropped from the small queue and asked again soon goes straight to the
/// main queue. A replay of question traces chose it over SIEVE and W-TinyLFU
/// (<c>vortex-queries --micro cachetrace</c>).
/// </para>
/// <para>
/// Disposed asynchronously: what waits for its write is written before the directory's lock goes, and the dispose awaits
/// the cache's writers rather than hold a thread for them.
/// </para>
/// </remarks>
public sealed class SynopsisCache : IAsyncDisposable
{
    private const string LockName = ".lock";
    private const string TemporaryExtension = ".tmp";

    /// <summary>The reads an entry counts at most, which the main queue gives back one at a time.</summary>
    private const int MaxHits = 3;

    /// <summary>
    /// The files the cache keeps open at most, each mapped once read, the least recently opened closed first. Past them,
    /// each read opens, maps and lets go of a file: on Windows 160 µs where a hit costs 150 ns (16,384 regions of a
    /// kibibyte read in turn, one thread), and a file kept open and mapped holds about 135 bytes of the kernel's
    /// non-paged pool there: 65,536 of them, 9 MB. Elsewhere 4,096: each file is a descriptor under a limit of the
    /// process the cache does not know, the sockets' too, and a mapping of a count Linux bounds (65,530 by default).
    /// </summary>
    private static readonly int MaxOpenHandles = OperatingSystem.IsWindows() ? 65_536 : 4_096;

    /// <summary>The files of the other caches of the root the cache keeps open at most, the least recently read closed first.</summary>
    private const int MaxPeerHandles = 1024;

    /// <summary>The bytes of regions waiting for their write at most, past which a region is written before its reader goes on.</summary>
    private const long MaxPendingBytes = 256L << 20;

    /// <summary>The writers of the regions waiting that run at once at most.</summary>
    private const int MaxWriters = 2;

    /// <summary>The prefix of the directories the caches that share a root take, one each: <c>p0</c>, <c>p1</c> and on.</summary>
    private const string SlotPrefix = "p";

    /// <summary>The caches that share a root at most.</summary>
    private const int MaxSlots = 64;

    /// <summary>How long the directories of the other caches of a root are taken as last listed, before they are listed again: a listing of at most 64 directories, once a second.</summary>
    private const long PeersListedMilliseconds = 1_000;

    private readonly FileStream _lock;

    // Of a cache that shares a root (OpenShared): the root, and its lock, which every cache of the root holds shared and a
    // cache that would own the root alone is refused; the directories of the other caches of the root as last listed, and
    // when.
    private readonly string? _root;
    private readonly FileStream? _rootLock;
    private string[] _peers = [];
    private long _peersListed;

    private readonly object _gate = new object();
    // The entries, found without the gate (Find), added and removed under it.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Entry> _entries = new System.Collections.Concurrent.ConcurrentDictionary<string, Entry>(StringComparer.Ordinal);
    private readonly LinkedList<Entry> _open = new LinkedList<Entry>();

    // The files of the other caches of the root read, kept open, the most recently read first, each with whether its bytes
    // held their checksum once: a file never changes once renamed, so a read of it again needs neither an open, which costs
    // about 85 µs on Windows, nor a hash.
    private readonly Dictionary<string, PeerFile> _peerFiles = new Dictionary<string, PeerFile>(StringComparer.Ordinal);
    private readonly LinkedList<PeerFile> _peerOrder = new LinkedList<PeerFile>();

    // The regions of indexes and the pages of trees, and the data segments, each within its own capacity.
    private readonly Tier _regions;
    private readonly Tier _data;
    private readonly Dictionary<string, TaskCompletionSource> _reading = new Dictionary<string, TaskCompletionSource>(StringComparer.Ordinal);

    // The frames of sealed objects a reader is fetching from the store, by the object's uid and the frame's place in it: no
    // string is made for one, a read of a megabyte asking sixteen.
    private readonly Dictionary<(UInt128 Uid, long Frame), TaskCompletionSource> _framesReading = new Dictionary<(UInt128, long), TaskCompletionSource>();
    private readonly Dictionary<string, Pending> _pending = new Dictionary<string, Pending>(StringComparer.Ordinal);

    // How many writes wait, as the gate last left them: what a read asks before it takes the gate to look among them.
    private int _pendingCount;
    private readonly Queue<Pending> _queue = new Queue<Pending>();
    private long _pendingHeld;
    private int _writers;

    // What a flush awaits while writers run, completed by the last to stop; null when none awaits.
    private TaskCompletionSource? _drained;

    // Counted by every lane at every hit, alone on its line: beside the fields a read looks at, the entries and the count
    // of writes waiting, it made a hit of sixteen threads 36 or 55 ns as the object's place in memory fell.
    private HitsLine _hits;
    private long _peerHits;
    private long _misses;
    private long _corrupt;
    private long _refused;
    private long _failedWrites;
    private int _disposed;

    // The entries let go whose file did not go, a reader mapping it on Windows: counted among the bytes held until it does,
    // and tried again at each eviction. Under the gate.
    private readonly List<Entry> _doomed = [];

    /// <summary>Opens the cache in <paramref name="directory"/>, created if it does not exist, and walks what it holds.</summary>
    /// <param name="directory">The directory, which this cache owns while it is open.</param>
    /// <param name="capacityBytes">The bytes of regions it keeps at most.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="capacityBytes"/> is not positive.</exception>
    /// <exception cref="InvalidOperationException">Another cache, in this process or another, owns the directory.</exception>
    public SynopsisCache(string directory, long capacityBytes)
        : this(directory, capacityBytes, dataCapacityBytes: 0)
    {
    }

    /// <summary>
    /// Opens the cache in <paramref name="directory"/>, as <see cref="SynopsisCache(string, long)"/> does, keeping besides up
    /// to <paramref name="dataCapacityBytes"/> of the data its readers read: the segments of plain objects, and the frames
    /// of sealed ones as their store holds them.
    /// </summary>
    /// <param name="directory">The directory, which this cache owns while it is open.</param>
    /// <param name="capacityBytes">The bytes of regions it keeps at most.</param>
    /// <param name="dataCapacityBytes">The bytes of data it keeps at most, beside the regions; 0 keeps none.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="capacityBytes"/> is not positive, or <paramref name="dataCapacityBytes"/> is negative.</exception>
    /// <exception cref="InvalidOperationException">Another cache, in this process or another, owns the directory.</exception>
    /// <exception cref="IOException">The system refused to create the directory or to open its lock, for another reason than a cache that holds it.</exception>
    public SynopsisCache(string directory, long capacityBytes, long dataCapacityBytes)
        : this(directory, capacityBytes, dataCapacityBytes, root: null, rootLock: null, OwnedLock(directory, capacityBytes, dataCapacityBytes))
    {
    }

    /// <summary>A cache of <paramref name="directory"/>, whose lock <paramref name="ownLock"/> it took alone, and keeps until it is disposed.</summary>
    private SynopsisCache(string directory, long capacityBytes, long dataCapacityBytes, string? root, FileStream? rootLock, FileStream ownLock)
    {
        Directory = Path.GetFullPath(directory);
        CapacityBytes = capacityBytes;
        _regions = new Tier(capacityBytes);
        _data = new Tier(dataCapacityBytes);
        _lock = ownLock;
        _root = root;
        _rootLock = rootLock;
        try
        {
            Walk();
            if (root is not null)
            {
                ListPeers();
            }
        }
        catch
        {
            // A cache that did not open owns nothing: its directory goes back to whoever takes it next.
            ownLock.Dispose();
            throw;
        }
    }

    /// <summary>
    /// The lock of <paramref name="directory"/>, created with the directory if it does not exist, held alone: what makes it one
    /// cache's, the arguments of that cache checked first.
    /// </summary>
    /// <exception cref="InvalidOperationException">Another cache holds the directory.</exception>
    private static FileStream OwnedLock(string directory, long capacityBytes, long dataCapacityBytes)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacityBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(dataCapacityBytes);
        string full = Path.GetFullPath(directory);
        return TryLock(full) ?? throw new InvalidOperationException($"The synopsis cache directory '{full}' is owned by another cache.");
    }

    /// <summary>
    /// Creates <paramref name="directory"/> if it does not exist and takes its lock alone; null when another cache holds it. Any
    /// other refusal of the system, a disk full, no descriptor left, a directory that may not be written, goes on with its cause.
    /// </summary>
    private static FileStream? TryLock(string directory)
    {
        CreateOwnedDirectory(directory);
        try
        {
            return new FileStream(Path.Combine(directory, LockName), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException held) when (IO.FileLocks.HeldByAnother(held))
        {
            // Another cache, of this process or another, holds the directory.
            return null;
        }
    }

    /// <summary>
    /// Opens a cache that shares <paramref name="root"/> with the caches of the machine's other processes: it takes the
    /// first directory under the root no other cache holds, keeps up to <paramref name="capacityBytes"/> of regions there
    /// as a cache of its own does, and on a miss reads the region from the directories of the others before the store
    /// sends it. What it reads from another's directory stays there, the other cache's to keep or to drop.
    /// </summary>
    /// <param name="root">The directory the caches share, created if it does not exist.</param>
    /// <param name="capacityBytes">The bytes of regions this cache keeps at most in the directory it takes.</param>
    /// <returns>The cache; its <see cref="Directory"/> is the directory it took, which it owns while it is open.</returns>
    /// <remarks>
    /// The directory a cache took outlives it, as a cache's of its own does: the next cache of the root to take it finds
    /// what it kept, and until then the others read it. The caches of a root each keep their own share of the disk, and
    /// a region two of them read from the store before either kept it lies in both directories. The processes that share
    /// a root trust each other: each reads what the others keep, checked against checksums that a writer of their
    /// directories could forge.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="capacityBytes"/> is not positive.</exception>
    /// <exception cref="InvalidOperationException">A cache of its own owns the root, or 64 caches share it already.</exception>
    public static SynopsisCache OpenShared(string root, long capacityBytes) => OpenShared(root, capacityBytes, dataCapacityBytes: 0);

    /// <summary>
    /// Opens a cache that shares <paramref name="root"/>, as <see cref="OpenShared(string, long)"/> does, keeping besides up to
    /// <paramref name="dataCapacityBytes"/> of the data its readers read, the segments of plain objects and the frames of
    /// sealed ones, which it too reads from the other caches' directories before the store sends them.
    /// </summary>
    /// <param name="root">The directory the caches share, created if it does not exist.</param>
    /// <param name="capacityBytes">The bytes of regions this cache keeps at most in the directory it takes.</param>
    /// <param name="dataCapacityBytes">The bytes of data it keeps at most there, beside the regions; 0 keeps none.</param>
    /// <returns>The cache; its <see cref="Directory"/> is the directory it took, which it owns while it is open.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="capacityBytes"/> is not positive, or <paramref name="dataCapacityBytes"/> is negative.</exception>
    /// <exception cref="InvalidOperationException">A cache of its own owns the root, or 64 caches share it already.</exception>
    /// <exception cref="IOException">The system refused to create a directory or to open a lock, for another reason than a cache that holds it.</exception>
    public static SynopsisCache OpenShared(string root, long capacityBytes, long dataCapacityBytes)
    {
        ArgumentException.ThrowIfNullOrEmpty(root);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacityBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(dataCapacityBytes);
        string full = Path.GetFullPath(root);
        CreateOwnedDirectory(full);

        // Held shared by every cache of the root, which a cache of its own, holding it alone, refuses, and is refused.
        FileStream rootLock;
        try
        {
            rootLock = new FileStream(Path.Combine(full, LockName), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
        }
        catch (IOException held) when (IO.FileLocks.HeldByAnother(held))
        {
            throw new InvalidOperationException($"The synopsis cache directory '{full}' is owned by a cache of its own.", held);
        }

        // The first directory no other cache holds. A failure to lock one for another reason, a disk full, no descriptor
        // left, stops the search at once with its cause rather than try the 63 others.
        try
        {
            for (int slot = 0; slot < MaxSlots; slot++)
            {
                string directory = Path.Combine(full, SlotPrefix + slot.ToString(CultureInfo.InvariantCulture));
                if (TryLock(directory) is { } ownLock)
                {
                    return new SynopsisCache(directory, capacityBytes, dataCapacityBytes, full, rootLock, ownLock);
                }
            }
        }
        catch
        {
            rootLock.Dispose();
            throw;
        }

        rootLock.Dispose();
        throw new InvalidOperationException($"The synopsis cache directory '{full}' is shared by {MaxSlots} caches already.");
    }

    /// <summary>The directory the cache keeps its entries in.</summary>
    public string Directory { get; }

    /// <summary>
    /// Creates <paramref name="path"/> and the directories above it that are missing: on Unix, readable, writable and
    /// searchable by the process's user alone, since a plain object's regions and data lie there as their store holds
    /// them. A directory that exists keeps its mode.
    /// </summary>
    private static void CreateOwnedDirectory(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            System.IO.Directory.CreateDirectory(path);
            return;
        }

        if (System.IO.Directory.Exists(path))
        {
            return;
        }

        // The runtime gives the mode to the last directory of a path alone, and the default to those it creates above it:
        // each missing one is made on its own, from the top down.
        if (Path.GetDirectoryName(path) is { Length: > 0 } parent)
        {
            CreateOwnedDirectory(parent);
        }

        System.IO.Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    /// <summary>The bytes of regions the cache keeps at most.</summary>
    /// <remarks>
    /// The cache keeps in memory an index of what it holds on the disk: some 400 bytes an entry, and some 250 for each name
    /// it remembers of an entry it let go. It keeps no more entries, and remembers no more names, than its capacities hold
    /// blocks of 4 KiB, a file taking one at least on the disk, or 1 024 for a capacity under 4 MiB: past that, its index
    /// takes at most some 16 % of
    /// <see cref="CapacityBytes"/> and <see cref="DataCapacityBytes"/>, 1.6 GiB of memory for 10 GiB of disk, less when
    /// the regions are larger. That memory is the process's, outside any budget of the library's.
    /// </remarks>
    public long CapacityBytes { get; }

    /// <summary>The bytes of data the cache keeps at most, beside its regions, plain objects' segments and sealed ones' frames; 0 when it keeps none.</summary>
    public long DataCapacityBytes => _data.Capacity;

    /// <summary>The bytes the cache holds now, its regions' and its data segments', on the disk or waiting for their write.</summary>
    public long HeldBytes
    {
        get
        {
            lock (_gate)
            {
                return _regions.Held + _data.Held + _pendingHeld;
            }
        }
    }

    /// <summary>The bytes of data the cache holds now, segments and frames, on the disk or waiting for their write.</summary>
    public long DataHeldBytes
    {
        get
        {
            lock (_gate)
            {
                return _data.Held + _data.Pending;
            }
        }
    }

    /// <summary>Regions read from the disk.</summary>
    internal long Hits => Count(ref _hits.Value);

    /// <summary>Regions read from the directory of another cache of the root, counted among the <see cref="Hits"/> too.</summary>
    internal long PeerHits => Count(ref _peerHits);

    /// <summary>Regions asked of the cache that it did not hold, nor, when it shares a root, another cache of the root.</summary>
    internal long Misses => Count(ref _misses);

    /// <summary>Regions whose file did not hold their checksum, dropped.</summary>
    internal long Corrupt => Count(ref _corrupt);

    /// <summary>
    /// Told of each region a reader asks of the cache, held or not, once per ask, in the order asked: the trace a
    /// replay of eviction policies reads (<c>vortex-queries --micro cachetrace</c>). Null, the default, tells nobody.
    /// </summary>
    internal Action<UInt128, IndexSegment>? Asked { get; set; }

    /// <summary>
    /// The region of object <paramref name="uid"/> from the disk, checked against its checksum; null when the
    /// cache does not hold it, or held it torn, which it then drops.
    /// </summary>
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(Execution.KeptAsyncMethodBuilder<>))]
    internal async ValueTask<SegmentOwner?> ReadAsync(UInt128 uid, IndexSegment region) =>
        Sliced(await ReadViewAsync(uid, region).ConfigureAwait(false));

    /// <summary>
    /// As <see cref="ReadAsync"/>, the region handed over as the owner of the memory it lies in, a reference retained for
    /// the caller, and its view in it: what a request set takes, with no owner made for the region alone. Ends in the call
    /// unless its bytes are read from a file rather than viewed in a mapping, the system's asynchronous read.
    /// </summary>
    internal ValueTask<CachedView> ReadViewAsync(UInt128 uid, IndexSegment region)
    {
        // The region's name made on the stack and looked up as it lies: a string made for each read was one an object
        // a question read.
        ReadOnlySpan<char> name = NameOf(uid, region, stackalloc char[MaxNameLength]);
        if (TryPending(name, out SegmentOwner owner, out VortexBuffer buffer))
        {
            return new ValueTask<CachedView>(new CachedView(owner, buffer));
        }

        if (Find(name) is not { } entry)
        {
            if (_root is null)
            {
                return default;
            }

            // Leased here, where the name lies on the stack; read asynchronously.
            return LeasePeer(name, checked((int)region.Length)) is { } file ? PeerRegionAsync(file, region) : CountMissAsync<CachedView>();
        }

        // The entry's file mapped, once, while the cache keeps its handle: a region read is then a view of it, with no
        // read of the system's and no copy, where a read took a fifth of a warm question over 48 objects' tables on
        // Windows. A file is whole once renamed, and only its cache writes its directory, the caches that share its
        // root reading it and mapping none of it: no mapping sees its file cut short, which would fault its reader.
        int length = checked((int)region.Length);
        if (entry.Bytes == length && length > 0 && LeaseMap(entry) is { } map)
        {
            bool held = false;
            try
            {
                // Its bytes verified once a mapping: no one writes a file once it is renamed, so a region its checksum
                // held holds it at every next read of the same mapping, where each read hashed it again, a sixth of a
                // question at sixteen lanes; a file mapped again, once let go, is verified again.
                VortexBuffer view = map.View(0, length, region.AlignmentExponent);
                held = ReferenceEquals(entry.Verified, map) || region.Holds(view.Span);
                if (held)
                {
                    // The lease is the caller's reference.
                    entry.Verified = map;
                    owner = map;
                    buffer = view;
                }
            }
            finally
            {
                if (!held)
                {
                    map.Release();
                }
            }

            // A torn file is let go of, its mapping first, then deleted.
            if (!held)
            {
                Drop(entry, corrupt: true);
                return default;
            }

            Served(length);
            return new ValueTask<CachedView>(new CachedView(owner, buffer));
        }

        return RegionAsync(entry, region);
    }

    /// <summary>The region <paramref name="entry"/> keeps read from its file, checked against its checksum; dropped when torn.</summary>
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(Execution.KeptAsyncMethodBuilder<>))]
    private async ValueTask<CachedView> RegionAsync(Entry entry, IndexSegment region)
    {
        int length = checked((int)region.Length);
        BlockOwner block = MemoryAccount.Kept.Rent(length, VortexLimits.MaxAlignment);
        bool read = false;
        try
        {
            if (!await ReadWholeAsync(entry, block.WritableMemory(0, length)).ConfigureAwait(false)
                || !region.Holds(block.WritableSpan[..length]))
            {
                Drop(entry, corrupt: true);
                return default;
            }

            read = true;
            Served(length);
            return new CachedView(block, VortexBuffer.FromPinned(block.WritableSpan[..length], region.AlignmentExponent));
        }
        finally
        {
            if (!read)
            {
                block.Release();
            }
        }
    }

    /// <summary>The view <paramref name="view"/> of <paramref name="parent"/> as an owner of its own, the parent's reference given over to it.</summary>
    private static SegmentOwner Sliced(SegmentOwner parent, VortexBuffer view)
    {
        try
        {
            return new IO.SliceSegmentOwner(parent, view);
        }
        finally
        {
            parent.Release();
        }
    }

    /// <summary>What a read found as an owner of its own; null when it found nothing.</summary>
    private static SegmentOwner? Sliced(CachedView found) => found.Owner is { } parent ? Sliced(parent, found.Buffer) : null;

    /// <summary>A miss counted, ending in the call.</summary>
    private ValueTask<T> CountMissAsync<T>()
    {
        Missed();
        return default;
    }

    /// <summary>
    /// Whether the bytes kept under <paramref name="name"/>, a sealed object's as its store holds them, were read whole
    /// into <paramref name="destination"/>, whose length the file must have: false when the cache does not hold them, or
    /// held them torn, which it then drops. The reader authenticates them, and drops them through
    /// <see cref="DropSealed"/> when they fail: they then count as read from the disk and as corrupt. The memory stays
    /// the caller's, and must stay valid, until the read ends.
    /// </summary>
    internal ValueTask<bool> ReadSealedAsync(string name, Memory<byte> destination)
    {
        if (Find(name) is not { } entry)
        {
            return _root is not null ? PeerBytesAsync(name, destination) : new ValueTask<bool>(false);
        }

        return SealedBytesAsync(entry, destination);
    }

    /// <summary>The bytes <paramref name="entry"/> keeps read into <paramref name="destination"/>; dropped when torn.</summary>
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(Execution.KeptAsyncMethodBuilder<>))]
    private async ValueTask<bool> SealedBytesAsync(Entry entry, Memory<byte> destination)
    {
        if (!await ReadWholeAsync(entry, destination).ConfigureAwait(false))
        {
            Drop(entry, corrupt: true);
            return false;
        }

        Served(destination.Length);
        return true;
    }

    /// <summary>
    /// As <see cref="ReadSealedAsync(string, Memory{byte})"/>, for bytes whose length only their file says, no more
    /// than <paramref name="maxLength"/>: an object's trailer, in an owner for the caller to release; null when the cache
    /// does not hold them, or held them torn.
    /// </summary>
    internal ValueTask<SegmentOwner?> ReadSealedAsync(string name, int maxLength)
    {
        if (Find(name) is not { } entry)
        {
            return _root is not null ? PeerWholeAsync(name, maxLength) : default;
        }

        return SealedWholeAsync(entry, maxLength);
    }

    /// <summary>The bytes <paramref name="entry"/> keeps, of no more than <paramref name="maxLength"/>, read into an owner; dropped when torn.</summary>
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(Execution.KeptAsyncMethodBuilder<>))]
    private async ValueTask<SegmentOwner?> SealedWholeAsync(Entry entry, int maxLength)
    {
        long length = entry.Bytes;
        BlockOwner? block = length is > 0 && length <= maxLength ? MemoryAccount.Kept.Rent((int)length, VortexLimits.MaxAlignment) : null;
        if (block is null || !await ReadWholeAsync(entry, block.WritableMemory(0, (int)length)).ConfigureAwait(false))
        {
            block?.Release();
            Drop(entry, corrupt: true);
            return null;
        }

        SegmentOwner owner = new IO.SliceSegmentOwner(block, VortexBuffer.FromPinned(block.WritableSpan[..(int)length], 0));
        block.Release();
        Served((int)length);
        return owner;
    }

    /// <summary>Whether the cache keeps the data its readers read, the segments of plain objects and the frames of sealed ones: whether it has a quota for them.</summary>
    internal bool KeepsData => _data.Capacity > 0;

    /// <summary>
    /// The data segment <paramref name="segment"/> of object <paramref name="uid"/> from the disk, checked against the
    /// checksum its file holds after it; null when the cache does not hold it, or, when it shares a root, another cache of
    /// the root, or held it torn, which it then drops.
    /// </summary>
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(Execution.KeptAsyncMethodBuilder<>))]
    internal async ValueTask<SegmentOwner?> ReadDataAsync(UInt128 uid, IndexSegment segment, MemoryAccount account) =>
        Sliced(await ReadDataViewAsync(uid, segment, account).ConfigureAwait(false));

    /// <summary>As <see cref="ReadDataAsync"/>, the segment handed over as <see cref="ReadViewAsync"/> hands a region over.</summary>
    internal ValueTask<CachedView> ReadDataViewAsync(UInt128 uid, IndexSegment segment, MemoryAccount account)
    {
        ReadOnlySpan<char> name = DataNameOf(uid, segment, stackalloc char[MaxDataNameLength]);
        if (TryPending(name, out SegmentOwner owner, out VortexBuffer buffer))
        {
            return new ValueTask<CachedView>(new CachedView(owner, buffer));
        }

        if (Find(name) is not { } entry)
        {
            if (_root is null)
            {
                return default;
            }

            return LeasePeer(name, checked((int)segment.Length) + DataTrailerBytes) is { } file
                ? PeerDataAsync(file, segment, account)
                : CountMissAsync<CachedView>();
        }

        // Mapped and verified once a mapping, as a region is.
        int length = checked((int)segment.Length);
        if (entry.Bytes == length + DataTrailerBytes && LeaseMap(entry) is { } map)
        {
            bool held = false;
            try
            {
                VortexBuffer view = map.View(0, length, segment.AlignmentExponent);
                held = ReferenceEquals(entry.Verified, map) || HoldsTrailer(view.Span, map.View(length, DataTrailerBytes, 0).Span);
                if (held)
                {
                    // The lease is the caller's reference.
                    entry.Verified = map;
                    owner = map;
                    buffer = view;
                }
            }
            finally
            {
                if (!held)
                {
                    map.Release();
                }
            }

            if (!held)
            {
                Drop(entry, corrupt: true);
                return default;
            }

            Served(length);
            return new ValueTask<CachedView>(new CachedView(owner, buffer));
        }

        return DataAsync(entry, segment, account);
    }

    /// <summary>The data segment <paramref name="entry"/> keeps read from its file, checked against the checksum after it; dropped when torn.</summary>
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(Execution.KeptAsyncMethodBuilder<>))]
    private async ValueTask<CachedView> DataAsync(Entry entry, IndexSegment segment, MemoryAccount account)
    {
        int length = checked((int)segment.Length);
        BlockOwner block = account.Rent(length + DataTrailerBytes, VortexLimits.MaxAlignment);
        bool read = false;
        try
        {
            if (!await ReadWholeAsync(entry, block.WritableMemory(0, length + DataTrailerBytes)).ConfigureAwait(false)
                || !HoldsTrailer(block.WritableSpan[..length], block.WritableSpan[length..(length + DataTrailerBytes)]))
            {
                Drop(entry, corrupt: true);
                return default;
            }

            read = true;
            Served(length);
            return new CachedView(block, VortexBuffer.FromPinned(block.WritableSpan[..length], segment.AlignmentExponent));
        }
        finally
        {
            if (!read)
            {
                block.Release();
            }
        }
    }

    /// <summary>
    /// Keeps the data segment <paramref name="segment"/> of object <paramref name="uid"/> read from the store, behind its
    /// caller as a region is (<see cref="Admit(UInt128, IndexSegment, SegmentOwner, VortexBuffer)"/>), its checksum
    /// written after it by the cache's writer; never on the caller's own time: past the bytes waiting for their write, or
    /// with no quota for data, it is not kept.
    /// </summary>
    internal void AdmitData(UInt128 uid, IndexSegment segment, SegmentOwner owner, VortexBuffer bytes)
    {
        if (KeepsData && bytes.Length == segment.Length && bytes.Length > 0)
        {
            _ = TryQueue(uid, DataNameOf(uid, segment), owner, bytes, page: null, _data, checksum: true);
        }
    }

    /// <summary>
    /// Whether the cache holds the frame of <paramref name="length"/> bytes at <paramref name="cipherOffset"/> of the sealed
    /// object <paramref name="uid"/>, kept for a region or for the data, on the disk or waiting for its write, or, when it
    /// shares a root, another cache of the root does: no read counted, no string made.
    /// </summary>
    internal bool HoldsFrame(UInt128 uid, long cipherOffset, int length)
    {
        Span<char> room = stackalloc char[MaxFrameNameLength];
        return HoldsFrameNamed(FrameNameOf(uid, cipherOffset, length, data: false, room))
            || HoldsFrameNamed(FrameNameOf(uid, cipherOffset, length, data: true, room));
    }

    /// <summary>Whether the frame named <paramref name="name"/> is held (<see cref="HoldsFrame"/>): its entry found without the gate, which only a write waiting takes.</summary>
    private bool HoldsFrameNamed(ReadOnlySpan<char> name)
    {
        if (_entries.GetAlternateLookup<ReadOnlySpan<char>>().ContainsKey(name))
        {
            return true;
        }

        if (Volatile.Read(ref _pendingCount) != 0)
        {
            lock (_gate)
            {
                if (_pending.GetAlternateLookup<ReadOnlySpan<char>>().ContainsKey(name))
                {
                    return true;
                }
            }
        }

        return _root is not null && PeersHold(name);
    }

    /// <summary>
    /// The frame of <paramref name="length"/> bytes at <paramref name="cipherOffset"/> of the sealed object
    /// <paramref name="uid"/>, kept for a region or for the data, as its store holds it, for the caller to release: a view of
    /// its file, mapped as a region's is, of the buffer it waits in for its write, or its bytes read from the directory of
    /// another cache of the root. Null when no one holds it, or its file is torn, which the cache then drops. Its reader
    /// authenticates it, and drops it through <see cref="DropFrame"/> when it fails.
    /// </summary>
    internal ValueTask<SegmentOwner?> ReadFrameAsync(UInt128 uid, long cipherOffset, int length)
    {
        Span<char> room = stackalloc char[MaxFrameNameLength];
        for (int kind = 0; kind < 2; kind++)
        {
            ReadOnlySpan<char> name = FrameNameOf(uid, cipherOffset, length, data: kind == 1, room);
            if (TryPending(name, out SegmentOwner pending, out VortexBuffer bytes))
            {
                return new ValueTask<SegmentOwner?>(Sliced(pending, bytes));
            }

            if (Lookup(name) is { } entry)
            {
                return FrameOfAsync(entry, length);
            }
        }

        return _root is null ? CountMissAsync<SegmentOwner?>() : PeerFramesAsync(uid, cipherOffset, length);
    }

    /// <summary>The frame <paramref name="entry"/> keeps, of <paramref name="length"/> bytes: a view of its file's mapping, in the call, or its bytes read; null, the entry dropped, when its file is torn.</summary>
    private ValueTask<SegmentOwner?> FrameOfAsync(Entry entry, int length)
    {
        if (entry.Bytes == length && length > 0 && LeaseMap(entry) is { } map)
        {
            SegmentOwner frame;
            try
            {
                frame = new IO.SliceSegmentOwner(map, map.View(0, length, 0));
            }
            finally
            {
                map.Release();
            }

            Served(length);
            return new ValueTask<SegmentOwner?>(frame);
        }

        return FrameReadAsync(entry, length);
    }

    /// <summary>The frame <paramref name="entry"/> keeps read from its file; null, the entry dropped, when torn.</summary>
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(Execution.KeptAsyncMethodBuilder<>))]
    private async ValueTask<SegmentOwner?> FrameReadAsync(Entry entry, int length)
    {
        BlockOwner block = MemoryAccount.Kept.Rent(length, VortexLimits.MaxAlignment);
        try
        {
            if (!await ReadWholeAsync(entry, block.WritableMemory(0, length)).ConfigureAwait(false))
            {
                Drop(entry, corrupt: true);
                return null;
            }

            Served(length);
            return new IO.SliceSegmentOwner(block, VortexBuffer.FromPinned(block.WritableSpan[..length], 0));
        }
        finally
        {
            block.Release();
        }
    }

    /// <summary>
    /// The frame read from the directory of another cache of the root, kept for a region or for the data, the first that
    /// reads whole; null, counted a miss, when none does.
    /// </summary>
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(Execution.KeptAsyncMethodBuilder<>))]
    private async ValueTask<SegmentOwner?> PeerFramesAsync(UInt128 uid, long cipherOffset, int length)
    {
        for (int kind = 0; kind < 2; kind++)
        {
            if (LeasePeerFrame(uid, cipherOffset, length, data: kind == 1) is { } file
                && await PeerFrameAsync(file, length).ConfigureAwait(false) is { } frame)
            {
                return frame;
            }
        }

        Missed();
        return null;
    }

    /// <summary>The file of another cache of the root that holds the frame of that kind, leased as <see cref="LeasePeer"/> does; null when none holds it.</summary>
    private PeerFile? LeasePeerFrame(UInt128 uid, long cipherOffset, int length, bool data)
    {
        ReadOnlySpan<char> name = FrameNameOf(uid, cipherOffset, length, data, stackalloc char[MaxFrameNameLength]);
        return PeersHold(name) ? LeasePeer(name, length) : null;
    }

    /// <summary>
    /// Keeps the frame <paramref name="frame"/> at <paramref name="cipherOffset"/> of the sealed object <paramref name="uid"/>,
    /// read from its store for a segment that is no declared region and authenticated, within the data's quota and behind its
    /// caller, as a plain object's data segment is (<see cref="AdmitData"/>): <paramref name="owner"/>, whose memory holds the
    /// frame, is held until the cache's writer has written it. Whether it was handed over: not when the cache keeps no data,
    /// holds the frame already, or another cache of the root does, nor past the bytes waiting for their write.
    /// </summary>
    internal bool AdmitDataFrame(UInt128 uid, long cipherOffset, SegmentOwner owner, VortexBuffer frame) =>
        KeepsData && frame.Length > 0 && !HoldsFrame(uid, cipherOffset, frame.Length)
            && TryQueue(uid, DataFrameNameOf(uid, cipherOffset, frame.Length), owner, frame, page: null, _data, checksum: false);

    /// <summary>Drops the frame kept at <paramref name="cipherOffset"/> of the sealed object <paramref name="uid"/>, for a region or for the data, which did not authenticate: a corrupt entry.</summary>
    internal void DropFrame(UInt128 uid, long cipherOffset, int length)
    {
        DropSealed(FrameNameOf(uid, cipherOffset, length));
        DropSealed(DataFrameNameOf(uid, cipherOffset, length));
    }

    /// <summary>As <see cref="TryBeginRead"/>, for a data segment.</summary>
    internal bool TryBeginReadData(UInt128 uid, IndexSegment segment, out TaskCompletionSource? mine, out Task? theirs) =>
        BeginReadOf(DataNameOf(uid, segment), out mine, out theirs);

    /// <summary>As <see cref="EndRead"/>, for a data segment.</summary>
    internal void EndReadData(UInt128 uid, IndexSegment segment, TaskCompletionSource mine) => EndReadOf(DataNameOf(uid, segment), mine);

    /// <summary>Whether <paramref name="trailer"/> holds the XXH3-64 of <paramref name="bytes"/>, as a data segment's file keeps it.</summary>
    private static bool HoldsTrailer(ReadOnlySpan<byte> bytes, ReadOnlySpan<byte> trailer) =>
        trailer.Length == DataTrailerBytes && XxHash3.HashToUInt64(bytes) == BinaryPrimitives.ReadUInt64LittleEndian(trailer);

    /// <summary>
    /// Keeps the region of object <paramref name="uid"/> read from the store, when it holds its checksum and
    /// fits the capacity, and drops what the capacity no longer holds: on the disk before it returns.
    /// </summary>
    internal void Admit(UInt128 uid, IndexSegment region, ReadOnlySpan<byte> bytes)
    {
        if (region.Checksum is null || !region.Holds(bytes))
        {
            return;
        }

        Keep(uid, NameOf(uid, region), bytes);
    }

    /// <summary>
    /// As <see cref="Admit(UInt128, IndexSegment, ReadOnlySpan{byte})"/>, behind its caller: <paramref name="owner"/>,
    /// whose memory holds <paramref name="bytes"/>, is held until a writer of the cache's has written them, and a read
    /// of the region meanwhile is served from them; written at once past <see cref="MaxPendingBytes"/> waiting.
    /// </summary>
    internal void Admit(UInt128 uid, IndexSegment region, SegmentOwner owner, VortexBuffer bytes)
    {
        if (region.Checksum is null || !region.Holds(bytes.Span))
        {
            return;
        }

        string name = NameOf(uid, region);
        if (!TryQueue(uid, name, owner, bytes, page: null, _regions, checksum: false))
        {
            Keep(uid, name, bytes.Span);
        }
    }

    /// <summary>
    /// Completes once every region waiting for its write is written: what the cache's dispose awaits, and a reader of its
    /// directory from outside it, a test. It holds no thread meanwhile.
    /// </summary>
    internal async ValueTask FlushAsync()
    {
        while (true)
        {
            Task drained;
            lock (_gate)
            {
                // A writer stops once no region waits, and one starts whenever a region comes to wait.
                if (_writers == 0)
                {
                    return;
                }

                drained = (_drained ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            }

            await drained.ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Puts a region read from the store to wait for its write within <paramref name="tier"/>, a writer started if fewer
    /// than <see cref="MaxWriters"/> run; false when the caller writes it, past the bytes waiting or the capacity. A page of a
    /// tree comes as <paramref name="page"/>, with no owner nor buffer. A plain object's data segment is written with its
    /// XXH3-64 after it (<paramref name="checksum"/>); a sealed object's frame, which its tag authenticates, alone.
    /// </summary>
    private bool TryQueue(UInt128 uid, string name, SegmentOwner? owner, VortexBuffer bytes, byte[]? page, Tier tier, bool checksum)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return true;
        }

        int length = (page?.Length ?? bytes.Length) + (checksum ? DataTrailerBytes : 0);
        if (length > tier.Capacity)
        {
            return false;
        }

        bool start;
        lock (_gate)
        {
            if (_entries.ContainsKey(name) || _pending.ContainsKey(name))
            {
                return true;
            }

            if (_pendingHeld + length > Math.Min(MaxPendingBytes, tier.Capacity))
            {
                return false;
            }

            Pending pending = new Pending(new Entry(name, ShardOf(uid), length, tier), owner?.Retain(), bytes, page) { Checksummed = checksum };
            _pending[name] = pending;
            Volatile.Write(ref _pendingCount, _pending.Count);
            _queue.Enqueue(pending);
            _pendingHeld += length;
            tier.Pending += length;
            start = _writers < MaxWriters;
            _writers += start ? 1 : 0;
        }

        VortexTelemetry.SynopsisFetched(length);
        if (start)
        {
            _ = Execution.Waits.UpkeepAsync(static cache => cache.Drain(), this, "synopsis cache");
        }

        return true;
    }

    /// <summary>
    /// Writes the regions waiting, the oldest first, until none is left. A region whose write fails is counted and left
    /// to the store: the cache only spares reads, and a writer that ended on an exception would end its thread of the pool
    /// and leave a flush waiting for it. An out-of-memory is no write's failure: it ends the process, as it would on any
    /// thread of the pool, with the dump that says what filled the heap, rather than being counted as a region left.
    /// </summary>
    private void Drain()
    {
        while (true)
        {
            Pending? pending;
            lock (_gate)
            {
                if (!_queue.TryDequeue(out pending))
                {
                    if (--_writers == 0 && _drained is { } drained)
                    {
                        _drained = null;
                        drained.TrySetResult();
                    }

                    return;
                }
            }

            try
            {
                Settle(pending);
            }
            catch (Exception failure) when (failure is not OutOfMemoryException)
            {
                lock (_gate)
                {
                    Interlocked.Increment(ref _failedWrites);
                }
            }
        }
    }

    /// <summary>Writes <paramref name="pending"/>'s file and takes it in, or lets it go when the write fails.</summary>
    private void Settle(Pending pending)
    {
        bool written = false;
        List<Entry> evicted = [];
        try
        {
            WriteFault?.Invoke(PathOf(pending.Entry));
            written = Write(pending.Entry, pending.Span, pending.Checksummed);
        }
        finally
        {
            // Read meanwhile, it comes in with its reads, as it would have from the disk.
            lock (_gate)
            {
                _pending.Remove(pending.Entry.Name);
                Volatile.Write(ref _pendingCount, _pending.Count);
                _pendingHeld -= pending.Entry.Bytes;
                pending.Entry.Tier.Pending -= pending.Entry.Bytes;
                if (written)
                {
                    Enter(pending.Entry, pending.Hits, evicted);
                }
            }

            pending.Owner?.Release();
        }

        Delete(evicted);
    }

    /// <summary>A fault a test raises before a region's file is written, given its path; null for none.</summary>
    internal Action<string>? WriteFault { get; set; }

    /// <summary>The regions a writer of the cache's failed to write, past the failures of the disk it expects.</summary>
    internal long FailedWrites => Count(ref _failedWrites);

    /// <summary>A region waiting for its write, served from the buffer its reader handed over, the read counted; false when none waits under <paramref name="name"/>.</summary>
    private bool TryPending(ReadOnlySpan<char> name, out SegmentOwner owner, out VortexBuffer buffer)
    {
        buffer = default;
        // No write waiting, the case of every read once the cache holds a question's regions: no gate taken. A count
        // read as a write is queued may say none, and the region is then read where it lies, as before its write.
        if (Volatile.Read(ref _pendingCount) == 0)
        {
            owner = null!;
            return false;
        }

        lock (_gate)
        {
            if (_pending.Count == 0
                || !_pending.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(name, out Pending? pending)
                || pending.Owner is not { } held)
            {
                owner = null!;
                return false;
            }

            if (pending.Hits < MaxHits)
            {
                pending.Hits++;
            }

            owner = held.Retain();
            buffer = pending.Bytes;
        }

        Served(buffer.Length);
        return true;
    }

    /// <summary>
    /// Keeps, under <paramref name="name"/>, bytes of the sealed object <paramref name="uid"/> as its store holds
    /// them, which its reader authenticated before handing them over, when they fit the capacity.
    /// </summary>
    internal void AdmitSealed(UInt128 uid, string name, ReadOnlySpan<byte> bytes) => Keep(uid, name, bytes);

    /// <summary>
    /// Keeps a page of a dataset's tree, named by the XXH3-128 <paramref name="hash"/> of its bytes, which never change: a
    /// page any version or dataset holds under that hash is these bytes. A handle opened later, by this process or the next,
    /// then reads its tree from the disk, where its own cache of pages starts empty. Written behind its reader, as a region
    /// is: <paramref name="page"/> is held until then, and must not change.
    /// </summary>
    internal void AdmitPage(UInt128 hash, byte[] page)
    {
        string name = PageNameOf(hash, page.Length);
        if (!TryQueue(hash, name, owner: null, default, page, _regions, checksum: false))
        {
            Keep(hash, name, page);
        }
    }

    /// <summary>
    /// The page of <paramref name="length"/> bytes kept under its <paramref name="hash"/>, read whole into a new array, or
    /// the one waiting for its write; null when the cache does not hold it. Its reader checks it against the hash, and
    /// drops it through <see cref="DropPage"/> when it does not hold it.
    /// </summary>
    internal ValueTask<byte[]?> ReadPageAsync(UInt128 hash, int length)
    {
        string name = PageNameOf(hash, length);
        byte[]? waiting = null;
        lock (_gate)
        {
            if (_pending.Count > 0 && _pending.TryGetValue(name, out Pending? pending) && pending.Page is { } held)
            {
                pending.Hits = Math.Min(MaxHits, pending.Hits + 1);
                waiting = held;
            }
        }

        if (waiting is not null)
        {
            Served(length);
            return new ValueTask<byte[]?>(waiting);
        }

        if (Find(name) is not { } entry)
        {
            return _root is not null ? PeerPageAsync(name, length) : default;
        }

        return PageAsync(entry, new byte[length]);
    }

    /// <summary>The page <paramref name="entry"/> keeps read whole into <paramref name="page"/>; null, the entry dropped, when torn.</summary>
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(Execution.KeptAsyncMethodBuilder<>))]
    private async ValueTask<byte[]?> PageAsync(Entry entry, byte[] page)
    {
        if (!await ReadWholeAsync(entry, page).ConfigureAwait(false))
        {
            Drop(entry, corrupt: true);
            return null;
        }

        Served(page.Length);
        return page;
    }

    /// <summary>Drops the page kept under <paramref name="hash"/>, which did not hash to it: a corrupt entry.</summary>
    internal void DropPage(UInt128 hash, int length) => DropSealed(PageNameOf(hash, length));

    /// <summary>
    /// Keeps what a sealed dataset's tree page is on the disk, named by the XXH3-128 <paramref name="hash"/> of its
    /// <paramref name="length"/> bytes of plaintext: the header of the commit object that holds it and the frames that hold
    /// it, as the store holds them, with their places (<paramref name="kept"/>). No plaintext and no key: the page's reader
    /// decrypts it at each read. Written behind its reader, as a plain page is: <paramref name="kept"/> is held until then,
    /// and must not change.
    /// </summary>
    internal void AdmitSealedPage(UInt128 hash, int length, byte[] kept)
    {
        string name = SealedPageNameOf(hash, length);
        if (!TryQueue(hash, name, owner: null, default, kept, _regions, checksum: false))
        {
            Keep(hash, name, kept);
        }
    }

    /// <summary>
    /// What <see cref="AdmitSealedPage"/> kept of the page of <paramref name="length"/> bytes under its
    /// <paramref name="hash"/>, read whole into a new array, or the one waiting for its write; null when the cache does not
    /// hold it, holds it torn, or holds more than <paramref name="maxLength"/> bytes of it. Its reader opens it and checks the
    /// page against the hash, and drops it through <see cref="DropSealedPage"/> when either fails.
    /// </summary>
    internal ValueTask<byte[]?> ReadSealedPageAsync(UInt128 hash, int length, int maxLength)
    {
        string name = SealedPageNameOf(hash, length);
        byte[]? waiting = null;
        lock (_gate)
        {
            if (_pending.Count > 0 && _pending.TryGetValue(name, out Pending? pending) && pending.Page is { } held)
            {
                pending.Hits = Math.Min(MaxHits, pending.Hits + 1);
                waiting = held;
            }
        }

        if (waiting is not null)
        {
            Served(waiting.Length);
            return new ValueTask<byte[]?>(waiting);
        }

        if (Find(name) is not { } entry)
        {
            return _root is null ? default : PeerSealedPageAsync(name, maxLength);
        }

        if (entry.Bytes <= 0 || entry.Bytes > maxLength)
        {
            Drop(entry, corrupt: true);
            return default;
        }

        return PageAsync(entry, new byte[entry.Bytes]);
    }

    /// <summary>What another cache of the root kept of a sealed page, of no more than <paramref name="maxLength"/> bytes, as an array; null when none holds it.</summary>
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(Execution.KeptAsyncMethodBuilder<>))]
    private async ValueTask<byte[]?> PeerSealedPageAsync(string name, int maxLength)
    {
        if (await PeerWholeAsync(name, maxLength).ConfigureAwait(false) is not { } peer)
        {
            return null;
        }

        try
        {
            return peer.Buffer.Span.ToArray();
        }
        finally
        {
            peer.Release();
        }
    }

    /// <summary>Drops what the cache kept of a sealed page under <paramref name="hash"/>, which did not open or did not hash to it: a corrupt entry.</summary>
    internal void DropSealedPage(UInt128 hash, int length) => DropSealed(SealedPageNameOf(hash, length));

    /// <summary>The file name of what a sealed dataset's tree page is on the disk: its plaintext's hash and length, apart from a plain page's.</summary>
    internal static string SealedPageNameOf(UInt128 hash, int length) => string.Create(CultureInfo.InvariantCulture, $"{hash:x32}-{length:x}-sealed-page");

    /// <summary>The file name of a tree page: its hash and its length.</summary>
    internal static string PageNameOf(UInt128 hash, int length) => string.Create(CultureInfo.InvariantCulture, $"{hash:x32}-{length:x}-page");

    /// <summary>Drops the sealed bytes kept under <paramref name="name"/>, which did not authenticate: a corrupt entry.</summary>
    internal void DropSealed(string name)
    {
        Entry? entry;
        lock (_gate)
        {
            _entries.TryGetValue(name, out entry);
        }

        if (entry is not null)
        {
            Drop(entry, corrupt: true);
        }
    }

    /// <summary>
    /// Whether the cache holds the sealed bytes kept under <paramref name="name"/>, without reading them, or, when it
    /// shares a root, another cache of the root does: those it reads, and does not keep again.
    /// </summary>
    internal bool HoldsSealed(string name) => HoldsSealed(name.AsSpan());

    /// <summary>As <see cref="HoldsSealed(string)"/>, the name as characters a caller made where it liked.</summary>
    internal bool HoldsSealed(ReadOnlySpan<char> name)
    {
        lock (_gate)
        {
            if (_entries.GetAlternateLookup<ReadOnlySpan<char>>().ContainsKey(name))
            {
                return true;
            }
        }

        return _root is not null && PeersHold(name);
    }

    /// <summary>
    /// The entry kept under <paramref name="name"/>, a read of it counted; null when there is none, counted a miss unless
    /// the cache shares a root, whose caller asks the other caches of the root first.
    /// </summary>
    private Entry? Find(string name) => Find(name.AsSpan());

    /// <summary>As <see cref="Find(string)"/>, the name as characters a caller made where it liked.</summary>
    /// <remarks>
    /// Without the gate: the lanes of a question each found their regions under it, and sixteen read no faster than one
    /// (189 ns a hit across them, 151 ns from one thread). An entry found as it is dropped is read as the gate let it be
    /// before: its mapping, once let go, is not taken (LeaseMap), and its handle is leased under the gate. Its hits are
    /// counted by a plain write, a count a race leaves one short.
    /// </remarks>
    private Entry? Find(ReadOnlySpan<char> name)
    {
        Entry? entry = Lookup(name);
        if (entry is null && _root is null)
        {
            Missed();
        }

        return entry;
    }

    /// <summary>
    /// The entry kept under <paramref name="name"/>, a read of it counted, as <see cref="Find(ReadOnlySpan{char})"/> finds
    /// it; null when there is none, with no miss counted: a frame is looked for under two names before it is missed.
    /// </summary>
    private Entry? Lookup(ReadOnlySpan<char> name)
    {
        if (!_entries.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(name, out Entry? entry))
        {
            return null;
        }

        // Written only below its ceiling: an entry every question reads, a table's, sat at it and was written by each.
        if (entry.Hits < MaxHits)
        {
            entry.Hits++;
        }

        return entry;
    }

    /// <summary>Whether the file of <paramref name="entry"/> holds exactly as many bytes as <paramref name="bytes"/>, read into it.</summary>
    /// <remarks>
    /// Through the entry's handle, opened at its first read and kept while it is held: an open and a close cost
    /// about 85 µs on Windows, where a read of a region the system caches costs a few, and they took half of a
    /// warm question's time. Its length is the one the cache learned when it kept the file or found it. Read on the
    /// system's asynchronous read (FileReads), no thread waiting for it, the handle held until the read ends.
    /// </remarks>
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(Execution.KeptAsyncMethodBuilder<>))]
    private async ValueTask<bool> ReadWholeAsync(Entry entry, Memory<byte> bytes)
    {
        if (entry.Bytes != bytes.Length)
        {
            return false;
        }

        try
        {
            (SafeFileHandle file, bool kept) = Lease(entry);
            try
            {
                return await IO.FileReads.ReadWholeAsync(file, bytes, 0).ConfigureAwait(false);
            }
            finally
            {
                if (kept)
                {
                    file.DangerousRelease();
                }
                else
                {
                    file.Dispose();
                }
            }
        }
        catch (IOException)
        {
            return false;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    /// <summary>
    /// How the cache opens the files it reads, its own and the other caches' of its root: for asynchronous reads on Windows,
    /// which the completion port ends, so that a read of a file the cache does not map waits on no thread
    /// (<see cref="IO.FileReads"/>). A mapping of such a handle reads as any.
    /// </summary>
    private static readonly FileOptions ReadOptions = OperatingSystem.IsWindows() ? FileOptions.Asynchronous : FileOptions.None;

    /// <summary>
    /// The handle of <paramref name="entry"/>'s file, a reference to it taken, and whether the entry keeps it; one opened
    /// for the read alone when the entry left the cache meanwhile, which the caller disposes.
    /// </summary>
    private (SafeFileHandle File, bool Kept) Lease(Entry entry)
    {
        bool added = false;
        lock (_gate)
        {
            if (entry.Handle is { } held)
            {
                held.DangerousAddRef(ref added);
                return (held, true);
            }
        }

        SafeFileHandle opened = System.IO.File.OpenHandle(PathOf(entry), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, ReadOptions);
        SafeFileHandle? closed = null;
        try
        {
            lock (_gate)
            {
                if (entry.Handle is { } raced)
                {
                    closed = opened;
                    raced.DangerousAddRef(ref added);
                    return (raced, true);
                }

                if (entry.Node is null || Volatile.Read(ref _disposed) != 0)
                {
                    return (opened, false);
                }

                entry.Handle = opened;
                entry.OpenNode = _open.AddFirst(entry);
                if (_open.Count > MaxOpenHandles)
                {
                    closed = Close(_open.Last!.Value);
                }

                opened.DangerousAddRef(ref added);
                return (opened, true);
            }
        }
        finally
        {
            closed?.Dispose();
        }
    }

    /// <summary>
    /// The mapping of <paramref name="entry"/>'s file, a reference to it taken for the caller to release: the one the
    /// entry keeps while the cache keeps its handle, made at its first read; one made for the read alone when the entry
    /// left the cache meanwhile. Null when the file does not map.
    /// </summary>
    private IO.MappedFileOwner? LeaseMap(Entry entry)
    {
        // The mapping the entry keeps, taken without the gate while it holds a reference: one the gate let go of meanwhile
        // is not taken again, and the gate then decides.
        if (Volatile.Read(ref entry.MapField) is { } mapped && mapped.TryRetain())
        {
            return mapped;
        }

        lock (_gate)
        {
            if (entry.Map is { } held)
            {
                held.Retain();
                return held;
            }
        }

        IO.MappedFileOwner made;
        bool kept;
        try
        {
            (SafeFileHandle file, kept) = Lease(entry);
            try
            {
                // A file cut short maps no region of its length: the read finds it torn.
                if (RandomAccess.GetLength(file) != entry.Bytes)
                {
                    return null;
                }

                made = IO.MappedFileOwner.Map(file, entry.Bytes, ownsHandle: false);
            }
            finally
            {
                if (kept)
                {
                    file.DangerousRelease();
                }
                else
                {
                    file.Dispose();
                }
            }
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }

        lock (_gate)
        {
            if (entry.Map is { } raced)
            {
                made.Dispose();
                raced.Retain();
                return raced;
            }

            // Kept by the entry, the reference it was made with the entry's, and one more the caller's.
            if (kept && entry.Handle is not null && entry.Node is not null)
            {
                entry.Map = made;
                made.Retain();
            }

            return made;
        }
    }

    /// <summary>Takes the handle an entry keeps out of it, for the caller to dispose, and lets its mapping go; null when it keeps none. Under the gate.</summary>
    private SafeFileHandle? Close(Entry entry)
    {
        if (entry.Map is { } map)
        {
            entry.Map = null;
            map.Dispose();
        }

        if (entry.Handle is not { } handle)
        {
            return null;
        }

        _open.Remove(entry.OpenNode!);
        entry.OpenNode = null;
        entry.Handle = null;
        return handle;
    }

    /// <summary>Counts a miss: a region the cache did not hold, nor, when it shares a root, another cache of the root.</summary>
    private void Missed()
    {
        Interlocked.Increment(ref _misses);
        VortexTelemetry.SynopsisMiss();
    }

    /// <summary>Counts <paramref name="length"/> bytes served from the directory of another cache of the root, a hit.</summary>
    private void ServedByPeer(int length)
    {
        Interlocked.Increment(ref _peerHits);
        VortexTelemetry.SynopsisPeerHit();
        Served(length);
    }

    /// <summary>
    /// The region read from the directory of another cache of the root, checked against its checksum, counted a hit;
    /// nothing, counted a miss, when that file does not hold it whole. It stays in that directory, which the other cache
    /// keeps or drops as its own reads say: a region the caches read is kept once.
    /// </summary>
    /// <remarks>The file is <paramref name="file"/>, leased by the caller where the region's name lies on its stack, and released here.</remarks>
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(Execution.KeptAsyncMethodBuilder<>))]
    private async ValueTask<CachedView> PeerRegionAsync(PeerFile file, IndexSegment region)
    {
        int length = checked((int)region.Length);
        BlockOwner block = MemoryAccount.Kept.Rent(length, VortexLimits.MaxAlignment);
        bool read = false;
        try
        {
            if (await ReadPeerAsync(file, block.WritableMemory(0, length)).ConfigureAwait(false)
                && (file.Verified || region.Holds(block.WritableSpan[..length])))
            {
                file.Verified = true;
                read = true;
                ServedByPeer(length);
                return new CachedView(block, VortexBuffer.FromPinned(block.WritableSpan[..length], region.AlignmentExponent));
            }

            ForgetPeer(file);
        }
        finally
        {
            if (!read)
            {
                block.Release();
            }

            file.Handle.DangerousRelease();
        }

        Missed();
        return default;
    }

    /// <summary>
    /// As <see cref="PeerRegionAsync"/>, for a data segment, checked against the checksum its file holds after it. It stays
    /// in that directory, so that a segment the caches read lies once on the disk.
    /// </summary>
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(Execution.KeptAsyncMethodBuilder<>))]
    private async ValueTask<CachedView> PeerDataAsync(PeerFile file, IndexSegment segment, MemoryAccount account)
    {
        int length = checked((int)segment.Length);
        BlockOwner block = account.Rent(length + DataTrailerBytes, VortexLimits.MaxAlignment);
        bool read = false;
        try
        {
            // Once its bytes held their checksum, a file's read leaves the checksum unread.
            bool verified = file.Verified;
            int wanted = verified ? length : length + DataTrailerBytes;
            if (await ReadPeerAsync(file, block.WritableMemory(0, wanted)).ConfigureAwait(false)
                && (verified || HoldsTrailer(block.WritableSpan[..length], block.WritableSpan[length..wanted])))
            {
                file.Verified = true;
                read = true;
                ServedByPeer(length);
                return new CachedView(block, VortexBuffer.FromPinned(block.WritableSpan[..length], segment.AlignmentExponent));
            }

            ForgetPeer(file);
        }
        finally
        {
            if (!read)
            {
                block.Release();
            }

            file.Handle.DangerousRelease();
        }

        Missed();
        return default;
    }

    /// <summary>
    /// The file named <paramref name="name"/> of another cache of the root, of <paramref name="length"/> bytes, a reference
    /// to its handle taken for the caller to release: the one this cache kept open from an earlier read, or one it opens
    /// now and keeps, the least recently read let go past <see cref="MaxPeerHandles"/>; null when no directory holds such a
    /// file. A file its cache deletes meanwhile is read as it was, which is what it holds: an entry never changes.
    /// </summary>
    private PeerFile? LeasePeer(ReadOnlySpan<char> name, int length)
    {
        bool added = false;
        lock (_gate)
        {
            if (_peerFiles.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(name, out PeerFile? kept) && kept.Length == length)
            {
                kept.Handle.DangerousAddRef(ref added);
                _peerOrder.Remove(kept.Node!);
                kept.Node = _peerOrder.AddFirst(kept);
                return kept;
            }
        }

        if (OpenPeer(name, length, out _) is not { } opened)
        {
            return null;
        }

        PeerFile made = new PeerFile(new string(name), opened, length);
        PeerFile? closed = null;
        try
        {
            lock (_gate)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    closed = made;
                    return null;
                }

                if (_peerFiles.TryGetValue(made.Name, out PeerFile? raced))
                {
                    closed = made;
                    raced.Handle.DangerousAddRef(ref added);
                    return raced.Length == length ? raced : Released(raced);
                }

                _peerFiles[made.Name] = made;
                made.Node = _peerOrder.AddFirst(made);
                if (_peerOrder.Count > MaxPeerHandles)
                {
                    closed = _peerOrder.Last!.Value;
                    _peerOrder.RemoveLast();
                    _peerFiles.Remove(closed.Name);
                }

                made.Handle.DangerousAddRef(ref added);
                return made;
            }
        }
        finally
        {
            // A handle let go closes once the reads that hold a reference to it release them.
            closed?.Handle.Dispose();
        }

        static PeerFile? Released(PeerFile file)
        {
            file.Handle.DangerousRelease();
            return null;
        }
    }

    /// <summary>Whether <paramref name="bytes"/> were read whole from the start of a file of another cache of the root.</summary>
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(Execution.KeptAsyncMethodBuilder<>))]
    private static async ValueTask<bool> ReadPeerAsync(PeerFile file, Memory<byte> bytes)
    {
        try
        {
            return await IO.FileReads.ReadWholeAsync(file.Handle, bytes, 0).ConfigureAwait(false);
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>Lets go of a file of another cache of the root that a read found torn: the next read opens it again.</summary>
    private void ForgetPeer(PeerFile file)
    {
        lock (_gate)
        {
            if (!_peerFiles.TryGetValue(file.Name, out PeerFile? kept) || !ReferenceEquals(kept, file))
            {
                return;
            }

            _peerFiles.Remove(file.Name);
            _peerOrder.Remove(file.Node!);
        }

        file.Handle.Dispose();
    }

    /// <summary>
    /// As <see cref="PeerRegionAsync"/>, for the bytes of a sealed object kept under <paramref name="name"/>, which their
    /// reader authenticates, read whole into <paramref name="destination"/>.
    /// </summary>
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(Execution.KeptAsyncMethodBuilder<>))]
    private async ValueTask<bool> PeerBytesAsync(string name, Memory<byte> destination)
    {
        using SafeFileHandle? file = OpenPeer(name, destination.Length, out _);
        if (file is not null && await IO.FileReads.ReadWholeAsync(file, destination, 0).ConfigureAwait(false))
        {
            ServedByPeer(destination.Length);
            return true;
        }

        Missed();
        return false;
    }

    /// <summary>As <see cref="PeerBytesAsync"/>, for a sealed object's trailer, whose length only its file says, of no more than <paramref name="maxLength"/>, in an owner for the caller to release.</summary>
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(Execution.KeptAsyncMethodBuilder<>))]
    private async ValueTask<SegmentOwner?> PeerWholeAsync(string name, int maxLength)
    {
        using (SafeFileHandle? file = OpenPeer(name, -maxLength, out long length))
        {
            if (file is not null)
            {
                BlockOwner block = MemoryAccount.Kept.Rent((int)length, VortexLimits.MaxAlignment);
                try
                {
                    if (await IO.FileReads.ReadWholeAsync(file, block.WritableMemory(0, (int)length), 0).ConfigureAwait(false))
                    {
                        ServedByPeer((int)length);
                        return new IO.SliceSegmentOwner(block, VortexBuffer.FromPinned(block.WritableSpan[..(int)length], 0));
                    }
                }
                finally
                {
                    block.Release();
                }
            }
        }

        Missed();
        return null;
    }

    /// <summary>As <see cref="PeerBytesAsync"/>, for a page of a dataset's tree, read into a new array, which its reader checks against its hash.</summary>
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(Execution.KeptAsyncMethodBuilder<>))]
    private async ValueTask<byte[]?> PeerPageAsync(string name, int length)
    {
        using SafeFileHandle? file = OpenPeer(name, length, out _);
        byte[]? page = file is null ? null : new byte[length];
        if (page is not null && await IO.FileReads.ReadWholeAsync(file!, page, 0).ConfigureAwait(false))
        {
            ServedByPeer(length);
            return page;
        }

        Missed();
        return null;
    }

    /// <summary>
    /// As <see cref="PeerBytesAsync"/>, for a frame of a sealed object, its bytes read into a block for the caller to
    /// release, from <paramref name="file"/>, leased as a data segment's is (<see cref="LeasePeer"/>) and released here. Its
    /// reader authenticates it. It stays in that directory, so that a frame the caches read lies once on the disk. Null,
    /// the file let go, when it does not read whole.
    /// </summary>
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(Execution.KeptAsyncMethodBuilder<>))]
    private async ValueTask<SegmentOwner?> PeerFrameAsync(PeerFile file, int length)
    {
        BlockOwner block = MemoryAccount.Kept.Rent(length, VortexLimits.MaxAlignment);
        try
        {
            if (await ReadPeerAsync(file, block.WritableMemory(0, length)).ConfigureAwait(false))
            {
                ServedByPeer(length);
                return new IO.SliceSegmentOwner(block, VortexBuffer.FromPinned(block.WritableSpan[..length], 0));
            }

            ForgetPeer(file);
            return null;
        }
        finally
        {
            block.Release();
            file.Handle.DangerousRelease();
        }
    }

    /// <summary>Whether another cache of the root keeps a file named <paramref name="name"/>, without reading it.</summary>
    private bool PeersHold(ReadOnlySpan<char> name)
    {
        foreach (string peer in Peers())
        {
            if (System.IO.File.Exists(Path.Join(peer, ShardOfName(name), name)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The file named <paramref name="name"/> in the directory of another cache of the root, opened to read whatever that
    /// cache does with it meanwhile, of <paramref name="length"/> bytes, or of any length up to -<paramref name="length"/>
    /// when it is negative; null when no directory holds such a file. A file the other cache deletes once opened is read
    /// as it was: an entry never changes.
    /// </summary>
    private SafeFileHandle? OpenPeer(ReadOnlySpan<char> name, int length, out long found)
    {
        found = 0;
        foreach (string peer in Peers())
        {
            SafeFileHandle? file;
            try
            {
                file = System.IO.File.OpenHandle(
                    Path.Join(peer, ShardOfName(name), name), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, ReadOptions);
            }
            catch (IOException)
            {
                continue;
            }
            catch (UnauthorizedAccessException)
            {
                continue;
            }

            try
            {
                long bytes = RandomAccess.GetLength(file);
                if (length >= 0 ? bytes == length : bytes > 0 && bytes <= -(long)length)
                {
                    found = bytes;
                    SafeFileHandle kept = file;
                    file = null;
                    return kept;
                }
            }
            catch (IOException unread)
            {
                // A file of another cache's the system would not measure: the next directory is asked, and the refusal counted.
                VortexTelemetry.LetGo(unread, "synopsis.peers");
            }
            finally
            {
                file?.Dispose();
            }
        }

        return null;
    }

    /// <summary>
    /// The directories the other caches of the root took, listed again once the last listing is older than
    /// <see cref="PeersListedMilliseconds"/>.
    /// </summary>
    private string[] Peers()
    {
        if (Environment.TickCount64 - Volatile.Read(ref _peersListed) >= PeersListedMilliseconds)
        {
            ListPeers();
        }

        return Volatile.Read(ref _peers);
    }

    /// <summary>
    /// Lists the directories the other caches of the root took, open or not: what a cache that closed kept is read until
    /// another takes its directory. A listing the system refuses leaves the last one.
    /// </summary>
    internal void ListPeers()
    {
        try
        {
            List<string> peers = [];
            string own = Path.GetFileName(Directory);
            foreach (string slot in System.IO.Directory.EnumerateDirectories(_root!, SlotPrefix + "*"))
            {
                if (!string.Equals(Path.GetFileName(slot), own, StringComparison.Ordinal))
                {
                    peers.Add(slot);
                }
            }

            Volatile.Write(ref _peers, [.. peers]);
        }
        catch (Exception refused) when (refused is IOException or UnauthorizedAccessException)
        {
            // The last listing stands: the caches beside this one are read as they were, and the refusal counted.
            VortexTelemetry.LetGo(refused, "synopsis.peers");
        }

        Volatile.Write(ref _peersListed, Environment.TickCount64);
    }

    /// <summary>
    /// The shard of the file named <paramref name="name"/>: every name opens with the 32 hexadecimal digits of the object's
    /// uid, or of a page's hash, whose last two, its last byte, name the shard (<see cref="ShardOf"/>).
    /// </summary>
    private static ReadOnlySpan<char> ShardOfName(ReadOnlySpan<char> name) => name.Slice(30, 2);

    /// <summary>Counts <paramref name="length"/> bytes served from the disk.</summary>
    private void Served(int length)
    {
        // Counted with no gate: a read the cache serves took it to find its region, and every lane reads.
        Interlocked.Increment(ref _hits.Value);
        VortexTelemetry.SynopsisHit(length);
    }

    /// <summary>Writes <paramref name="bytes"/> to the disk under <paramref name="name"/>, and drops what the capacity no longer holds.</summary>
    private void Keep(UInt128 uid, string name, ReadOnlySpan<byte> bytes)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        VortexTelemetry.SynopsisFetched(bytes.Length);
        if (bytes.Length > _regions.Capacity)
        {
            lock (_gate)
            {
                Interlocked.Increment(ref _refused);
            }

            VortexTelemetry.SynopsisRefusal();
            return;
        }

        Entry entry = new Entry(name, ShardOf(uid), bytes.Length, _regions);
        lock (_gate)
        {
            if (_entries.ContainsKey(name) || _pending.ContainsKey(name))
            {
                return;
            }
        }

        if (!Write(entry, bytes, trailer: false))
        {
            return;
        }

        List<Entry> evicted = [];
        lock (_gate)
        {
            Enter(entry, 0, evicted);
        }

        Delete(evicted);
    }

    /// <summary>
    /// Writes the file of <paramref name="entry"/>, under a temporary name then renamed, so a reader never sees half of it,
    /// with the XXH3-64 of <paramref name="bytes"/> after them when <paramref name="trailer"/> says so; false when the disk
    /// refused it.
    /// </summary>
    private bool Write(Entry entry, ReadOnlySpan<byte> bytes, bool trailer)
    {
        string path = PathOf(entry);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + TemporaryExtension;
        try
        {
            CreateOwnedDirectory(Path.GetDirectoryName(path)!);
            using (SafeFileHandle file = System.IO.File.OpenHandle(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                RandomAccess.Write(file, bytes, 0);
                if (trailer)
                {
                    Span<byte> sum = stackalloc byte[DataTrailerBytes];
                    BinaryPrimitives.WriteUInt64LittleEndian(sum, XxHash3.HashToUInt64(bytes));
                    RandomAccess.Write(file, sum, bytes.Length);
                }
            }

            System.IO.File.Move(temporary, path, overwrite: true);
            return true;
        }
        catch (IOException)
        {
            TryDelete(temporary);
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            TryDelete(temporary);
            return false;
        }
    }

    /// <summary>
    /// Takes in an entry whose file is written, with the reads it had while it waited, unless another came in under
    /// its name meanwhile, and drops what the capacity no longer holds. Under the gate.
    /// </summary>
    private void Enter(Entry entry, int hits, List<Entry> evicted)
    {
        if (_entries.ContainsKey(entry.Name))
        {
            return;
        }

        // A region dropped not long ago and asked again goes to the main queue at once.
        Tier tier = entry.Tier;
        bool returning = tier.Ghosts.Remove(entry.Name, out LinkedListNode<(string Name, long Bytes)>? ghost);
        if (returning)
        {
            tier.Ghost.Remove(ghost!);
            tier.GhostHeld -= ghost!.Value.Bytes;
        }

        entry.Hits = hits;
        Add(entry, main: returning);
        Evict(tier, evicted);
    }

    /// <summary>
    /// Whether the caller reads the region, holding <paramref name="mine"/> until <see cref="EndRead"/>; false
    /// when another read of it is in flight, which <paramref name="theirs"/> completes.
    /// </summary>
    internal bool TryBeginRead(UInt128 uid, IndexSegment region, out TaskCompletionSource? mine, out Task? theirs) =>
        BeginReadOf(NameOf(uid, region), out mine, out theirs);

    private bool BeginReadOf(string name, out TaskCompletionSource? mine, out Task? theirs)
    {
        lock (_gate)
        {
            if (_reading.TryGetValue(name, out TaskCompletionSource? other))
            {
                mine = null;
                theirs = other.Task;
                return false;
            }

            mine = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            theirs = null;
            _reading[name] = mine;
            return true;
        }
    }

    /// <summary>Ends a read <see cref="TryBeginRead"/> handed to the caller: those who wait on it look again.</summary>
    internal void EndRead(UInt128 uid, IndexSegment region, TaskCompletionSource mine) => EndReadOf(NameOf(uid, region), mine);

    /// <summary>
    /// Makes <paramref name="mine"/> the read of each frame of the sealed object <paramref name="uid"/>, at the places
    /// <paramref name="frames"/> gives, that no other read is fetching, and adds its place to <paramref name="registered"/>;
    /// adds to <paramref name="theirs"/> the reads that fetch the others. Every place registered is the caller's to end with
    /// <see cref="EndReadFrames"/>.
    /// </summary>
    internal void BeginReadFrames(UInt128 uid, ReadOnlySpan<long> frames, TaskCompletionSource mine, List<long> registered, List<Task> theirs)
    {
        lock (_gate)
        {
            foreach (long frame in frames)
            {
                if (!_framesReading.TryGetValue((uid, frame), out TaskCompletionSource? other))
                {
                    _framesReading.Add((uid, frame), mine);
                    registered.Add(frame);
                }
                else if (theirs.Count == 0 || !ReferenceEquals(theirs[^1], other.Task))
                {
                    // A read fetches the frames of a group, which follow one another: one wait for them.
                    theirs.Add(other.Task);
                }
            }
        }
    }

    /// <summary>Ends the reads of the frames <see cref="BeginReadFrames"/> registered to <paramref name="mine"/>, and lets those who wait on it look again.</summary>
    internal void EndReadFrames(UInt128 uid, ReadOnlySpan<long> frames, TaskCompletionSource mine)
    {
        lock (_gate)
        {
            foreach (long frame in frames)
            {
                if (_framesReading.TryGetValue((uid, frame), out TaskCompletionSource? held) && ReferenceEquals(held, mine))
                {
                    _framesReading.Remove((uid, frame));
                }
            }
        }

        mine.TrySetResult();
    }

    private void EndReadOf(string name, TaskCompletionSource mine)
    {
        lock (_gate)
        {
            _reading.Remove(name);
        }

        mine.TrySetResult();
    }

    /// <summary>
    /// Writes every region waiting, closes every file the cache keeps open, and lets their mappings go once the regions
    /// read from them are: what a writer of the files from outside the cache, a test's, waits on, a mapped file being
    /// one no one writes.
    /// </summary>
    internal async ValueTask CloseFilesAsync()
    {
        await FlushAsync().ConfigureAwait(false);
        List<SafeFileHandle> closed = [];
        lock (_gate)
        {
            while (_open.First is { } open)
            {
                if (Close(open.Value) is { } handle)
                {
                    closed.Add(handle);
                }
            }

            ClosePeers(closed);
        }

        foreach (SafeFileHandle handle in closed)
        {
            handle.Dispose();
        }
    }

    /// <summary>Takes every file of another cache of the root the cache keeps open out of it, for the caller to dispose. Under the gate.</summary>
    private void ClosePeers(List<SafeFileHandle> closed)
    {
        foreach (PeerFile peer in _peerOrder)
        {
            closed.Add(peer.Handle);
        }

        _peerOrder.Clear();
        _peerFiles.Clear();
    }

    /// <summary>
    /// Releases the directory's lock once what waits for its write is written, which the next cache to open the directory
    /// finds; the entries stay on the disk. It awaits the cache's writers, holding no thread meanwhile.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            await FlushAsync().ConfigureAwait(false);
            List<SafeFileHandle> peers = [];
            lock (_gate)
            {
                while (_open.First is { } open)
                {
                    Close(open.Value)?.Dispose();
                }

                ClosePeers(peers);
            }

            foreach (SafeFileHandle peer in peers)
            {
                peer.Dispose();
            }

            _lock.Dispose();
            _rootLock?.Dispose();
            VortexTelemetry.SynopsisHolds(-HeldBytes);
        }
    }

    /// <summary>The file name of a region of an object: its uid, its place, its length and its checksum.</summary>
    internal static string NameOf(UInt128 uid, IndexSegment region) => new string(NameOf(uid, region, stackalloc char[MaxNameLength]));

    /// <summary>
    /// <see cref="NameOf(UInt128, IndexSegment)"/> written into <paramref name="room"/>, of <see cref="MaxNameLength"/>
    /// characters: the one place the name's form is spelt, which a lookup reads as it lies, with no string made.
    /// </summary>
    private static ReadOnlySpan<char> NameOf(UInt128 uid, IndexSegment region, Span<char> room) =>
        room.TryWrite(CultureInfo.InvariantCulture, $"{uid:x32}-{region.Offset:x}-{region.Length:x}-{region.Checksum ?? 0:x16}", out int written)
            ? room[..written]
            : throw new InvalidOperationException($"A region's name takes more than the {MaxNameLength} characters made for it.");

    /// <summary>The characters of a region's name at most (<see cref="NameOf(UInt128, IndexSegment)"/>): a uid's 32, two places' 16 each, a checksum's 16 and three dashes.</summary>
    private const int MaxNameLength = 32 + 16 + 16 + 16 + 3;

    /// <summary>The file name of a data segment of an object: its uid, its place and its length.</summary>
    internal static string DataNameOf(UInt128 uid, IndexSegment segment) => new string(DataNameOf(uid, segment, stackalloc char[MaxDataNameLength]));

    /// <summary><see cref="DataNameOf(UInt128, IndexSegment)"/> written into <paramref name="room"/>, of <see cref="MaxDataNameLength"/> characters.</summary>
    private static ReadOnlySpan<char> DataNameOf(UInt128 uid, IndexSegment segment, Span<char> room) =>
        room.TryWrite(CultureInfo.InvariantCulture, $"{uid:x32}-{segment.Offset:x}-{segment.Length:x}{DataSuffix}", out int written)
            ? room[..written]
            : throw new InvalidOperationException($"A data segment's name takes more than the {MaxDataNameLength} characters made for it.");

    /// <summary>The suffix of a data segment's file name, which tells its tier when the cache walks its directory.</summary>
    private const string DataSuffix = "-data";

    /// <summary>The characters of a data segment's name at most: a uid's 32, two places' 16 each, two dashes and the suffix.</summary>
    private const int MaxDataNameLength = 32 + 16 + 16 + 2 + 5;

    /// <summary>The bytes of a data segment's checksum, which its file holds after it.</summary>
    private const int DataTrailerBytes = sizeof(ulong);

    /// <summary>The tier an entry's name says it belongs to: a data segment's, or a region's and a page's.</summary>
    private Tier TierOf(string name) => name.EndsWith(DataSuffix, StringComparison.Ordinal) ? _data : _regions;

    /// <summary>The file name of a frame of a sealed object kept for a region: its uid, the frame's place in the object and its length.</summary>
    internal static string FrameNameOf(UInt128 uid, long cipherOffset, int length) =>
        new string(FrameNameOf(uid, cipherOffset, length, data: false, stackalloc char[MaxFrameNameLength]));

    /// <summary>The file name of a frame of a sealed object kept for the data, which the walk of the directory puts within the data's quota.</summary>
    internal static string DataFrameNameOf(UInt128 uid, long cipherOffset, int length) =>
        new string(FrameNameOf(uid, cipherOffset, length, data: true, stackalloc char[MaxFrameNameLength]));

    /// <summary>
    /// A frame's file name written into <paramref name="room"/>, of <see cref="MaxFrameNameLength"/> characters: the one
    /// place its form is spelt, which a lookup reads as it lies, with no string made. A frame kept for the data ends with
    /// <see cref="DataSuffix"/>, as a plain object's data segment does.
    /// </summary>
    private static ReadOnlySpan<char> FrameNameOf(UInt128 uid, long cipherOffset, int length, bool data, Span<char> room) =>
        room.TryWrite(CultureInfo.InvariantCulture, $"{uid:x32}-{cipherOffset:x}-{length:x}-sealed{(data ? DataSuffix : "")}", out int written)
            ? room[..written]
            : throw new InvalidOperationException($"A frame's name takes more than the {MaxFrameNameLength} characters made for it.");

    /// <summary>The characters of a frame's name at most: a uid's 32, a place's 16, a length's 8, two dashes, <c>-sealed</c> and the data's suffix.</summary>
    private const int MaxFrameNameLength = 32 + 16 + 8 + 2 + 7 + 5;

    /// <summary>The file name of a sealed object's trailer.</summary>
    internal static string TrailerNameOf(UInt128 uid) => string.Create(CultureInfo.InvariantCulture, $"{uid:x32}-trailer");

    private static long Count(ref long counter) => Interlocked.Read(ref counter);

    private static string ShardOf(UInt128 uid) => ((byte)uid).ToString("x2", CultureInfo.InvariantCulture);

    private string PathOf(Entry entry) => Path.Combine(Directory, entry.Shard, entry.Name);

    /// <summary>
    /// What a read of the cache found: the owner of the memory it lies in, a reference retained for the caller, and its
    /// view in it; no owner when the cache did not hold it.
    /// </summary>
    internal readonly record struct CachedView(SegmentOwner? Owner, VortexBuffer Buffer);

    /// <summary>
    /// Learns what the directory holds: every entry by its file's size, oldest written first, the files a
    /// write left under their temporary name deleted.
    /// </summary>
    private void Walk()
    {
        List<(Entry Entry, DateTime Written)> found = [];
        foreach (string shard in System.IO.Directory.EnumerateDirectories(Directory))
        {
            // A shard is named by the two hexadecimal digits of a uid's last byte (ShardOf): the directories the caches of
            // a shared root took, which a cache of its own may find there once they closed, are none.
            string shardName = Path.GetFileName(shard);
            if (shardName.Length != 2 || !char.IsAsciiHexDigitLower(shardName[0]) || !char.IsAsciiHexDigitLower(shardName[1]))
            {
                continue;
            }

            foreach (FileInfo file in new DirectoryInfo(shard).EnumerateFiles())
            {
                if (file.Name.EndsWith(TemporaryExtension, StringComparison.Ordinal))
                {
                    TryDelete(file.FullName);
                    continue;
                }

                found.Add((new Entry(file.Name, shardName, file.Length, TierOf(file.Name)), file.LastWriteTimeUtc));
            }
        }

        found.Sort(static (a, b) => a.Written.CompareTo(b.Written));
        List<Entry> evicted = [];
        lock (_gate)
        {
            // What an earlier cache kept has outlived its small queue: the main queue takes it, oldest at the tail.
            foreach ((Entry entry, _) in found)
            {
                Add(entry, main: true);
            }

            Evict(_regions, evicted);
            Evict(_data, evicted);
        }

        Delete(evicted);
    }

    /// <summary>Puts an entry at the head of the small queue, or of the main one, the newest place.</summary>
    private void Add(Entry entry, bool main)
    {
        _entries[entry.Name] = entry;
        Enqueue(entry, main);
        entry.Tier.Held += entry.Bytes;
        VortexTelemetry.SynopsisHolds(entry.Bytes);
    }

    private void Enqueue(Entry entry, bool main)
    {
        entry.Main = main;
        entry.Node = main ? entry.Tier.Main.AddFirst(entry) : entry.Tier.Small.AddFirst(entry);
        if (!main)
        {
            entry.Tier.SmallHeld += entry.Bytes;
        }
    }

    private void Dequeue(Entry entry)
    {
        (entry.Main ? entry.Tier.Main : entry.Tier.Small).Remove(entry.Node!);
        entry.Node = null;
        if (!entry.Main)
        {
            entry.Tier.SmallHeld -= entry.Bytes;
        }
    }

    /// <summary>Whether the cache holds the region of object <paramref name="uid"/>, without reading it: no hit counted, no string made.</summary>
    internal bool Holds(UInt128 uid, IndexSegment region)
    {
        ReadOnlySpan<char> name = NameOf(uid, region, stackalloc char[MaxNameLength]);
        lock (_gate)
        {
            return _entries.GetAlternateLookup<ReadOnlySpan<char>>().ContainsKey(name)
                || (_pending.Count > 0 && _pending.GetAlternateLookup<ReadOnlySpan<char>>().ContainsKey(name));
        }
    }

    /// <summary>Whether the cache holds the data segment <paramref name="segment"/> of object <paramref name="uid"/>, without reading it, as <see cref="Holds"/> does a region.</summary>
    internal bool HoldsData(UInt128 uid, IndexSegment segment)
    {
        ReadOnlySpan<char> name = DataNameOf(uid, segment, stackalloc char[MaxDataNameLength]);
        lock (_gate)
        {
            return _entries.GetAlternateLookup<ReadOnlySpan<char>>().ContainsKey(name)
                || (_pending.Count > 0 && _pending.GetAlternateLookup<ReadOnlySpan<char>>().ContainsKey(name));
        }
    }

    /// <summary>
    /// Drops entries past the capacity, S3-FIFO's way. While the small queue holds its tenth of the capacity or
    /// more, its oldest entry leaves it: to the main queue if it was read since it came in, dropped otherwise, its
    /// name kept among the ghosts. Then the main queue's oldest: back at its head with one read less while it has
    /// reads, dropped otherwise.
    /// </summary>
    private void Evict(Tier tier, List<Entry> evicted)
    {
        long smallCapacity = Math.Max(1, tier.Capacity / 10);
        while ((tier.Held > tier.Capacity || tier.Small.Count + tier.Main.Count > tier.MostEntries) && (tier.Small.Count > 0 || tier.Main.Count > 0))
        {
            if (tier.Small.Count > 0 && (tier.SmallHeld >= smallCapacity || tier.Main.Count == 0))
            {
                Entry oldest = tier.Small.Last!.Value;
                Dequeue(oldest);
                if (oldest.Hits > 0)
                {
                    oldest.Hits = 0;
                    Enqueue(oldest, main: true);
                    continue;
                }

                Evicted(oldest, evicted);
                tier.Ghosts[oldest.Name] = tier.Ghost.AddFirst((oldest.Name, oldest.Bytes));
                tier.GhostHeld += oldest.Bytes;
                while ((tier.GhostHeld > tier.Capacity - smallCapacity || tier.Ghost.Count > tier.MostEntries) && tier.Ghost.Last is { } forgotten)
                {
                    tier.Ghost.RemoveLast();
                    tier.Ghosts.Remove(forgotten.Value.Name);
                    tier.GhostHeld -= forgotten.Value.Bytes;
                }

                continue;
            }

            Entry last = tier.Main.Last!.Value;
            Dequeue(last);
            if (last.Hits > 0)
            {
                last.Hits--;
                Enqueue(last, main: true);
                continue;
            }

            Evicted(last, evicted);
        }
    }

    /// <summary>An entry dropped for the capacity, its file to delete once the gate is let go.</summary>
    private void Evicted(Entry entry, List<Entry> evicted)
    {
        Close(entry)?.Dispose();
        _entries.TryRemove(entry.Name, out _);
        entry.Tier.Held -= entry.Bytes;
        VortexTelemetry.SynopsisHolds(-entry.Bytes);
        evicted.Add(entry);
        VortexTelemetry.SynopsisEvicted();
    }

    private void Remove(Entry entry)
    {
        if (entry.Node is null || !_entries.TryRemove(entry.Name, out _))
        {
            return;
        }

        Close(entry)?.Dispose();
        Dequeue(entry);
        entry.Tier.Held -= entry.Bytes;
        VortexTelemetry.SynopsisHolds(-entry.Bytes);
    }

    private void Drop(Entry entry, bool corrupt)
    {
        lock (_gate)
        {
            Remove(entry);
            if (corrupt)
            {
                Interlocked.Increment(ref _corrupt);
                VortexTelemetry.SynopsisCorruption();
            }
        }

        Delete([entry]);
    }

    /// <summary>
    /// Deletes the files of the entries the cache let go, and tries again those an earlier deletion left. A file that does
    /// not go, which a reader still maps on Windows, stays counted among the bytes held, so that the cache keeps its disk
    /// within its capacity, and is tried again at the next eviction; one whose region the cache holds or writes again by
    /// then is forgotten, its file the region's once more.
    /// </summary>
    private void Delete(List<Entry> evicted)
    {
        List<Entry>? again = null;
        lock (_gate)
        {
            if (_doomed.Count > 0)
            {
                again = [];
                foreach (Entry doomed in _doomed)
                {
                    if (_entries.ContainsKey(doomed.Name) || _pending.ContainsKey(doomed.Name))
                    {
                        Uncount(doomed);
                    }
                    else
                    {
                        again.Add(doomed);
                    }
                }

                _doomed.Clear();
            }
        }

        foreach (Entry victim in evicted)
        {
            if (!Deleted(victim))
            {
                lock (_gate)
                {
                    _doomed.Add(victim);
                    victim.Tier.Held += victim.Bytes;
                    VortexTelemetry.SynopsisHolds(victim.Bytes);
                }
            }
        }

        foreach (Entry victim in again ?? [])
        {
            bool gone = Deleted(victim);
            lock (_gate)
            {
                if (gone)
                {
                    Uncount(victim);
                }
                else
                {
                    _doomed.Add(victim);
                }
            }
        }
    }

    /// <summary>Whether the file of an entry let go is deleted: false while the system refuses, or a test does (<see cref="DeleteFault"/>).</summary>
    private bool Deleted(Entry victim)
    {
        string path = PathOf(victim);
        return DeleteFault?.Invoke(path) != true && TryDelete(path);
    }

    /// <summary>
    /// A test's refusal to delete a file the cache let go, given its path, as the system refuses while another process
    /// holds the file without sharing its deletion: true refuses it. Null, the default, refuses none.
    /// </summary>
    internal Func<string, bool>? DeleteFault { get; set; }

    /// <summary>Takes the bytes of a file that went, or became an entry's again, out of those held. Under the gate.</summary>
    private void Uncount(Entry doomed)
    {
        doomed.Tier.Held -= doomed.Bytes;
        VortexTelemetry.SynopsisHolds(-doomed.Bytes);
    }

    /// <summary>Deletes a file; false when it is still there, the system refusing.</summary>
    private static bool TryDelete(string path)
    {
        try
        {
            System.IO.File.Delete(path);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// An entry: its file's name and shard, its bytes, its tier, its reads since it came in or last passed the main
    /// queue's tail, up to <see cref="MaxHits"/>, and its queue.
    /// </summary>
    private sealed class Entry(string name, string shard, long bytes, Tier tier)
    {
        internal string Name { get; } = name;

        internal string Shard { get; } = shard;

        internal long Bytes { get; } = bytes;

        /// <summary>The queues and the capacity it is kept within: the regions' or the data's.</summary>
        internal Tier Tier { get; } = tier;

        internal int Hits { get; set; }

        internal bool Main { get; set; }

        internal LinkedListNode<Entry>? Node { get; set; }

        /// <summary>The handle of its file, kept open from its first read while the cache holds it; null before.</summary>
        internal SafeFileHandle? Handle { get; set; }

        /// <summary>Its place among the entries whose handle is open, the most recently opened first.</summary>
        internal LinkedListNode<Entry>? OpenNode { get; set; }

        /// <summary>Its file mapped, while its handle is kept open: what a region read is a view of; null before.</summary>
        internal IO.MappedFileOwner? Map
        {
            get => Volatile.Read(ref MapField);
            set => Volatile.Write(ref MapField, value);
        }

        /// <summary>What <see cref="Map"/> keeps, read without the gate (<see cref="LeaseMap"/>): a field, for <see cref="Volatile.Read{T}(ref readonly T)"/>.</summary>
        internal IO.MappedFileOwner? MapField;

        /// <summary>The mapping whose bytes a read found to hold their region's checksum; null before one did.</summary>
        internal IO.MappedFileOwner? Verified { get; set; }
    }

    /// <summary>
    /// A file of another cache of the root, kept open: its name, its handle, its length, whether a read found its bytes to
    /// hold their checksum, and its place among those kept.
    /// </summary>
    private sealed class PeerFile(string name, SafeFileHandle handle, long length)
    {
        internal string Name { get; } = name;

        internal SafeFileHandle Handle { get; } = handle;

        internal long Length { get; } = length;

        private int _verified;

        /// <summary>Whether a read found the file's bytes to hold their checksum; set by any reader, read by every one.</summary>
        internal bool Verified
        {
            get => Volatile.Read(ref _verified) != 0;
            set => Volatile.Write(ref _verified, value ? 1 : 0);
        }

        internal LinkedListNode<PeerFile>? Node { get; set; }
    }

    /// <summary>
    /// A region waiting for its write: its entry to be, the buffer its reader handed over, held, and its reads meanwhile;
    /// or a page of a tree, in an array of its own.
    /// </summary>
    private sealed class Pending(Entry entry, SegmentOwner? owner, VortexBuffer bytes, byte[]? page)
    {
        internal Entry Entry { get; } = entry;

        /// <summary>What holds a region's buffer until its write; null for a page.</summary>
        internal SegmentOwner? Owner { get; } = owner;

        internal VortexBuffer Bytes { get; } = bytes;

        /// <summary>A page's bytes; null for a region.</summary>
        internal byte[]? Page { get; } = page;

        /// <summary>The bytes its write writes.</summary>
        internal ReadOnlySpan<byte> Span => Page is null ? Bytes.Span : new ReadOnlySpan<byte>(Page);

        /// <summary>Whether its file holds its checksum after its bytes: a plain object's data segment's.</summary>
        internal bool Checksummed { get; init; }

        internal int Hits { get; set; }
    }

    /// <summary>
    /// The entries kept within one capacity, S3-FIFO's way: the small queue, the main queue, and the names of those the
    /// small queue let go not long ago, with the bytes each holds. Under the gate.
    /// </summary>
    private sealed class Tier(long capacity)
    {
        /// <summary>
        /// A block of the disk, which a file takes one of at least: the capacity holds no more files than it holds blocks,
        /// and the entries and the ghosts of a tier are as many at most.
        /// </summary>
        internal const int EntryFloorBytes = 4096;

        /// <summary>The bytes its entries hold at most.</summary>
        internal long Capacity { get; } = capacity;

        /// <summary>The entries a tier keeps whatever its capacity: an index of some 650 KiB, which a small cache keeps by its bytes alone.</summary>
        internal const int LeastEntries = 1_024;

        /// <summary>
        /// The entries it keeps at most, and the ghosts: as many as its capacity holds blocks of the disk, and
        /// <see cref="LeastEntries"/> at the fewest. Bounded by bytes alone, ten gibibytes of regions of a few hundred bytes
        /// kept tens of millions of entries in memory, each some 400 bytes and each ghost some 250 (measured 2026-11-24).
        /// </summary>
        internal long MostEntries { get; } = Math.Max(LeastEntries, capacity / EntryFloorBytes);

        internal LinkedList<Entry> Small { get; } = new LinkedList<Entry>();

        internal LinkedList<Entry> Main { get; } = new LinkedList<Entry>();

        internal LinkedList<(string Name, long Bytes)> Ghost { get; } = new LinkedList<(string, long)>();

        internal Dictionary<string, LinkedListNode<(string Name, long Bytes)>> Ghosts { get; } =
            new Dictionary<string, LinkedListNode<(string Name, long Bytes)>>(StringComparer.Ordinal);

        /// <summary>The bytes of its entries on the disk, and of the files let go that did not go yet.</summary>
        internal long Held { get; set; }

        /// <summary>The bytes of its entries waiting for their write.</summary>
        internal long Pending { get; set; }

        internal long SmallHeld { get; set; }

        internal long GhostHeld { get; set; }
    }
}

/// <summary>The cache's count of hits, alone on its line whatever the place of the line's 128 bytes: 64 before it, 56 after.</summary>
[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Explicit, Size = 128)]
internal struct HitsLine
{
    [System.Runtime.InteropServices.FieldOffset(64)]
    internal long Value;
}
