using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using Vorticity.Buffers;
using Vorticity.Serialization.Schemas;

namespace Vorticity.IO;

/// <summary>What a reader is told by a scan's plan before the scan reads anything.</summary>
internal interface IReadAnticipation
{
    /// <summary>A scan is about to read data segments.</summary>
    void AnticipateData();

    /// <summary>A scan is about to read some <paramref name="segments"/> data segments, of <paramref name="bytes"/> bytes in all.</summary>
    /// <param name="segments">The segments the plan reads, estimated from the share of the file it reads.</param>
    /// <param name="bytes">Their bytes, estimated the same way.</param>
    void AnticipateData(long segments, long bytes);
}

/// <summary>
/// The reader of a file opened from a path: positional reads until a scan's plan announces data
/// to read, and a mapping of the whole file from then on; or, on Windows when the session keeps
/// no mapping, positional reads throughout, but for a file of segments smaller than a page and for
/// large segments a read touches little of.
/// </summary>
/// <remarks>
/// <para>
/// An open reads the file's last 8 KiB, or the whole file up to 64 KiB, which one positional
/// read serves for less than a mapping costs to make and to drop, and a file that is opened for
/// its schema, its statistics or a count they answer reads nothing else. A file the open read
/// whole serves its scans from that read and is never mapped. A scan maps any other: the mapping
/// is kept, and serves every read after it two to three times faster than a positional read of
/// the same size, with no buffer and no allocation per batch, and synchronously. A positional scan
/// would save the mapping's cost, about 16 µs and 0.8 µs for each 16 KiB page touched a first
/// time, only on a file read once and under 4 MiB, and would pay for it with an allocation and an
/// asynchronous completion per batch.
/// </para>
/// <para>
/// That holds where the mapping is kept, and where a page is 16 KiB. Windows maps 4 KiB pages,
/// faults each in for 0.5 to 0.9 µs, and unmaps each a scan touched for 0.3 to 2 µs more, on the
/// thread that closes the file, the dearest when the lanes of a wide scan touched them on many
/// cores; a page that a segment of 100 bytes touches costs all of it. A file mapped for one scan
/// and dropped with its reader, when the session keeps no mapping, spent a quarter to a third of
/// a cold scan of the reference files unmapping it as it closed, and its projections touched a
/// page per segment. There a scan reads positionally: the segments of a batch in runs coalesced
/// over gaps a read costs less than, each run one read on the lane's thread into a pooled block
/// its segments are views of, a copy from the system cache with no fault and nothing to unmap.
/// </para>
/// <para>
/// A copy costs every byte of a segment, and a mapping only the pages a decode touches. A file
/// whose segments average less than a page, a zone map's few rows each, makes a read per run of
/// them where a mapping faults each page once for several: a scan of 64 of them or more maps such
/// a file, a cold scan of one of 0.7 MB in 325 segments a fifth faster on 32 lanes than read, and
/// a narrow filter that reads a few still reads them. And a segment of 256 KiB or more of which a
/// decode touches less than a quarter, a take's few rows or one field of a struct stored whole, is
/// served from a mapping made for those alone, its other segments still read: a take of 1,000
/// rows from a file Vortex Rust wrote, in segments of 1 MB, took 4.4 ms rather than 11.4 on 32
/// lanes. Segments this library writes stay under 256 KiB, and its scans are read.
/// </para>
/// <para>
/// A positional read never waits on a thread: it is the system's asynchronous read into a block of the pool
/// (<see cref="IoBatch"/>), which the caller awaits. Windows opens the file for asynchronous reads, which the completion
/// port ends, and runs them side by side, where it runs the reads of a handle opened for synchronous I/O one at a time.
/// Linux first serves on the caller's thread what its page cache holds (<c>preadv2</c> with <c>RWF_NOWAIT</c>), and only
/// what it lacks goes to the framework's asynchronous read. macOS serves no read without waiting, and its framework's
/// asynchronous read is a <c>pread</c> on a thread of the pool that makes a source of completion for each handle: it reads
/// with the same <c>pread</c> on a thread of the pool from a frame the process keeps (<see cref="NativeFile.ReadAsync"/>),
/// so a file opened for one read allocates nothing for it. What a reader serves before a mapping is the tail and the few
/// structures a plan reads before it decides, so its segments are read one by one, without coalescing, every read of a
/// batch in flight together. A page of a mapping the cache does not hold still holds the thread that faults it in.
/// </para>
/// <para>
/// With the session's <see cref="MappedFileCache"/>, the mapping outlives the reader: the next open
/// of the same file takes it over with every page already mapped in it, so a file scanned again
/// pays neither the mapping nor a fault per page nor the unmapping. Where the platform reads a
/// file's identity from its name, Windows 11 24H2 and later, such an open does not open the file at
/// all: the mapping kept for that identity and length serves every read, the tail's included. An
/// open is the dearest thing there, a hundred microseconds where endpoint filters inspect each one.
/// </para>
/// <para>
/// A read already under way when the mapping is published finishes positionally. The mapping
/// does not need the handle once made, so disposing the reader closes the handle and drops the
/// reader's reference on the mapping, which lives on for as long as a lease reads from it.
/// </para>
/// </remarks>
internal sealed class LocalFileSource : ISegmentReader, IReadAnticipation, IPositionalReader
{
    /// <summary>
    /// The runs a scan reads positionally: segments less than 16 KiB apart are read as one, the
    /// bytes between them copied for less than a read costs, about 2 µs, and a run is at most
    /// 4 MiB, a block the pool keeps.
    /// </summary>
    private static readonly SegmentReadOptions Runs = new SegmentReadOptions
    {
        CoalesceGapBytes = 16 * 1024,
        MaxCoalescedReadBytes = 4 << 20,
    };

    /// <summary>
    /// The size of a segment a positional reader serves from a mapping when a decode touches less
    /// than a quarter of it: a copy of anything smaller costs less than the mapping's own 33 µs.
    /// </summary>
    private const int SparseSegmentBytes = 256 * 1024;

    /// <summary>The page a mapping faults in and unmaps at once.</summary>
    private const int PageBytes = 4096;

    /// <summary>The segments smaller than a page a positional reader maps the file for, rather than read.</summary>
    private const long MappedSegmentsAtLeast = 64;

    // A handle is bound to the completion port once; readers bind theirs rarely, at their first read.
    private static readonly Lock BindGate = new Lock();

    // Null when the open took over a kept mapping without opening the file.
    private readonly SafeFileHandle? _handle;

    // The handle bound to the completion port on Windows, at its first read (OverlappedReads).
    private ThreadPoolBoundHandle? _bound;
    private readonly string _path;
    private readonly MappedFileCache? _mappings;

    // The mapping a scan reads, or where scans read positionally, the one the large segments a
    // decode touches little of are served from.
    private MappedFileOwner? _mapping;
    private int _disposed;

    /// <summary>
    /// Whether scans read positionally rather than through a mapping: on Windows, when the session
    /// keeps none, until a scan of many segments smaller than a page has the file mapped.
    /// </summary>
    private bool _positional;

    /// <summary>
    /// Whether the file's system refused a read without waiting, which it then refuses to every read of the file: each
    /// goes to the system's asynchronous read without asking. In the object's padding, no byte an open.
    /// </summary>
    private bool _readsWait;

    /// <summary>Whether the framework bound the handle at its open, so that its reads are the framework's. In the padding.</summary>
    private bool _frameworkBound;

    /// <summary>Whether a read the system ends in the call queues no completion on the bound handle. In the padding.</summary>
    private bool _skips;

    private LocalFileSource(SafeFileHandle handle, string path, MappedFileCache? mappings, long length)
    {
        _handle = handle;
        _path = path;
        _mappings = mappings;
        Length = length;
        _positional = mappings is null && OperatingSystem.IsWindows();
    }

    private LocalFileSource(MappedFileOwner kept, string path, MappedFileCache mappings, long length)
    {
        _path = path;
        _mappings = mappings;
        _mapping = kept;
        Length = length;
    }

    /// <summary>Opens <paramref name="path"/> read-only; nothing is mapped yet.</summary>
    /// <param name="path">A local file path.</param>
    /// <param name="mappings">The session's kept mappings, or null to map the file for this reader alone.</param>
    /// <exception cref="ArgumentNullException"><paramref name="path"/> is null.</exception>
    /// <exception cref="IOException">The file could not be opened.</exception>
    internal static LocalFileSource Open(string path, MappedFileCache? mappings = null)
    {
        ArgumentNullException.ThrowIfNull(path);

        // A file kept mapped, still under this name at the same length, needs no open: its mapping
        // is the file, rewritten in place or not.
        if (mappings is not null && FileInode.TryGetByName(path, out FileInode named, out long length)
            && length > 0 && mappings.TryTake(named, length) is { } kept)
        {
            return new LocalFileSource(kept, path, mappings, length);
        }

        SafeFileHandle handle = NativeFile.OpenRead(path, out long opened);
        return new LocalFileSource(handle, path, mappings, opened);
    }

    /// <summary>The file length in bytes, read once at open.</summary>
    internal long Length { get; }

    /// <summary>Whether the file is mapped: for a scan, or where scans read positionally, for a large segment a decode touches little of.</summary>
    internal bool IsMapped => Volatile.Read(ref _mapping) is not null;

    /// <summary>The mapping this reader reads, once a scan had the file mapped.</summary>
    internal MappedFileOwner? Mapping => Volatile.Read(ref _mapping);

    /// <summary>Whether a positional read served a large segment it touched little of from a mapping.</summary>
    internal bool MapsSparseSegments => _positional && IsMapped;

    /// <inheritdoc/>
    public void AnticipateData() => AnticipateData(0, 0);

    /// <inheritdoc/>
    public void AnticipateData(long segments, long bytes)
    {
        // A reader without a handle took its mapping over at the open, and has it until disposed.
        if (Length == 0 || Volatile.Read(ref _disposed) != 0 || _handle is null)
        {
            return;
        }

        // Where scans read positionally, a scan of many segments smaller than a page maps the file:
        // a read per run of them costs more than the pages they share, by about a microsecond a
        // segment, and some 64 repay the 45 µs a mapping costs to make and to drop.
        if (_positional && (segments < MappedSegmentsAtLeast || bytes >= segments * PageBytes))
        {
            return;
        }

        if (Volatile.Read(ref _mapping) is null)
        {
            // This reader holds one reference on the mapping either way, and releases it the same way.
            MappedFileOwner mapped = _mappings is not null && FileInode.TryGet(_handle, Length, out FileInode identity)
                ? _mappings.Acquire(identity, _path, _handle, Length)
                : MappedFileOwner.Map(_handle, Length, ownsHandle: false);
            if (Interlocked.CompareExchange(ref _mapping, mapped, null) is not null)
            {
                // Another scan published its mapping first, or a read its mapping of the file.
                mapped.Release();
            }
            else if (Volatile.Read(ref _disposed) != 0 && Interlocked.Exchange(ref _mapping, null) is { } late)
            {
                // A dispose ran between the check and the publication and found nothing to drop.
                late.Release();
                return;
            }
        }

        // From here every read is served by the mapping, a read already under way finishing as it began.
        _positional = false;
    }

    ValueTask<long> ISegmentReader.GetLengthAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return new ValueTask<long>(Length);
    }

    ValueTask<SegmentOwner> ISegmentReader.ReadAsync(SegmentSpec spec, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        MappedFileOwner? mapping = Borrow();
        if (mapping is null)
        {
            SegmentIo.ValidateSpec(in spec, out long offset, out int length);
            SegmentIo.CheckInFile(offset, length, Length);
            return length == 0
                ? new ValueTask<SegmentOwner>(new EmptySegmentOwner())
                : ReadPositionallyAsync(offset, length, MemoryAccount.Kept, cancellationToken);
        }

        try
        {
            return new ValueTask<SegmentOwner>(mapping.Read(in spec, Length));
        }
        finally
        {
            mapping.Release();
        }
    }

    ValueTask ISegmentReader.ReadManyAsync(SegmentRequestSet requests, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(requests);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        if (requests.IsPopulated)
        {
            return ValueTask.CompletedTask;
        }

        // Where scans read positionally, a mapping serves only the segments a decode touches little of.
        MappedFileOwner? mapping = _positional ? null : Borrow();
        if (mapping is null)
        {
            return _positional ? ReadRunsAsync(requests, cancellationToken) : ReadEachAsync(requests, cancellationToken);
        }

        try
        {
            mapping.ReadMany(requests, Length);
            requests.Complete();
        }
        catch
        {
            requests.AbandonPending();
            throw;
        }
        finally
        {
            mapping.Release();
        }

        return ValueTask.CompletedTask;
    }

    ValueTask<SegmentOwner> ISegmentReader.ReadRangeAsync(
        long offset, int length, int alignment, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        MappedFileOwner? mapping = Borrow();
        if (mapping is null)
        {
            int actual = SegmentIo.ClampRange(offset, length, alignment, Length);
            return actual == 0
                ? new ValueTask<SegmentOwner>(new EmptySegmentOwner())
                : ReadPositionallyAsync(offset, actual, MemoryAccount.Kept, cancellationToken);
        }

        try
        {
            return new ValueTask<SegmentOwner>(mapping.ReadRange(offset, length, alignment, Length));
        }
        finally
        {
            mapping.Release();
        }
    }

    // A scan maps the file before it reads a data segment, unless it reads positionally.
    bool ISegmentReader.ReadsInPlace => !_positional;

    // A positional read is a copy and no round trip: the last 8 KiB hold the footer of a file of a
    // few columns, and read in a quarter of the time the window's 64 KiB take; a larger footer is
    // read whole by a second read.
    int ISegmentReader.TailReadSize => 8 * 1024;

    /// <summary>Drops the reader's reference on the mapping and closes the handle; leases already handed out stay valid.</summary>
    /// <returns>A completed task.</returns>
    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return ValueTask.CompletedTask;
        }

        Interlocked.Exchange(ref _mapping, null)?.Release();
        if (OperatingSystem.IsWindows())
        {
            Interlocked.Exchange(ref _bound, null)?.Dispose();
        }

        _handle?.Dispose();
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Windows reads through the completion port the handle is bound to at its first such read (<see cref="OverlappedReads"/>),
    /// with nothing allocated a read; elsewhere <see cref="NativeFile.ReadAsync"/>, the framework's read or, on macOS, a
    /// <c>pread</c> on a thread of the pool with nothing allocated a handle. Only a disposed reader without a handle has none: its
    /// mapping is gone with its dispose.
    /// </remarks>
    ValueTask<int> IPositionalReader.ReadAsync(Memory<byte> destination, long offset, CancellationToken cancellationToken)
    {
        SafeFileHandle handle = _handle ?? throw new ObjectDisposedException(nameof(LocalFileSource));
        return OperatingSystem.IsWindows() && OverlappedReads.Available && handle.IsAsync
            && (Volatile.Read(ref _bound) ?? Bind(handle)) is { } bound
                ? OverlappedReads.ReadAsync(handle, bound, _skips, destination, offset, cancellationToken)
                : NativeFile.ReadAsync(handle, destination, offset, cancellationToken);
    }

    /// <summary>
    /// The handle bound to the completion port, once for the reader's life; null for a handle the framework bound at its
    /// open, whose reads are the framework's.
    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private ThreadPoolBoundHandle? Bind(SafeFileHandle handle)
    {
        lock (BindGate)
        {
            if (_bound is null && !_frameworkBound)
            {
                try
                {
                    ThreadPoolBoundHandle bound = OverlappedReads.Bind(handle, out bool skips);
                    _skips = skips;
                    Volatile.Write(ref _bound, bound);
                }
                catch (ArgumentException)
                {
                    _frameworkBound = true;
                }
            }

            return _bound;
        }
    }

    /// <summary>Whether a read the system cache holds ends in the call, with no asynchronous read: on Linux, unless the file's system refuses it.</summary>
    internal bool ReadsWithoutWaiting => _handle is not null && !_readsWait && NativeFile.ReadsWithoutWaiting;

    /// <inheritdoc/>
    int IPositionalReader.TryReadWithoutWaiting(Span<byte> destination, long offset)
    {
        if (_readsWait || _handle is not { } handle)
        {
            return -1;
        }

        int read = NativeFile.TryReadWithoutWaiting(handle, destination, offset);
        if (read == NativeFile.NeverWithoutWaiting)
        {
            // A benign race: two reads that both find out set it both.
            _readsWait = true;
            return -1;
        }

        return read;
    }


    /// <summary>
    /// Fills, from a mapping of the file, every slot not yet filled whose segment is at least
    /// <see cref="SparseSegmentBytes"/> long and of which the decode touches less than a quarter:
    /// the mapping faults in the pages touched, where a read would copy them all. The caller reads
    /// the others.
    /// </summary>
    private void ServeSparse(SegmentRequestSet requests)
    {
        MappedFileOwner? mapping = null;
        try
        {
            for (int slot = 0; slot < requests.Count; slot++)
            {
                if (requests.IsFilled(slot))
                {
                    continue;
                }

                SegmentSpec spec = requests.GetSpec(slot);
                if (spec.Length < SparseSegmentBytes || !requests.TouchesLittle(slot))
                {
                    continue;
                }

                mapping ??= BorrowSparse();
                requests.SetResult(slot, mapping.Read(in spec, Length));
            }
        }
        finally
        {
            mapping?.Release();
        }
    }

    /// <summary>
    /// The mapping <see cref="ServeSparse"/> reads, made by the first read that needs it, with a
    /// reference held for one operation as <see cref="Borrow"/> holds one.
    /// </summary>
    private MappedFileOwner BorrowSparse()
    {
        if (Volatile.Read(ref _mapping) is null)
        {
            MappedFileOwner made = MappedFileOwner.Map(_handle!, Length, ownsHandle: false);
            if (Interlocked.CompareExchange(ref _mapping, made, null) is not null)
            {
                // Another lane published its mapping first.
                made.Release();
            }
            else if (Volatile.Read(ref _disposed) != 0 && Interlocked.Exchange(ref _mapping, null) is { } late)
            {
                // A dispose ran between the read's check and the publication and found nothing to drop.
                late.Release();
                throw new ObjectDisposedException(nameof(LocalFileSource));
            }
        }

        return (MappedFileOwner)(Volatile.Read(ref _mapping) ?? throw new ObjectDisposedException(nameof(LocalFileSource))).Retain();
    }

    /// <summary>
    /// Every slot not yet filled, where scans read positionally: the large segments a decode touches little of from a
    /// mapping, the others in runs coalesced over gaps a read costs less than, each run read into one block its segments
    /// are views of, the runs of a batch in flight together.
    /// </summary>
    private ValueTask ReadRunsAsync(SegmentRequestSet requests, CancellationToken cancellationToken)
    {
        ReadScratch scratch = default;
        IoBatch? batch = null;
        int runCount = 0;
        try
        {
            ServeSparse(requests);
            int registered = requests.Count;
            if (registered > 0)
            {
                scratch = ReadScratch.Rent(registered);
                int pending = CoalescedReads.CollectPending(requests, scratch.Order, scratch.Keys);
                runCount = pending == 0 ? 0 : CoalescedReads.PlanRuns(requests, scratch.Order, scratch.Keys, scratch.Sorted, scratch.Runs, pending, Length, Runs);
            }

            if (runCount == 0)
            {
                requests.Complete();
                if (registered > 0)
                {
                    scratch.Return();
                }

                return ValueTask.CompletedTask;
            }

            batch = IoBatch.Rent(this, cancellationToken);
            for (int r = 0; r < runCount; r++)
            {
                CoalescedRun run = scratch.Runs[r];
                batch.Add(CoalescedReads.RentBlock(run.Length, requests.Account), run.Length, run.Start);
            }
        }
        catch
        {
            batch?.Discard();
            if (!scratch.Runs.IsDefault)
            {
                scratch.Return();
            }

            requests.AbandonPending();
            throw;
        }

        return batch.PublishAsync(requests, scratch, Runs);
    }

    /// <summary>
    /// Every slot not yet filled, before a mapping, each segment in a block of its own that the slot takes over, the reads
    /// in flight together: a cold file serves each read at the device's latency, which reads one after another add up and
    /// reads in flight together share. An append that keeps a file's chunks reads the end of each chunk's every segment,
    /// hundreds of them, before anything maps the file. The blocks go to their slots once every read is in, and back to the
    /// pool if any read failed.
    /// </summary>
    private ValueTask ReadEachAsync(SegmentRequestSet requests, CancellationToken cancellationToken)
    {
        IoBatch batch = IoBatch.Rent(this, cancellationToken);
        try
        {
            for (int slot = 0; slot < requests.Count; slot++)
            {
                if (requests.IsFilled(slot))
                {
                    continue;
                }

                SegmentSpec spec = requests.GetSpec(slot);
                SegmentIo.ValidateSpec(in spec, out long offset, out int length);
                SegmentIo.CheckInFile(offset, length, Length);
                if (length == 0)
                {
                    requests.SetResult(slot, new EmptySegmentOwner());
                    continue;
                }

                batch.Add(requests.Account.Rent(length, VortexLimits.MaxAlignment), length, offset, slot);
            }
        }
        catch
        {
            batch.Discard();
            requests.AbandonPending();
            throw;
        }

        return batch.FillAsync(requests);
    }

    /// <summary>
    /// <paramref name="length"/> bytes at <paramref name="offset"/>, validated against the file already, into a block whose
    /// 64-byte base satisfies every alignment a segment may declare: the system's asynchronous read, the caller awaiting.
    /// </summary>
    private ValueTask<SegmentOwner> ReadPositionallyAsync(long offset, int length, MemoryAccount account, CancellationToken cancellationToken)
    {
        // Only a disposed reader without a handle gets here: its mapping is gone with its dispose.
        if (_handle is null)
        {
            throw new ObjectDisposedException(nameof(LocalFileSource));
        }

        // The shared pool keeps a block past its classes as well, for the next read of a segment that large.
        BlockOwner owner = account.Rent(length, VortexLimits.MaxAlignment);
        IoBatch batch = IoBatch.Rent(this, cancellationToken);
        batch.Add(owner, length, offset);
        return batch.ReadOneAsync();
    }

    /// <summary>
    /// The mapping with a reference held for one operation, or null while there is none: a
    /// concurrent dispose then resolves as <see cref="ObjectDisposedException"/> from the
    /// reference count instead of a read of unmapped memory.
    /// </summary>
    private MappedFileOwner? Borrow() =>
        Volatile.Read(ref _mapping) is { } mapping ? (MappedFileOwner)mapping.Retain() : null;

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(LocalFileSource));
        }
    }
}
