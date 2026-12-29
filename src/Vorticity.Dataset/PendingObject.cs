using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO.Pipelines;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Buffers;
using Vorticity.IO;
using Vorticity.Writing;

namespace Vorticity.Dataset;

/// <summary>
/// The bytes of one object of an <see cref="IObjectStore"/> until the store has them or they are given up: held whole up to
/// a threshold, and past it sent to the store's put as they are written. Its sink writes into it (<see cref="ObjectSegmentSink"/>),
/// whose end is the end of the writing; then the dataset creates the object (<see cref="CommitAsync"/>) or gives it up
/// (<see cref="DiscardAsync"/>). Disposing it gives up what was not committed.
/// </summary>
/// <remarks>
/// <para>
/// The bytes held are in chunks from a pool, never in one buffer: a buffer that doubles as the object grows copies it at
/// every step, and hands the pool arrays of every size up to the object's, which a pool then keeps. The first chunk is
/// <see cref="FirstChunkBytes"/>, each next one twice the one before up to <see cref="ChunkBytes"/>, so a small object, as a
/// commit of a few rows writes, holds a few kilobytes of the pool rather than a mebibyte, and a chunk is the most a pool is
/// handed back at once, whatever the object's size.
/// </para>
/// <para>
/// An object that passes the threshold goes through a pipe to the store's put, which sends it in parts as they fill, its
/// parts in flight in the store's own buffers: the writer waits on the pipe when the link is slower, and the object holds a
/// few mebibytes whatever its size. Its bytes are then not there to read: the dataset reads its statistics from the tail it
/// kept a copy of, or from the store once it is put. The put is started once and taken once, by the write that finds it
/// stopped, by the commit, or by the giving up, which each await it.
/// </para>
/// </remarks>
internal sealed class PendingObject : IAsyncDisposable
{
    /// <summary>The most bytes of a streamed object's tail kept a copy of; past them, it is read back once put.</summary>
    internal const int MostTailBytes = 16 << 20;

    /// <summary>The bytes of the largest chunks of the buffer, those past the first few.</summary>
    internal const int ChunkBytes = 1 << 20;

    /// <summary>The bytes of the first chunk of the buffer.</summary>
    internal const int FirstChunkBytes = 64 << 10;

    /// <summary>The bytes a pipe to the store holds before the writer waits.</summary>
    private const int PipeBytes = 4 * ChunkBytes;

    private readonly IObjectStore _store;
    private readonly string _key;
    private readonly long _streamedFrom;

    // The chunks held and the segments the pipe streams through, counted under the object's account until it ends.
    private readonly WorkAccount _account;
    private readonly AccountMemoryPool _pool;
    private bool _released;
    private readonly List<IMemoryOwner<byte>> _chunks = [];

    /// <summary>Appended to as the bytes go by, rather than computed from the buffer.</summary>
    private readonly System.IO.Hashing.XxHash128 _hash = new System.IO.Hashing.XxHash128();

    /// <summary>
    /// The last bytes a streamed object was sent before its tail was marked, those an open reads from the boundary of an
    /// alignment before the tail's first structure: the tail's copy starts with them.
    /// </summary>
    private readonly byte[] _recent = new byte[VortexLimits.MaxAlignment];
    private int _recentUsed;

    /// <summary>
    /// The pipe a streamed object goes through, and the store's put that reads it, kept to be taken once; null while the
    /// object is held. A pipe completed with an exception is what stops the put of an object given up.
    /// </summary>
    private Pipe? _pipe;
    private Execution.Begun<(PutOutcome Outcome, long StoredLength)> _put;

    /// <summary>What the put of a streamed object runs under: the commit's cancellation, once the commit awaits it.</summary>
    private CancellationTokenSource? _stopPut;

    /// <summary>The bytes written into the pipe since its last flush, which its completion hands on.</summary>
    private long _unsent;

    /// <summary>The bytes written, which survives the buffer's release so the object's size does.</summary>
    private long _written;

    /// <summary>The bytes written into the last chunk.</summary>
    private int _used;

    /// <summary>
    /// Where the file's tail starts (<see cref="KeepTail"/>), -1 before it is marked or once it passes
    /// <see cref="MostTailBytes"/>; and the copy of it a streamed object keeps, from the pool, with its bytes.
    /// </summary>
    private long _tailFrom = -1;
    private byte[]? _tail;
    private int _tailUsed;

    /// <summary>How the object ended, null while it is pending: its memory is released once it ends.</summary>
    private Ending? _end;

    /// <summary>
    /// The bytes of <paramref name="key"/> to be, counted under <paramref name="budget"/>: held up to <paramref name="streamedFrom"/>
    /// bytes, and streamed past them. A <paramref name="bound"/> is the most bytes the object takes if it streams, which the
    /// store sizes its parts from (<see cref="ObjectBound"/>); -1 for none, the length then unknown to the store until the end.
    /// </summary>
    internal PendingObject(IObjectStore store, string key, QueryMemoryBudget budget, long streamedFrom, long bound)
    {
        ArgumentNullException.ThrowIfNull(store);
        ObjectKey.Check(key);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(streamedFrom);
        ArgumentOutOfRangeException.ThrowIfLessThan(bound, -1);
        _store = store;
        _key = key;
        _streamedFrom = streamedFrom;
        Bound = bound < 0 ? -1 : Math.Max(bound, streamedFrom);
        _account = new WorkAccount(budget, "segment sink", refuses: false);
        _pool = new AccountMemoryPool(_account);
    }

    private enum Ending
    {
        /// <summary>The object exists in the store.</summary>
        Committed,

        /// <summary>The object was given up: nothing of it stays in the store.</summary>
        GivenUp,
    }

    /// <summary>The object's key in the store.</summary>
    internal string Key => _key;

    /// <summary>The most bytes a streamed object takes, which the store sizes its parts from; -1 when unknown.</summary>
    internal long Bound { get; }

    /// <summary>
    /// The lane of the flow that writes the object, a compaction job's, given back while it waits for the store: for a
    /// pipe the put has not emptied, or for the put itself at the commit; null for a writer that holds none of the session's.
    /// </summary>
    internal Execution.HeldLane? Lane { get; set; }

    /// <summary>Whether the object passed the threshold and goes to the store as it is written: its bytes are not held.</summary>
    internal bool IsStreamed => _pipe is not null;

    /// <summary>The bytes held now: the object's while it is held, and none once it streams or ended.</summary>
    internal long HeldBytes => _pipe is null && _end is null ? _written : 0;

    /// <summary>The bytes written so far.</summary>
    internal long Written => _written;

    /// <summary>Whether <see cref="CommitAsync"/> created the object.</summary>
    internal bool IsCommitted => _end == Ending.Committed;

    /// <summary>The XXH3-128 of everything written so far, as the leaf entry records it.</summary>
    internal UInt128 ContentHash => _hash.GetCurrentHashAsUInt128();

    /// <summary>
    /// The bytes the store holds once <see cref="CommitAsync"/> has run: what was written, or more for an encrypted
    /// dataset's object, which the store holds sealed.
    /// </summary>
    internal long StoredLength { get; private set; } = -1;

    /// <summary>
    /// A source over the bytes written so far, so that a caller can read the file's own statistics out of them rather than
    /// read the object back after the put. It reads the chunks in place and is not to be used once the object ended.
    /// </summary>
    /// <exception cref="InvalidOperationException">The object is streamed: its bytes are in the store.</exception>
    internal ISegmentSource Content()
    {
        ObjectDisposedException.ThrowIf(_end is not null, this);
        return _pipe is null
            ? new ChunkSource(this)
            : throw new InvalidOperationException($"'{_key}' went to the store as it was written, and its bytes are not held.");
    }

    /// <summary>
    /// A source over the file's tail a streamed object kept a copy of (<see cref="KeepTail"/>), as long as the file, which
    /// reads that tail alone: what an open reads, so that the dataset reads the file's statistics without reading the
    /// object back once put. Null when the object is held, or kept no tail. A read past the tail throws
    /// <see cref="TailMissedException"/>. Not to be used once the object ended, nor beside its end: the tail is an array of
    /// the shared pool, which its end gives back. A segment read before is the bytes copied out of it (<see cref="SourceReader"/>
    /// copies a lease over a managed array), and outlives the object.
    /// </summary>
    internal ISegmentReader? Tail() =>
        _pipe is not null && _tailFrom >= 0 && _tail is not null && _end is null
            ? new TailReader(new SourceReader(new TailSource(this), ownsSource: true), _tailUsed)
            : null;

    /// <summary>
    /// Takes <paramref name="data"/>, held in the chunks, or sent to the store once the object passes the threshold, or once
    /// the memory has no room for as many bytes again (<see cref="QueryMemoryBudget.Lacks"/>).
    /// </summary>
    internal ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_end is not null, this);
        if (_pipe is not null || _written + data.Length > _streamedFrom || _account.Budget.Lacks(_written))
        {
            return StreamAsync(data, cancellationToken);
        }

        Hold(data.Span);
        return ValueTask.CompletedTask;
    }

    /// <summary>Marks where the file's tail starts: a streamed object keeps a copy of what follows.</summary>
    internal void KeepTail()
    {
        ObjectDisposedException.ThrowIf(_end is not null, this);
        if (_pipe is null)
        {
            // Held still: the copy starts where the bytes are, from an alignment's worth before the tail.
            _tailFrom = Math.Max(_written - _recent.Length, 0);
            return;
        }

        _tailFrom = _written - _recentUsed;
        KeepCopy(_recent.AsSpan(0, _recentUsed));
    }

    /// <summary>
    /// Creates the object from everything written, answering <see cref="PutOutcome.Exists"/> when another writer got there
    /// first, which for a commit object is the answer, not an error.
    /// </summary>
    /// <remarks>
    /// The bytes go from the buffer where they lie: a store that sends them takes them in place, whole or in parts, and
    /// sends them again from there on a retry. A data object's key ends with a fresh uid, which nobody else takes, so its put
    /// carries no condition, whole or in parts, on every service; any other object is created only if its key is absent.
    /// </remarks>
    /// <exception cref="InvalidOperationException">It was already committed, or its put already failed.</exception>
    internal async ValueTask<PutOutcome> CommitAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_end == Ending.GivenUp, this);
        if (_end == Ending.Committed)
        {
            throw new InvalidOperationException($"'{_key}' was already committed.");
        }

        PutOutcome outcome;
        if (_pipe is not null)
        {
            if (!_put.IsHeld)
            {
                throw new InvalidOperationException($"The put of '{_key}' already failed, as its write said.");
            }

            // The last bytes are in the pipe: its end completes the put, which hears the commit's cancellation from now on, as
            // the put of a held object does, rather than sending its end whatever the caller asks.
            await _pipe.Writer.CompleteAsync().ConfigureAwait(false);
            long stored;
            using (cancellationToken.UnsafeRegister(static stop => ((CancellationTokenSource)stop!).Cancel(), _stopPut))
            {
                (outcome, stored) = await StoreAsync(_put.TakeAsync()).ConfigureAwait(false);
            }

            StoredLength = stored >= 0 ? stored : _written;
        }
        else
        {
            PutCondition condition = SealedObjectStore.TryUid(_key, out _) ? PutCondition.None : PutCondition.IfAbsent;
            if (_store is SealedObjectStore sealedStore)
            {
                (outcome, long stored) = await StoreAsync(sealedStore.PutSealedAsync(_key, Bytes(), condition, cancellationToken)).ConfigureAwait(false);
                StoredLength = stored;
            }
            else
            {
                outcome = await StoreAsync(_store.PutAsync(_key, Bytes(), condition, cancellationToken)).ConfigureAwait(false);
                StoredLength = _written;
            }
        }

        _end = Ending.Committed;
        Release();
        return outcome;
    }

    /// <summary>
    /// Gives the bytes up without creating the object: those held go back to the pool, and the put of a streamed object is
    /// stopped and awaited, its upload given up by the store, so that nothing of it runs once this ends. Its failure is
    /// counted, unless it is the stop asked for. An object committed already is left as it is.
    /// </summary>
    internal async ValueTask DiscardAsync()
    {
        if (_end is null)
        {
            _end = Ending.GivenUp;
            if (_pipe is not null)
            {
                await _pipe.Writer.CompleteAsync(new OperationCanceledException($"The object '{_key}' was given up.")).ConfigureAwait(false);
                if (_put.IsHeld)
                {
                    Task put = _put.TakeAsync().AsTask();
                    await put.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    VortexTelemetry.Ended(put, "dataset.object_given_up");
                }
            }
        }

        Release();
    }

    /// <summary>Gives up what was not committed (<see cref="DiscardAsync"/>), and releases what the object holds.</summary>
    public async ValueTask DisposeAsync()
    {
        await DiscardAsync().ConfigureAwait(false);
        Release();
    }

    /// <summary>Awaits <paramref name="wait"/>, the store's, the writer's lane given back meanwhile when it holds one (<see cref="Lane"/>).</summary>
    private ValueTask<T> StoreAsync<T>(ValueTask<T> wait) => Lane is { } lane ? lane.WhileAsync(wait) : wait;

    /// <summary>Holds <paramref name="data"/> in the chunks.</summary>
    private void Hold(ReadOnlySpan<byte> data)
    {
        ReadOnlySpan<byte> rest = data;
        _hash.Append(rest);
        while (!rest.IsEmpty)
        {
            if (_chunks.Count == 0 || _used == SizeOf(_chunks.Count - 1))
            {
                _chunks.Add(_pool.Rent(SizeOf(_chunks.Count)));
                _used = 0;
            }

            Span<byte> room = _chunks[^1].Memory.Span[_used..SizeOf(_chunks.Count - 1)];
            int taken = Math.Min(room.Length, rest.Length);
            rest[..taken].CopyTo(room);
            rest = rest[taken..];
            _used += taken;
            _written += taken;
        }
    }

    /// <summary>
    /// Sends <paramref name="data"/> through the pipe to the store, starting the put with what was held when the object
    /// first passes the threshold: the chunks go in, and back to the pool.
    /// </summary>
    private async ValueTask StreamAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        if (_pipe is null)
        {
            _pipe = new Pipe(new PipeOptions(
                pool: _pool, pauseWriterThreshold: PipeBytes, resumeWriterThreshold: PipeBytes / 2, minimumSegmentSize: ChunkBytes, useSynchronizationContext: false));
            _stopPut = new CancellationTokenSource();
            _put.Keep(new ValueTask<(PutOutcome, long)>(PutStreamedAsync(_pipe.Reader)));
            long at = 0;
            for (int chunk = 0; chunk < _chunks.Count; chunk++)
            {
                // The part of the tail held before the object streamed, copied as it goes.
                ReadOnlyMemory<byte> held = Held(chunk);
                if (_tailFrom >= 0 && at + held.Length > _tailFrom)
                {
                    KeepCopy(held.Span[(int)Math.Max(_tailFrom - at, 0)..]);
                }
                else if (_tailFrom < 0)
                {
                    Recent(held.Span);
                }

                at += held.Length;
                await SendAsync(held, cancellationToken).ConfigureAwait(false);
            }

            foreach (IMemoryOwner<byte> chunk in _chunks)
            {
                chunk.Dispose();
            }

            _chunks.Clear();
            _used = 0;
        }

        _hash.Append(data.Span);
        _written += data.Length;
        if (_tailFrom >= 0)
        {
            KeepCopy(data.Span);
        }
        else
        {
            Recent(data.Span);
        }

        await SendAsync(data, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Keeps the last bytes of <paramref name="data"/>, sent before the tail, in <see cref="_recent"/>.</summary>
    private void Recent(ReadOnlySpan<byte> data)
    {
        if (data.Length >= _recent.Length)
        {
            data[^_recent.Length..].CopyTo(_recent);
            _recentUsed = _recent.Length;
            return;
        }

        int kept = Math.Min(_recentUsed, _recent.Length - data.Length);
        _recent.AsSpan(_recentUsed - kept, kept).CopyTo(_recent);
        data.CopyTo(_recent.AsSpan(kept));
        _recentUsed = kept + data.Length;
    }

    /// <summary>Adds <paramref name="data"/> to the tail's copy, which it gives up past <see cref="MostTailBytes"/>.</summary>
    private void KeepCopy(ReadOnlySpan<byte> data)
    {
        if (_tailUsed + (long)data.Length > MostTailBytes)
        {
            ReleaseTail();
            _tailFrom = -1;
            return;
        }

        if (_tail is null || _tailUsed + data.Length > _tail.Length)
        {
            // Up to MostTailBytes an object written, counted in the object's account. The copy only spares a read of the
            // object once put: without the room for it, it is given up as past its bound, and the write goes on.
            int length = Math.Max(_tailUsed + data.Length, Math.Max((_tail?.Length ?? 0) * 2, 64 << 10));
            if (_account.Budget.Lacks(length))
            {
                ReleaseTail();
                _tailFrom = -1;
                return;
            }

            byte[] grown = Blocks.Rent<byte>(_account, length).Array();
            _tail?.AsSpan(0, _tailUsed).CopyTo(grown);
            ReleaseTail();
            _tail = grown;
        }

        data.CopyTo(_tail.AsSpan(_tailUsed));
        _tailUsed += data.Length;
    }

    private void ReleaseTail()
    {
        if (_tail is not null)
        {
            Blocks.Return(_account, new Block<byte>(_tail, _tail.Length));
            _tail = null;
        }
    }

    /// <summary>
    /// Writes to the pipe, its segments a chunk each, and hands what it holds on once a chunk is there: the put then takes
    /// the object a megabyte at a time and wakes once a megabyte, where a flush at every write of the writer, a padding or a
    /// segment, woke it for each and sent them in 4 KiB segments, a write each to a file. A write longer than a chunk goes in
    /// a chunk at a time, so that the pipe holds what it holds before the writer waits, and a chunk more, whatever the write's
    /// length. It waits while the pipe is full; a put that stopped reading says why, taken here: its failure is the write's.
    /// </summary>
    private async ValueTask SendAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        while (!data.IsEmpty)
        {
            int taken = (int)Math.Min(data.Length, ChunkBytes - _unsent);
            _pipe!.Writer.Write(data.Span[..taken]);
            data = data[taken..];
            _unsent += taken;
            if (_unsent < ChunkBytes)
            {
                return;
            }

            _unsent = 0;
            FlushResult flushed = await StoreAsync(_pipe.Writer.FlushAsync(cancellationToken)).ConfigureAwait(false);
            if (flushed.IsCompleted)
            {
                // The put stopped reading, which only its failure does.
                await _put.TakeAsync().ConfigureAwait(false);
                throw new ObjectStoreException($"The put of '{_key}' stopped reading its content before its end.");
            }
        }
    }

    /// <summary>
    /// The store's put of the streamed object, run beside the writer: its outcome and the bytes the store holds, -1 when they
    /// are those written. Its length is unknown, and its bound, when the object has one, is what the store sizes its parts from.
    /// </summary>
    private async Task<(PutOutcome Outcome, long StoredLength)> PutStreamedAsync(PipeReader content)
    {
        await Execution.Lanes.LeaveFromTask();
        PutCondition condition = SealedObjectStore.TryUid(_key, out _) ? PutCondition.None : PutCondition.IfAbsent;

        // The writer waits on the pipe until its reader completes: the stores here complete it whatever happens, and one of a
        // third party that fails or returns without doing so would leave the writer waiting for as long as it is not
        // cancelled. Completed again, a reader stays as it was.
        (PutOutcome, long) put;
        try
        {
            CancellationToken stop = _stopPut!.Token;
            put = _store is SealedObjectStore sealedStore
                ? await sealedStore.PutSealedAsync(_key, content, -1, condition, stop, Bound).ConfigureAwait(false)
                : (await _store.PutAsync(_key, content, -1, Bound, condition, stop).ConfigureAwait(false), -1);
        }
        catch (Exception failed)
        {
            await content.CompleteAsync(failed).ConfigureAwait(false);
            throw;
        }

        await content.CompleteAsync().ConfigureAwait(false);
        return put;
    }

    /// <summary>The bytes chunk <paramref name="chunk"/> takes of what is written: twice the one before, up to <see cref="ChunkBytes"/>.</summary>
    private static int SizeOf(int chunk) => chunk >= 4 ? ChunkBytes : Math.Min(FirstChunkBytes << chunk, ChunkBytes);

    /// <summary>The bytes written, chunk after chunk, as one sequence.</summary>
    private ReadOnlySequence<byte> Bytes()
    {
        if (_written == 0)
        {
            return ReadOnlySequence<byte>.Empty;
        }

        Chunk first = new Chunk(Held(0), 0);
        Chunk last = first;
        for (int chunk = 1; chunk < _chunks.Count; chunk++)
        {
            last = last.Then(Held(chunk));
        }

        return new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
    }

    /// <summary>The written part of one chunk: all of it but for the last.</summary>
    private ReadOnlyMemory<byte> Held(int chunk) =>
        _chunks[chunk].Memory[..(chunk == _chunks.Count - 1 ? _used : SizeOf(chunk))];

    /// <summary>
    /// Gives back what the object holds, once it ended: its chunks, its tail's copy, its pool and its account. A commit, a
    /// discard and a dispose each call it, the first alone giving anything back.
    /// </summary>
    private void Release()
    {
        if (_released)
        {
            return;
        }

        _released = true;
        foreach (IMemoryOwner<byte> chunk in _chunks)
        {
            chunk.Dispose();
        }

        _chunks.Clear();
        ReleaseTail();
        _pool.Dispose();
        _account.Dispose();
        _stopPut?.Dispose();
    }

    /// <summary>One chunk of the sequence <see cref="Bytes"/> hands the store.</summary>
    private sealed class Chunk : ReadOnlySequenceSegment<byte>
    {
        internal Chunk(ReadOnlyMemory<byte> memory, long runningIndex)
        {
            Memory = memory;
            RunningIndex = runningIndex;
        }

        internal Chunk Then(ReadOnlyMemory<byte> memory)
        {
            Chunk next = new Chunk(memory, RunningIndex + Memory.Length);
            Next = next;
            return next;
        }
    }

    /// <summary>
    /// The bytes written so far as a file to open: a range inside one chunk is handed out in place, one across chunks as the
    /// sequence it is, and the reader copies it where it needs one buffer.
    /// </summary>
    private sealed class ChunkSource(PendingObject owner) : ISegmentSource
    {
        private readonly ReadOnlySequence<byte> _bytes = owner.Bytes();

        public long Length => _bytes.Length;

        public ValueTask<SegmentLease> ReadAsync(SegmentRange range, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new ValueTask<SegmentLease>(Lease(range));
        }

        public ValueTask ReadAsync(ReadOnlyMemory<SegmentRange> ranges, Memory<SegmentLease> leases, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ReadOnlySpan<SegmentRange> wanted = ranges.Span;
            Span<SegmentLease> filled = leases.Span;
            for (int i = 0; i < wanted.Length; i++)
            {
                filled[i] = Lease(wanted[i]);
            }

            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private SegmentLease Lease(SegmentRange range)
        {
            ObjectDisposedException.ThrowIf(owner._end is not null, owner);
            long offset = Math.Min(range.Offset, _bytes.Length);
            long length = Math.Min(range.Length, _bytes.Length - offset);
            return new SegmentLease(_bytes.Slice(offset, length));
        }
    }

    /// <summary>
    /// A streamed object's tail as a file to open (<see cref="Tail"/>): as long as the file, a range of the tail handed out
    /// in place, any other refused.
    /// </summary>
    private sealed class TailSource(PendingObject owner) : ISegmentSource
    {
        public long Length => owner._written;

        public ValueTask<SegmentLease> ReadAsync(SegmentRange range, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new ValueTask<SegmentLease>(Lease(range));
        }

        public ValueTask ReadAsync(ReadOnlyMemory<SegmentRange> ranges, Memory<SegmentLease> leases, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ReadOnlySpan<SegmentRange> wanted = ranges.Span;
            Span<SegmentLease> filled = leases.Span;
            for (int i = 0; i < wanted.Length; i++)
            {
                filled[i] = Lease(wanted[i]);
            }

            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private SegmentLease Lease(SegmentRange range)
        {
            ObjectDisposedException.ThrowIf(owner._end is not null, owner);
            long from = owner._tailFrom;
            if (from < 0 || owner._tail is not { } tail || range.Offset < from || range.Offset + range.Length > owner._written)
            {
                throw new TailMissedException($"Bytes [{range.Offset}, {range.Offset + range.Length}) of '{owner._key}' lie before the tail it kept, from {from}.");
            }

            return new SegmentLease(new ReadOnlySequence<byte>(tail, (int)(range.Offset - from), (int)range.Length));
        }
    }

    /// <summary>
    /// The reader of a streamed object's kept tail (<see cref="Tail"/>), which reads in place and asks an open to read first
    /// within the tail it holds, past a boundary of the tail's alignment, where an open reads at least the format's window,
    /// and from a boundary of its own: more than the tail of a small footer.
    /// </summary>
    private sealed class TailReader(SourceReader inner, int kept) : ISegmentReader
    {
        public bool ReadsInPlace => true;

        public int TailReadSize => Math.Max((kept - Vorticity.File.VortexFileFormat.TailAlignment) & -Vorticity.File.VortexFileFormat.TailAlignment, Vorticity.File.VortexFileFormat.TailAlignment);

        public ValueTask<long> GetLengthAsync(CancellationToken cancellationToken) => inner.GetLengthAsync(cancellationToken);

        public ValueTask<Buffers.SegmentOwner> ReadAsync(Serialization.Schemas.SegmentSpec spec, CancellationToken cancellationToken) =>
            inner.ReadAsync(spec, cancellationToken);

        public ValueTask ReadManyAsync(SegmentRequestSet requests, CancellationToken cancellationToken) => inner.ReadManyAsync(requests, cancellationToken);

        public ValueTask<Buffers.SegmentOwner> ReadRangeAsync(long offset, int length, int alignment, CancellationToken cancellationToken) =>
            inner.ReadRangeAsync(offset, length, alignment, cancellationToken);

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    /// <summary>A read of a streamed object's kept tail (<see cref="Tail"/>) reached before it: the object is read back once put.</summary>
    internal sealed class TailMissedException(string message) : Exception(message);
}
