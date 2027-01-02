using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO.Pipelines;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Advice;
using Vorticity.Buffers;
using Vorticity.IO;
using Vorticity.Types;

namespace Vorticity;

/// <summary>What a session owns: memory, caches, I/O concurrency, parallelism and extensions.</summary>
/// <remarks>Set inside <see cref="VortexSession.Create"/>; frozen when it returns.</remarks>
public sealed class VortexSessionOptions
{
    private SegmentCache? _segmentCache;
    private SynopsisCache? _synopsisCache;
    private int _maxConcurrentReads = 128;
    private int _maxDegreeOfParallelism;
    private long _indexCacheBytes = 64L * 1024 * 1024;
    private int _mappedFileCacheCount = 64;
    private bool _mapFiles = true;
    private QueryMemoryBudget? _memoryBudget;
    private QueryMemoryBudget? _jobMemoryBudget;
    private string? _scratchDirectory;
    private ScratchBudget? _scratchBudget;
    private VortexKeyring? _keyring;
    private bool _encryptFiles;
    private bool _refusePlaintext;
    private bool _keepDecompressedText;
    private bool _frozen;

    internal VortexSessionOptions()
    {
    }

    /// <summary>
    /// Segments kept across scans, one budget for every file of the session whose reads do I/O. Null,
    /// the default, shares the process's, <see cref="SegmentCache.Shared"/>, unless the session has a
    /// <see cref="Keyring"/>; a cache of 0 bytes keeps none.
    /// </summary>
    /// <remarks>
    /// A file does I/O when it is opened from an <see cref="ISegmentSource"/> that reads, or from a
    /// path while <see cref="MapFiles"/> is false. A mapped file, or bytes in memory, have nothing to
    /// keep: their segments are read where they lie.
    /// <para>
    /// A session with a keyring keeps the plaintext of the sealed files it reads in its cache: it
    /// shares none unless given one, which its host chooses to share or not.
    /// </para>
    /// </remarks>
    public SegmentCache? SegmentCache
    {
        get => _segmentCache;
        set => _segmentCache = Set(value);
    }

    /// <summary>
    /// The local disk's copy of what questions read of a dataset's objects without the rest of their data,
    /// their synopses' tables and directories, across the processes that open it in turn, or at once when they share a
    /// root (<see cref="SynopsisCache.OpenShared(string, long)"/>); null keeps none.
    /// The session owns it, and releases its directory when it is disposed.
    /// </summary>
    /// <remarks>
    /// Only the regions an object's table of contents declares with a checksum enter it, checked on every
    /// read from the disk. Of a sealed object it keeps the bytes the store holds, its trailer and the frames
    /// around those regions, which the reader decrypts and authenticates at each read: no key and no
    /// plaintext reach the disk.
    /// </remarks>
    public SynopsisCache? SynopsisCache
    {
        get => _synopsisCache;
        set => _synopsisCache = Set(value);
    }

    /// <summary>The most reads in flight across every scan of every file of the session whose reads do I/O: 128 by default.</summary>
    /// <remarks>
    /// As for <see cref="SegmentCache"/>: a file opened from an <see cref="ISegmentSource"/> that
    /// reads, or from a path while <see cref="MapFiles"/> is false. A mapped file faults its pages in
    /// instead of reading them, and bytes in memory are not read at all.
    /// <para>
    /// Over an object store, what keeps a link busy is its bandwidth times its latency in flight: a pass
    /// reads ahead the splits that hold 16 MiB, up to sixty-four of them, and the objects a question's
    /// synopses answer are read as many at once as this bound lets. Sixteen left a store 5 ms away to
    /// bound a scan of rows by its latency. A store's transport bounds its own connections besides.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The value is not positive.</exception>
    public int MaxConcurrentReads
    {
        get => _maxConcurrentReads;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
            _maxConcurrentReads = Set(value);
        }
    }

    /// <summary>
    /// The cores the session computes on at once, all of its work together: the lanes every writer, every scan's decode ahead
    /// of its consumer and every compaction job of the session share, whose helpers join a piece of work only on a lane free.
    /// Also the degree each of them starts with, unless its <see cref="ScanOptions.DegreeOfParallelism"/> or its
    /// <see cref="VortexWriteOptions.DegreeOfParallelism"/> says otherwise. 0, the default, for the cores the process has: the
    /// machine's, or its container's.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The sessions left at 0 share the same lanes, the process's, so that two of them take the machine once and not twice.
    /// A session given a number has as many lanes of its own, beside any other session's.
    /// </para>
    /// <para>
    /// The process's cores are what <see cref="Environment.ProcessorCount"/> says: a container's limit rounded up to a whole
    /// core, and the cores the process may run on. On Linux they are read again every second, and follow a container given more
    /// or fewer while it runs, unless the host set <c>DOTNET_PROCESSOR_COUNT</c>.
    /// </para>
    /// <para>
    /// All the work of the session counts together: the questions its callers await, however many at once, their scans'
    /// decodes, the writers and the compactions. What finds no core free waits for one, without a thread. A scan at 1 decodes
    /// a batch when its caller asks for it, whatever its <see cref="ScanOptions.Prefetch"/>.
    /// </para>
    /// <para>
    /// The number may change while the session works: <see cref="VortexSession.MaxDegreeOfParallelism"/>.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
    public int MaxDegreeOfParallelism
    {
        get => _maxDegreeOfParallelism;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _maxDegreeOfParallelism = Set(value);
        }
    }

    /// <summary>The lanes a session of these options has.</summary>
    internal int Degree => _maxDegreeOfParallelism > 0 ? _maxDegreeOfParallelism : Execution.LaneBudget.Process.Lanes;

    /// <summary>The lanes of a session of these options: its own when it is given a number, the process's otherwise.</summary>
    internal Execution.LaneBudget Lanes() => _maxDegreeOfParallelism > 0 ? new Execution.LaneBudget(_maxDegreeOfParallelism) : Execution.LaneBudget.Process;

    /// <summary>The bytes of decoded index runs a file of the session keeps.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
    public long IndexCacheBytes
    {
        get => _indexCacheBytes;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _indexCacheBytes = Set(value);
        }
    }

    /// <summary>
    /// How many files opened from a path the session keeps mapped once they are closed, so that
    /// opening one again takes over its mapping and every page already mapped in it; 0 keeps none.
    /// </summary>
    /// <remarks>
    /// A kept file is recognized by its device and inode, on Windows by its volume and file id, and
    /// mapped again when its length changed. A file deleted once closed keeps its disk space for as
    /// long as its mapping is kept: until files mapped since fill the cache, or until
    /// <see cref="VortexSession.ReleaseMappedFiles"/>. On Windows a kept file can be deleted and
    /// replaced under its name, but another writer can neither cut it short nor overwrite it from
    /// its start, <c>File.WriteAllBytes</c> included, until the session lets it go; the writers of
    /// this library let it go themselves. None is kept where the platform cannot tell one file from
    /// another, nor when <see cref="MapFiles"/> is false.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
    public int MappedFileCacheCount
    {
        get => _mappedFileCacheCount;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _mappedFileCacheCount = Set(value);
        }
    }

    /// <summary>
    /// Whether a file opened from a path is mapped into memory by its first scan; true by default.
    /// False reads it positionally, as a <see cref="FileSegmentSource"/> does, through the session's
    /// <see cref="SegmentCache"/> and <see cref="MaxConcurrentReads"/>, and keeps no file mapped.
    /// </summary>
    /// <remarks>
    /// A mapping serves reads faster and with no buffer per batch. On Linux and macOS, though, a file
    /// cut short while it is mapped faults on the pages past its new end, and the fault kills the
    /// process. A writer of this library cannot cut a file a reader holds open; another process, or
    /// a writer that shares the file, can. Windows refuses the cut to the writer instead, as long as
    /// the file is mapped, kept mappings included. Positional reads turn that into a
    /// <see cref="VortexFormatException"/> on the read: the choice of a service that reads files
    /// others may truncate. A 32-bit process reads positionally whatever this says: it has no addresses to
    /// spare for whole files.
    /// </remarks>
    public bool MapFiles
    {
        get => _mapFiles;
        set => _mapFiles = Set(value);
    }

    /// <summary>
    /// The memory the session's queries and scans share with those of every session given the same budget:
    /// the segments a scan reads and the batches it builds until it ends, the tables of a query's groups and
    /// what its merges build. Null, the default, shares the process's, a margin under the memory the
    /// process may use.
    /// </summary>
    /// <remarks>
    /// The budget is never passed, and a lack of memory fails no query: what can leave the memory goes to
    /// <see cref="ScratchDirectory"/>, or the query waits for what the others give back. Only what nothing cuts, a value or
    /// a block of a file larger than the budget, fails with a <see cref="VortexMemoryException"/>. The budget is the host's:
    /// disposing the session leaves it to the others.
    /// </remarks>
    public QueryMemoryBudget? MemoryBudget
    {
        get => _memoryBudget;
        set => _memoryBudget = Set(value);
    }

    /// <summary>
    /// The memory the session's background jobs and writers share with those of every session given the same budget: the
    /// merges of a dataset's levels, its consolidations, the stores of its appends, a file writer's blocks. Null, the
    /// default, gives them half the process's limit, carved out of it and read again as the limit moves: what the rest of
    /// the process holds does not take a job's room. A host that wants another share sets one here.
    /// </summary>
    /// <remarks>
    /// Short of memory, a compaction job does less ahead, waits, then ends at the key it reached and commits what it merged; an
    /// append writes its largest part sooner, and a file's writer what it gathered: they take longer, and do not fail. What a
    /// writer takes in the middle of a chunk may pass the budget, for the time of a chunk. The budget is the host's:
    /// disposing the session leaves it to the others.
    /// </remarks>
    public QueryMemoryBudget? JobMemoryBudget
    {
        get => _jobMemoryBudget;
        set => _jobMemoryBudget = Set(value);
    }

    /// <summary>
    /// Where a query writes what its memory budget has no room for, and a writer the runs of its indexes: a local
    /// directory, never an object store. Null, the default, is the system's temporary directory, or, when that lies
    /// on a file system in memory as <c>/tmp</c> does on recent Linux, the user's cache's on a disk:
    /// <c>$XDG_CACHE_HOME/vorticity</c>, or <c>~/.cache/vorticity</c>.
    /// </summary>
    /// <remarks>
    /// A directory named on a file system in memory (<c>tmpfs</c>) is refused: writing there would take
    /// the memory it gives back. The process's queries together take at most 90 % of the directory's free
    /// space; past it, the query fails with a <see cref="VortexMemoryException"/>. A query's file has
    /// no name once open, outside Windows, which deletes it on close: none is left behind.
    /// </remarks>
    public string? ScratchDirectory
    {
        get => _scratchDirectory;
        set => _scratchDirectory = Set(value);
    }

    /// <summary>
    /// The scratch the session's queries share with those of every session given the same budget: what they write to
    /// <see cref="ScratchDirectory"/> for want of memory. Null, the
    /// default, bounds them by the directory's free space alone, a tenth of it kept.
    /// </summary>
    /// <remarks>
    /// A query that needs more scratch than its budget grants fails with a
    /// <see cref="VortexMemoryException"/>, its files gone. Give a pod's queries one under its
    /// <c>ephemeral-storage</c> limit, which the free space of its disk does not show. The budget is
    /// the host's: disposing the session leaves it to the others.
    /// </remarks>
    public ScratchBudget? ScratchBudget
    {
        get => _scratchBudget;
        set => _scratchBudget = Set(value);
    }

    /// <summary>
    /// The keys the session seals files with and opens sealed files with; null, the default, opens
    /// none and seals none. A sealed file opens whenever its key is in the ring, whatever
    /// <see cref="EncryptFiles"/> and <see cref="RefusePlaintext"/> say, and a plain file opens too
    /// unless <see cref="RefusePlaintext"/> is set: a ring alone does not tell sealed data from bytes
    /// put in its place.
    /// </summary>
    /// <remarks>
    /// The keyring is the host's: disposing the session leaves it alone, and wipes only the data keys
    /// the session drew from it or unwrapped with it. A sealed file is read positionally and never
    /// mapped, through the session's <see cref="SegmentCache"/>, which then holds plaintext.
    /// </remarks>
    public VortexKeyring? Keyring
    {
        get => _keyring;
        set => _keyring = Set(value);
    }

    /// <summary>
    /// Whether every file the session writes is sealed under <see cref="Keyring"/>: to a path or to a
    /// caller's pipe. False by default. A session that seals appends to no file yet.
    /// </summary>
    public bool EncryptFiles
    {
        get => _encryptFiles;
        set => _encryptFiles = Set(value);
    }

    /// <summary>
    /// Whether a plain file is refused at open, so that a reader that expects sealed data cannot be
    /// handed plain bytes in their place. False by default.
    /// </summary>
    public bool RefusePlaintext
    {
        get => _refusePlaintext;
        set => _refusePlaintext = Set(value);
    }

    /// <summary>The extension dtypes this session knows beyond the frozen editions.</summary>
    public VortexExtensionRegistry Extensions { get; } = new VortexExtensionRegistry();

    /// <summary>
    /// The object stores the session opens locations with, <c>s3://bucket/key</c> and the like. The
    /// session disposes the stores it builds for a scheme, never the ones registered with it. None by
    /// default: a library opens no connection and reads no credential on a host that did not ask.
    /// </summary>
    public ObjectStoreRegistry ObjectStores { get; } = new ObjectStoreRegistry();

    /// <summary>
    /// Whether the texts zstd compressed are kept decompressed in the session's <see cref="SegmentCache"/>, for the questions
    /// that read them again. False by default.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A filter on a text, or an order by one, spends most of its time decompressing it, each time it is asked. Kept, a text
    /// takes several times its bytes in the file, of the memory the work leaves: the cache gives it back when a question
    /// needs the room, or once nothing read it for a while.
    /// </para>
    /// <para>
    /// A text is kept from the second time it is decompressed, so that a question asked once pushes nothing out. A mapped
    /// file's are kept as well, whose segments the cache does not hold. A session with no cache, as one with a
    /// <see cref="Keyring"/> that was given none, keeps none.
    /// </para>
    /// </remarks>
    public bool KeepDecompressedText
    {
        get => _keepDecompressedText;
        set => _keepDecompressedText = Set(value);
    }

    /// <summary>The cache the session's reads go through: the one given, the process's when none is and the session has no keyring, none for a cache of 0 bytes.</summary>
    internal SegmentCache? ReadCache => _segmentCache switch
    {
        null => _keyring is null ? SegmentCache.Shared : null,
        { CapacityBytes: 0 } => null,
        { } given => given,
    };

    internal void Freeze()
    {
        if ((_encryptFiles || _refusePlaintext) && _keyring is null)
        {
            throw new InvalidOperationException(
                "EncryptFiles and RefusePlaintext need a Keyring: set VortexSessionOptions.Keyring too.");
        }

        if (_keyring is not null && !System.Security.Cryptography.AesGcm.IsSupported)
        {
            throw new PlatformNotSupportedException(
                "This platform has no AES-GCM, so a session can neither seal files nor open sealed ones.");
        }

        _frozen = true;
        Extensions.Freeze();
        ObjectStores.Freeze();
    }

    private T Set<T>(T value)
    {
        if (_frozen)
        {
            throw new InvalidOperationException("The session is created; its options are frozen. Set them inside VortexSession.Create.");
        }

        return value;
    }
}

/// <summary>
/// The context every file, scan and writer runs in: one memory pool, one segment cache, one bound on
/// reads in flight, one degree of parallelism, one set of extensions.
/// </summary>
/// <remarks>
/// A session is thread-safe and meant to be shared by every request of a process.
/// <see cref="Default"/> is immutable and is what <see cref="VortexFile.OpenAsync(string, CancellationToken)"/> uses.
/// </remarks>
public sealed class VortexSession : IAsyncDisposable
{
    private readonly ConcurrentDictionary<VortexFile, string> _open = new();

    // The lanes the session's work takes now, and its own once it was given a number, changed under the gate.
    private readonly Lock _degreeGate = new Lock();
    private Execution.LaneBudget _lanes;
    private Execution.LaneBudget? _own;
    private int _disposed;

    private VortexSession(VortexSessionOptions options)
    {
        Options = options;
        ReadGate = new SemaphoreSlim(options.MaxConcurrentReads, options.MaxConcurrentReads);
        _lanes = options.Lanes();
        _own = ReferenceEquals(_lanes, Execution.LaneBudget.Process) ? null : _lanes;
        Mappings = MapsFiles && options.MappedFileCacheCount > 0 && FileInode.IsSupported
            ? new MappedFileCache(options.MappedFileCacheCount)
            : null;
        Keys = options.Keyring is { } keyring ? new Sealing.SessionKeys(keyring) : null;
    }

    /// <summary>
    /// The process-wide session: the shared pool, no segment cache, 128 reads in flight, the cores
    /// the process has, no extensions, 64 closed files kept mapped.
    /// </summary>
    public static VortexSession Default { get; } = CreateDefault();

    /// <summary>What this session owns, frozen.</summary>
    public VortexSessionOptions Options { get; }

    /// <summary>
    /// The cores the session's work computes on now, all of it together:
    /// <see cref="VortexSessionOptions.MaxDegreeOfParallelism"/> as the session was created, until it is set here. Set to 0,
    /// it is the cores the process has, which the sessions given no number share.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The work that runs follows a new number: more cores go at once to what waits for one, and what computes on those past a
    /// lower number stops there, between two batches of a question or two runs of a compaction. A question cuts its work for
    /// the number there is as it starts, and takes no more cores than that to its end.
    /// </para>
    /// <para>
    /// A session that goes from the process's cores to a number of its own, or back, does so for what starts from then on:
    /// what runs already ends on the cores it began with, and so does what a file being written has left to write.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
    /// <exception cref="InvalidOperationException">The session is <see cref="Default"/>, which is every caller's of the process.</exception>
    public int MaxDegreeOfParallelism
    {
        get => Lanes.Lanes;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            if (ReferenceEquals(this, Default))
            {
                throw new InvalidOperationException("The default session is every caller's of the process: create a session to give its work a number of cores.");
            }

            lock (_degreeGate)
            {
                if (value == 0)
                {
                    _lanes = Execution.LaneBudget.Process;
                    return;
                }

                if (_own is { } own)
                {
                    own.Resize(value);
                }

                _lanes = _own ??= new Execution.LaneBudget(value);
            }
        }
    }

    /// <summary>
    /// Whether a file opened from a path is mapped: when the options say so, in a 64-bit process. A 32-bit one has two to
    /// four gigabytes of addresses for its heap, its libraries and every mapping, which a few files of a scan would take.
    /// </summary>
    internal bool MapsFiles => Options.MapFiles && IntPtr.Size == sizeof(long);

    /// <summary>The bound on reads in flight across the session.</summary>
    internal SemaphoreSlim ReadGate { get; }

    /// <summary>
    /// The lanes everything the session computes on takes, <see cref="MaxDegreeOfParallelism"/> of them: its callers'
    /// questions and writes, a writer's helpers and its blocks in flight, a scan's splits decoded ahead of its consumer, a
    /// compaction job's merge and its inputs' decodes. The bound reads in flight have in <see cref="ReadGate"/>, on the
    /// processors.
    /// </summary>
    /// <remarks>
    /// A question's own flow is one of its degree: a scan at degree <c>N</c> decodes on <c>N − 1</c> lanes at most beside the
    /// step its caller awaits, and a writer's helpers join its caller's call up to the degree. A job holds a lane for its own
    /// flow.
    /// </remarks>
    internal Execution.LaneBudget Lanes => Volatile.Read(ref _lanes);

    /// <summary>The degree its scans, its writers and its jobs start with, unless one of them says its own (<see cref="DegreeOf"/>): its lanes.</summary>
    internal int Degree => Lanes.Lanes;

    /// <summary>The degree of a piece of work whose options ask for <paramref name="asked"/>, where 0 takes the session's.</summary>
    internal int DegreeOf(int asked) => Lanes.DegreeOf(asked);

    /// <summary>The files kept mapped once closed, or null when the session keeps none.</summary>
    internal MappedFileCache? Mappings { get; }

    /// <summary>The data keys the session holds, or null when it has no keyring.</summary>
    internal Sealing.SessionKeys? Keys { get; }

    /// <summary>Whether the files the session writes are sealed.</summary>
    internal bool Seals => Keys is not null && Options.EncryptFiles;

    /// <summary>A session configured by <paramref name="configure"/>.</summary>
    /// <param name="configure">Sets the options; they are frozen when it returns.</param>
    /// <returns>The session; the caller disposes it once every file it opened is disposed.</returns>
    public static VortexSession Create(Action<VortexSessionOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        VortexSessionOptions options = new VortexSessionOptions();
        configure(options);
        options.Freeze();
        return new VortexSession(options);
    }

    /// <summary>
    /// Opens the file at <paramref name="path"/>: its tail read positionally, the file mapped into
    /// memory by the first scan that reads data, and kept mapped once closed for the next open of
    /// the same file, as <see cref="VortexSessionOptions.MappedFileCacheCount"/> says; or every read
    /// positional, when <see cref="VortexSessionOptions.MapFiles"/> is false. A location,
    /// <c>s3://bucket/key</c> and the like, opens the object through the store the session's
    /// <see cref="VortexSessionOptions.ObjectStores"/> resolve it with: its tail and its length in one
    /// request on a store that reads suffixes.
    /// </summary>
    /// <param name="path">A local file path, or a location.</param>
    /// <param name="options">What the open reads, trusts and refuses; null for the defaults.</param>
    /// <param name="cancellationToken">Cancels the open.</param>
    /// <returns>The open file; the caller disposes it.</returns>
    /// <exception cref="VortexFormatException">The file is not a well-formed Vortex file.</exception>
    /// <exception cref="InvalidOperationException">No store of the session serves the location.</exception>
    /// <exception cref="ObjectNotFoundException">The location names no object.</exception>
    /// <remarks>
    /// A local file's tail is read asynchronously where the system does not serve it at once, so the open
    /// may end on a thread of the pool. The frames below it are the process's; this one is the runtime's
    /// own, so that a caller that cannot await, a console's entry or a test's setup, may block on the open
    /// with <c>GetAwaiter().GetResult()</c> as before: an open allocates far more than its frame.
    /// </remarks>
    public async ValueTask<VortexFile> OpenAsync(string path, VortexOpenOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(path);
        ThrowIfDisposed();
        if (ObjectStoreRegistry.IsLocation(path))
        {
            (IObjectStore store, string key) = Options.ObjectStores.Locate(path);
            ObjectStoreSource source = new ObjectStoreSource(store, key);
            return await OpenReaderAsync(source, path, options, cancellationToken, ownedHere: true).ConfigureAwait(false);
        }

        VortexFile file = await VortexFile.OpenAsync(path, Effective(options), this, cancellationToken).ConfigureAwait(false);
        await AttachAsync(file, path).ConfigureAwait(false);
        return file;
    }

    /// <summary>Opens a file over <paramref name="source"/>, which the file then owns.</summary>
    /// <param name="source">Where the bytes come from.</param>
    /// <param name="options">What the open reads, trusts and refuses; null for the defaults.</param>
    /// <param name="cancellationToken">Cancels the open.</param>
    /// <returns>The open file; disposing it disposes the source.</returns>
    /// <exception cref="VortexFormatException">The bytes are not a well-formed Vortex file.</exception>
    public ValueTask<VortexFile> OpenAsync(ISegmentSource source, VortexOpenOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ThrowIfDisposed();
        ISegmentReader reader = source as ISegmentReader ?? new SourceReader(source, ownsSource: true);
        return OpenReaderAsync(reader, source.GetType().Name, options, cancellationToken);
    }

    /// <summary>Opens a file over <paramref name="reader"/>, sealed or plain, which the file then owns unless the options leave it open.</summary>
    private async ValueTask<VortexFile> OpenReaderAsync(ISegmentReader reader, string name, VortexOpenOptions? options, CancellationToken cancellationToken, bool ownedHere = false)
    {
        VortexOpenOptions effective = Effective(options);
        if (ownedHere && effective.LeaveSourceOpen)
        {
            // A reader the session made for a location is nobody else's to dispose.
            effective = effective with { LeaveSourceOpen = false };
        }

        VortexTornTail? torn = null;
        if (Keys is not null)
        {
            bool ownsSource = !effective.LeaveSourceOpen;
            ISegmentReader opened;
            try
            {
                (opened, torn) = await Sealing.SealedFiles.ReaderAsync(
                    reader, ownsSource, this, name, effective.TornTail, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                if (ownsSource)
                {
                    await reader.DisposeAsync().ConfigureAwait(false);
                }

                throw;
            }

            // The file owns the sealed reader, which owns the caller's source as the options say.
            if (!ReferenceEquals(opened, reader))
            {
                reader = opened;
                effective = effective with { LeaveSourceOpen = false };
            }
        }

        VortexFile file = await VortexFile.OpenAsync(SessionReader.Wrap(reader, this), effective, cancellationToken).ConfigureAwait(false);
        if (torn is not null)
        {
            file.TornTail = torn;
        }

        await AttachAsync(file, name).ConfigureAwait(false);
        return file;
    }

    /// <summary>
    /// Writes the plaintext of the sealed file at <paramref name="path"/> to <paramref name="destination"/>:
    /// byte for byte the Vortex file its writer would have written plain, which any Vortex reader opens.
    /// </summary>
    /// <param name="path">A sealed file whose key the session's keyring holds.</param>
    /// <param name="destination">Where the plaintext goes; the caller disposes it.</param>
    /// <param name="cancellationToken">Cancels the reads and the writes.</param>
    /// <returns>A task that completes when every byte is written.</returns>
    /// <exception cref="InvalidOperationException">The session holds no keyring.</exception>
    /// <exception cref="VortexFormatException">The file is not sealed.</exception>
    /// <exception cref="VortexEncryptionException">The file's key is not in the ring, or the file was altered.</exception>
    public async ValueTask DecryptAsync(string path, System.IO.Stream destination, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(destination);
        ThrowIfDisposed();
        Sealing.SessionKeys keys = Keys ?? throw new InvalidOperationException(
            "The session holds no keyring, so it opens no sealed file: set VortexSessionOptions.Keyring.");
        const int Chunk = 4 << 20;
        FileSegmentSource file = new FileSegmentSource(path);
        Sealing.SealedSegmentReader reader;
        try
        {
            reader = await Sealing.SealedSegmentReader.OpenAsync(file, ownsInner: true, keys.UnwrapAsync, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await file.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        await using (reader.ConfigureAwait(false))
        {
            long length = await reader.GetLengthAsync(cancellationToken).ConfigureAwait(false);
            for (long at = 0; at < length; at += Chunk)
            {
                // Written from the reader's block where it lies. A copy of it, cleared once written, left the block's own
                // plaintext as it was: the reader's blocks go back to the pool as every read's do.
                int wanted = (int)Math.Min(Chunk, length - at);
                SegmentOwner owner = await reader.ReadRangeAsync(at, wanted, 1, cancellationToken).ConfigureAwait(false);
                using SegmentLease lease = SegmentOwnerMemory.Lease(owner);
                await destination.WriteAsync(lease.Memory[..wanted], cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Starts a file at <paramref name="path"/>, which replaces whatever is there once it completes:
    /// until then the path holds what it held, and a file given up leaves it so.
    /// </summary>
    /// <remarks>
    /// The file is written beside the destination, as <c>.name.token.tmp</c>, and renamed over it,
    /// so its directory must be writable. A symbolic link is written through to its target, and a
    /// file replaced passes its Unix permissions on. A process that dies before completing leaves
    /// that file behind. A location, <c>s3://bucket/key</c> and the like, is written to the store the
    /// session's <see cref="VortexSessionOptions.ObjectStores"/> resolve it with: the object appears
    /// whole when the writer completes, or not at all, and an upload in parts is aborted with the file.
    /// </remarks>
    /// <param name="path">The destination: a path, or a location.</param>
    /// <param name="schema">The file's columns.</param>
    /// <param name="options">What the file looks like; null for the defaults.</param>
    /// <returns>The writer; the caller completes and disposes it. Disposed without completing, it deletes what it wrote and leaves the path as it was.</returns>
    /// <exception cref="ArgumentException">A hint or an index names a column the schema does not have, or the metadata does not fit a postscript.</exception>
    /// <exception cref="VortexUnsupportedException">The schema names a component the target edition does not carry.</exception>
    public VortexFileWriter CreateWriter(string path, VortexSchema schema, VortexWriteOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(schema);
        ThrowIfDisposed();
        if (ObjectStoreRegistry.IsLocation(path))
        {
            return CreateLocationWriter(path, schema, options);
        }

        VortexFileWriter writer = VortexFileWriter.Create(path, VortexTypes.ToDType(schema, new DTypeArena()), options ?? VortexWriteOptions.Default, this);
        writer.Declare(schema);
        return writer;
    }

    /// <summary>
    /// A writer into a pipe whose reader is the store's put of the object at <paramref name="location"/>:
    /// held up to the store's part threshold and sent whole at completion, or sent in parts as they fill,
    /// the pipe's backpressure slowing the writer when the link is the bottleneck. The put replaces the
    /// object, as a path's file is replaced, and the writer's abandon cancels it, its parts in flight
    /// included.
    /// </summary>
    private VortexFileWriter CreateLocationWriter(string location, VortexSchema schema, VortexWriteOptions? options)
    {
        (IObjectStore store, string key) = Options.ObjectStores.Locate(location);
        Pipe pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 4 << 20, resumeWriterThreshold: 2 << 20, useSynchronizationContext: false));
        VortexFileWriter writer = VortexFileWriter.Create(pipe.Writer, VortexTypes.ToDType(schema, new DTypeArena()), options ?? VortexWriteOptions.Default, this);
        CancellationTokenSource abandoned = new CancellationTokenSource();
        Task upload;
        try
        {
            writer.Declare(schema);
            upload = store.PutAsync(key, pipe.Reader, -1, PutCondition.None, abandoned.Token).AsTask();
        }
        catch
        {
            // A store that refuses before it hands back its upload: the writer is given up, as a writer no one completes is.
            abandoned.Dispose();
            writer.Abandon();
            throw;
        }

        writer.UploadTo(upload, abandoned);
        return writer;
    }

    /// <summary>Starts a file at <paramref name="path"/> whose columns are the members of <typeparamref name="TRecord"/>.</summary>
    /// <typeparam name="TRecord">The record type; its schema is the file's.</typeparam>
    /// <param name="path">The destination, replaced once the file completes.</param>
    /// <param name="options">What the file looks like; null for the defaults.</param>
    /// <returns>The writer; the caller completes and disposes it. Disposed without completing, it deletes what it wrote and leaves the path as it was.</returns>
    /// <exception cref="ArgumentException">A hint or an index names a column the record does not have.</exception>
    public VortexFileWriter CreateWriter<TRecord>(string path, VortexWriteOptions? options = null)
        where TRecord : IVortexRecord<TRecord>
    {
        VortexFileWriter writer = CreateWriter(path, TRecord.Schema, options);
        try
        {
            writer.Builder<TRecord>();
        }
        catch
        {
            writer.Abandon();
            throw;
        }

        return writer;
    }

    /// <summary>Starts a file written to <paramref name="sink"/>: a file, a socket, a multipart upload.</summary>
    /// <param name="sink">
    /// Where the bytes go; <c>FlushAsync</c> waits for it to accept them. The writer completes the
    /// pipe when the file is whole, and completes it with an error when the file is abandoned.
    /// </param>
    /// <param name="schema">The file's columns.</param>
    /// <param name="options">What the file looks like; null for the defaults.</param>
    /// <returns>The writer; the caller completes and disposes it.</returns>
    /// <exception cref="ArgumentException">A hint or an index names a column the schema does not have, or the metadata does not fit a postscript.</exception>
    public VortexFileWriter CreateWriter(PipeWriter sink, VortexSchema schema, VortexWriteOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(sink);
        ArgumentNullException.ThrowIfNull(schema);
        ThrowIfDisposed();
        VortexFileWriter writer = VortexFileWriter.Create(sink, VortexTypes.ToDType(schema, new DTypeArena()), options ?? VortexWriteOptions.Default, this);
        writer.Declare(schema);
        return writer;
    }

    /// <summary>Opens the file at <paramref name="path"/> to append rows to it.</summary>
    /// <param name="path">A file this library wrote, or one of the same shape, on a local path.</param>
    /// <param name="options">What the new rows look like; null takes the file's own policy.</param>
    /// <param name="cancellationToken">Cancels the reads and the first writes.</param>
    /// <returns>
    /// The writer, positioned after the file's rows; <c>RowCount</c> says where the append resumes.
    /// Abandoned, or disposed without completing, it truncates the file back to what it was.
    /// </returns>
    /// <exception cref="VortexUnsupportedException">The file's layout is not one this library can continue.</exception>
    /// <exception cref="NotSupportedException">
    /// The path is a location: an object in a store cannot grow, so a file there is written again
    /// rather than appended to, and rows that keep coming belong in a dataset.
    /// </exception>
    public ValueTask<VortexFileWriter> OpenWriterAsync(string path, VortexWriteOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(path);
        ThrowIfDisposed();
        return VortexFileWriter.AppendInSessionAsync(path, options, this, cancellationToken);
    }

    /// <summary>
    /// Indexes the file at <paramref name="path"/> under <paramref name="policy"/> and appends the runs
    /// behind it, as <see cref="VortexFileIndexer.AppendIndexesAsync(string, IndexPolicy, CancellationToken)"/> does, in this session: a sealed
    /// file takes them as an epoch of its own, under the data key it names.
    /// </summary>
    /// <param name="path">A file this library wrote, or one of the same shape.</param>
    /// <param name="policy">What to build.</param>
    /// <param name="cancellationToken">Cancels the read and the build; the copy behind the file, once begun, completes.</param>
    /// <returns>What became of every index the policy asked for.</returns>
    /// <exception cref="VortexEncryptionException">The file is sealed and its key cannot be had, or it is plain and the session seals what it writes.</exception>
    public ValueTask<IReadOnlyList<IndexWriteReport>> AppendIndexesAsync(string path, IndexPolicy policy, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        return VortexFileIndexer.AppendIndexesAsync(path, policy, this, cancellationToken);
    }

    /// <summary>
    /// Indexes the rows <paramref name="rows"/> of the file at <paramref name="path"/> into a fragment,
    /// as <see cref="VortexFileIndexer.BuildFragmentAsync(string, IndexPolicy, RowRange?, CancellationToken)"/>
    /// does, in this session: the fragment of a sealed file, or one built in a session that seals what
    /// it writes, is sealed, and opens in a session whose keyring holds its key.
    /// </summary>
    /// <param name="path">The file, read and never written.</param>
    /// <param name="policy">What to build.</param>
    /// <param name="rows">The rows to index, whole blocks; null for the whole file.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The fragment, and what became of every index the policy asked for.</returns>
    /// <exception cref="VortexEncryptionException">The file is sealed and its key cannot be had.</exception>
    public ValueTask<IndexFragment> BuildFragmentAsync(string path, IndexPolicy policy, RowRange? rows = null, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        return VortexFileIndexer.BuildFragmentAsync(path, policy, rows, this, cancellationToken);
    }

    /// <summary>
    /// Measures, on a sample of <paramref name="file"/>, every way the writer can write each of its
    /// columns, and ranks them for the reads <paramref name="goal"/> describes.
    /// </summary>
    /// <param name="file">The data to advise on: a table, whose columns of booleans, numbers, text and binary are measured.</param>
    /// <param name="goal">The reads the files written from such data will serve; null for <see cref="EncodingGoal.Default"/>.</param>
    /// <param name="cancellationToken">Cancels the measurement.</param>
    /// <returns>Per column, the candidates measured and the one to take; and the options that take them.</returns>
    /// <remarks>
    /// A measurement, made once for a kind of data and not for every file: each candidate is a write
    /// and some reads of the sample, on this machine. The advice moves with the machine, and the
    /// write that takes it is as exact as any other.
    /// </remarks>
    /// <exception cref="ArgumentException">The file's root is not a struct.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A value of <paramref name="goal"/> describes no goal.</exception>
    public ValueTask<EncodingAdvice> AdviseAsync(VortexFile file, EncodingGoal? goal = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(file);
        ThrowIfDisposed();
        return EncodingAdvisor.AdviseAsync(file, goal ?? EncodingGoal.Default, this, cancellationToken);
    }

    /// <summary>
    /// Measures, on a sample of <paramref name="rows"/>, every way the writer can write each column of
    /// <typeparamref name="TRecord"/>, and ranks them for the reads <paramref name="goal"/> describes.
    /// </summary>
    /// <typeparam name="TRecord">The record type; its schema is the columns advised on.</typeparam>
    /// <param name="rows">The data to advise on; only the sample's rows are written, into memory.</param>
    /// <param name="goal">The reads the files written from such data will serve; null for <see cref="EncodingGoal.Default"/>.</param>
    /// <param name="cancellationToken">Cancels the measurement.</param>
    /// <returns>Per column, the candidates measured and the one to take; and the options that take them.</returns>
    /// <exception cref="ArgumentOutOfRangeException">A value of <paramref name="goal"/> describes no goal.</exception>
    public ValueTask<EncodingAdvice> AdviseAsync<TRecord>(ReadOnlyMemory<TRecord> rows, EncodingGoal? goal = null, CancellationToken cancellationToken = default)
        where TRecord : IVortexRecord<TRecord>
    {
        ThrowIfDisposed();
        return EncodingAdvisor.AdviseAsync(rows, goal ?? EncodingGoal.Default, this, cancellationToken);
    }

    /// <summary>
    /// Lets go of the files the session keeps mapped once closed, <see cref="Default"/>'s included:
    /// a file deleted since it was closed gets its disk space back. The files still open keep
    /// reading, and the next open of a file let go maps it again.
    /// </summary>
    public void ReleaseMappedFiles() => Mappings?.Clear();

    /// <summary>
    /// Clears the segment cache, lets the kept mappings go, trims the pool and disposes the object
    /// stores the session built for a scheme. A file of the session still open makes this throw.
    /// </summary>
    /// <returns>A task that completes when the stores are disposed.</returns>
    /// <exception cref="InvalidOperationException">A file opened through the session is still open.</exception>
    public ValueTask DisposeAsync()
    {
        if (ReferenceEquals(this, Default))
        {
            return ValueTask.CompletedTask;
        }

        lock (_open)
        {
            foreach ((VortexFile _, string name) in _open)
            {
                throw new InvalidOperationException($"The session still has '{name}' open; dispose every file before the session.");
            }

            if (_disposed != 0)
            {
                return ValueTask.CompletedTask;
            }

            Volatile.Write(ref _disposed, 1);
        }

        return DisposeOwnedAsync();
    }

    /// <summary>What the session owns let go, once its dispose is past the files it had open: the synopsis cache's writers awaited.</summary>
    private async ValueTask DisposeOwnedAsync()
    {
        ClearSegmentCache();
        if (Options.SynopsisCache is { } synopses)
        {
            await synopses.DisposeAsync().ConfigureAwait(false);
        }

        Mappings?.Clear();
        Keys?.Dispose();
        ReadGate.Dispose();
        await Options.ObjectStores.DisposeAsync().ConfigureAwait(false);
    }

    internal void Detach(VortexFile file) => _open.TryRemove(file, out _);

    /// <summary>Drops the segments of the cache given to the session; the process's, which other sessions share, keeps theirs.</summary>
    private void ClearSegmentCache()
    {
        if (Options.SegmentCache is { } given && !ReferenceEquals(given, SegmentCache.Shared))
        {
            given.Clear();
        }
    }

    /// <summary>Counts <paramref name="file"/> among the files the session has open, or closes it when the session was disposed while it opened.</summary>
    /// <param name="file">The file just opened.</param>
    /// <param name="name">What a refused dispose calls it.</param>
    /// <exception cref="ObjectDisposedException">The session was disposed while the file opened.</exception>
    internal async ValueTask AttachAsync(VortexFile file, string name)
    {
        file.Session = this;
        if (ReferenceEquals(this, Default))
        {
            return;
        }

        // Under the monitor the dispose checks the open files under: a file counted first refuses
        // the dispose, and one that comes after finds the session disposed.
        lock (_open)
        {
            if (_disposed == 0)
            {
                _open[file] = name;
                return;
            }
        }

        // What the file gives back as it closes, a mapping it took over, goes with the rest.
        await file.DisposeAsync().ConfigureAwait(false);
        ClearSegmentCache();
        Mappings?.Clear();
        ThrowIfDisposed();
    }

    /// <summary>The options an open runs under: the caller's, with the session's index cache budget.</summary>
    /// <remarks>A copy only when the budgets differ, so that an open under the defaults allocates no options.</remarks>
    private VortexOpenOptions Effective(VortexOpenOptions? options)
    {
        VortexOpenOptions given = options ?? VortexOpenOptions.Default;
        return given.IndexCacheBytes == Options.IndexCacheBytes
            ? given
            : given with { IndexCacheBytes = Options.IndexCacheBytes };
    }

    internal void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

    private static VortexSession CreateDefault()
    {
        VortexSessionOptions options = new VortexSessionOptions();
        options.Freeze();
        return new VortexSession(options);
    }
}
