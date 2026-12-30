using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO.Pipelines;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Buffers;
using Vorticity.Execution;
using Vorticity.IO;
using Vorticity.Sealing;

namespace Vorticity.Dataset;

/// <summary>
/// A dataset's store in a session that holds a keyring: the dataset's own objects sealed on their
/// way in, and its commit objects opened on their way out, so that the commit protocol, the tree and
/// vacuum read plaintext as they do on a plain dataset.
/// </summary>
/// <remarks>
/// <para>
/// A dataset is encrypted when its commit objects are sealed: the first commit object read tells this
/// store which, and from then on one of the other kind is refused, since a dataset that mixed sealed
/// and plain objects would be a downgrade. A dataset created with <see cref="DatasetOptions.Encrypted"/>
/// starts sealed, under a data key drawn for it and a dataset id of 16 random bytes, which every sealed
/// object carries as its key context.
/// </para>
/// <para>
/// What it seals: the commit objects, each bound to the dataset's id and its version, and the data
/// objects and the rollups' objects, each bound to the uid its key and its entry name. Anything else
/// under the store stays as it is, since the dataset neither writes nor reads it. A writer seals under the
/// data key of the newest commit object it has read, so the writers of a dataset share one, and
/// <see cref="RekeyAsync"/> draws another for the next commit.
/// </para>
/// <para>
/// What it opens: the commit objects only, by their head, in the one request a plain one costs when the
/// store gives the object's length with its answer. A data object, and a rollup's object, is opened through
/// a sealed reader over the store's own bytes (<see cref="OpenDataAsync(string, UInt128, long, CancellationToken, ISealedFrameCache?, bool, long)"/>),
/// which serves the Vortex open from the read that brought the trailer. A read with no open keeps the
/// trailer and the frames of the declared regions in the session's synopsis cache, the sealed bytes as
/// the store holds them. A head says what the store holds: the sealed length.
/// </para>
/// </remarks>
internal sealed class SealedObjectStore : IObjectStore
{
    /// <summary>The frame size of what a dataset seals: the format's default.</summary>
    internal const int FrameLog2 = SealedFormat.DefaultFrameLog2;

    /// <summary>The room a first read of a commit object leaves for its header, which a usual descriptor fits.</summary>
    private const int HeaderAllowance = 4096;

    /// <summary>
    /// How far into a commit object a first read reaches to bring a range back with the header in one
    /// request; a range past it costs a read of the header first.
    /// </summary>
    private const long SpeculativeBytes = 1L << 20;

    /// <summary>The commit objects whose layout is kept: a starting point, each is a descriptor and a cipher.</summary>
    private const int MaxLayouts = 4096;

    private const int Unknown = 0;
    private const int Plain = 1;
    private const int Sealed = 2;

    private static ReadOnlySpan<byte> CommitMagic => "VXCOMMIT"u8;

    private readonly IObjectStore _inner;
    private readonly SessionKeys _keys;
    private readonly object _gate = new object();

    // The layouts kept, by commit object key. The store holds each layout it keeps, and a read holds the one it uses until
    // it has decrypted with it: a layout the store lets go of, past the cap, for a newer object under its key, for its
    // deletion or at the store's disposal, wipes its data key once the last read holding it is done, never under it.
    private readonly Dictionary<string, CommitLayout> _layouts = new Dictionary<string, CommitLayout>(StringComparer.Ordinal);

    // The layouts kept, in the order a clock passes them to let one go past the cap: one a read took since the clock last
    // passed it goes round once more, so a layout every read takes, as the root's commit object's, stays.
    private readonly LinkedList<CommitLayout> _clock = new LinkedList<CommitLayout>();

    // The trailers of the data objects read with no open of them, by key, which the next such read opens from with no read
    // of the envelope's end: a few hundred bytes each, what the object's envelope says, no plaintext; a mebibyte of them kept
    // whatever the registry of kept memory asks, some three thousand objects.
    private readonly ClockMemo<string, byte[]> _trailers = ClockMemo<string, byte[]>.Kept(TrailerFloorBytes, StringComparer.Ordinal);
    private const long TrailerFloorBytes = 1L << 20;

    /// <summary>The bytes of the trailers the store keeps now.</summary>
    internal long HeldBytes => _trailers.Held;

    /// <summary>Lets go of up to <paramref name="bytes"/> of the trailers above the floor, only what no read took since the timer's turn before when <paramref name="stale"/>.</summary>
    internal long LetGo(long bytes, bool stale) => _trailers.LetGo(bytes, stale);

    // What a trailer kept costs beyond its bytes: its array, its key and its slot.
    private const int TrailerOverhead = 128;
    private int _kind;
    private byte[]? _datasetId;
    private KeyName? _current;
    private ulong _currentVersion;
    private long _keyGeneration;
    private KeyName? _pending;
    private int _disposed;

    internal SealedObjectStore(IObjectStore inner, SessionKeys keys)
    {
        _inner = inner;
        _keys = keys;
    }

    /// <summary>The store under this one.</summary>
    internal IObjectStore Inner => _inner;

    /// <summary>
    /// This dataset's objects read from <paramref name="copy"/>, a store that holds copies of them as this one's inner store
    /// holds them: sealed as this one knows them to be, opened with its keys. What a compaction reads its inputs through
    /// once it copied them to its scratch.
    /// </summary>
    internal SealedObjectStore ReadingFrom(IObjectStore copy)
    {
        SealedObjectStore over = new SealedObjectStore(copy, _keys);
        Volatile.Write(ref over._kind, Volatile.Read(ref _kind));
        return over;
    }

    /// <summary>Whether the dataset is encrypted, which the first commit object read, or the creation, decides.</summary>
    internal bool Seals => Volatile.Read(ref _kind) == Sealed;

    /// <summary>Whether the dataset is known to be plain.</summary>
    internal bool KnownPlain => Volatile.Read(ref _kind) == Plain;

    /// <summary>
    /// The store a dataset of <paramref name="session"/> reads and writes through: this one over
    /// <paramref name="store"/> when the session holds a keyring, <paramref name="store"/> otherwise.
    /// </summary>
    internal static IObjectStore Over(IObjectStore store, VortexSession session) =>
        store is SealedObjectStore || session.Keys is not { } keys ? store : new SealedObjectStore(store, keys);

    /// <summary>Starts an encrypted dataset: a dataset id, and a data key drawn for it, for its first commit.</summary>
    /// <exception cref="InvalidOperationException">The store has read a commit object already.</exception>
    internal async ValueTask StartSealedAsync(CancellationToken cancellationToken)
    {
        byte[] id = new byte[SealedFormat.ObjectIdBytes];
        RandomNumberGenerator.Fill(id);
        using DataKey key = await _keys.GenerateAsync(id, cancellationToken).ConfigureAwait(false);
        lock (_gate)
        {
            if (_kind != Unknown)
            {
                throw new InvalidOperationException("The store has read a commit object already; a dataset is encrypted when it is created.");
            }

            _datasetId = id;
            Adopt(new KeyName(key.KeyId, key.WrappedKey.ToArray()));
            Volatile.Write(ref _kind, Sealed);
        }
    }

    /// <summary>
    /// How many data keys this store has sealed under, each one a rekey replaced: the count when an object was started,
    /// below the count when its commit is put, says the object may be sealed under a key the dataset no longer seals
    /// with (<see cref="DatasetOperation.KeyGeneration"/>).
    /// </summary>
    internal long KeyGeneration => Atomic.Read(ref _keyGeneration);

    /// <summary>Makes <paramref name="name"/> the key writers seal under, counting a generation when it is another key; under the gate.</summary>
    private void Adopt(KeyName name)
    {
        if (_current is not { } held || held.KeyId != name.KeyId || !held.Wrapped.AsSpan().SequenceEqual(name.Wrapped))
        {
            Atomic.Increment(ref _keyGeneration);
        }

        _current = name;
    }

    /// <summary>Draws the data key the next commit object, and every object after it, is sealed under.</summary>
    /// <exception cref="InvalidOperationException">The dataset is not encrypted.</exception>
    internal async ValueTask RekeyAsync(CancellationToken cancellationToken)
    {
        byte[] id = DatasetId();
        using DataKey key = await _keys.GenerateAsync(id, cancellationToken).ConfigureAwait(false);
        lock (_gate)
        {
            _pending = new KeyName(key.KeyId, key.WrappedKey.ToArray());
        }
    }

    /// <summary>Forgets a rekey whose commit did not land.</summary>
    internal void AbandonRekey()
    {
        lock (_gate)
        {
            _pending = null;
        }
    }

    // ---- IObjectStore ----------------------------------------------------------------------

    /// <inheritdoc/>
    public ObjectStoreCapabilities Capabilities => _inner.Capabilities;

    /// <summary>The store it seals the objects of's.</summary>
    public CostProfile CostProfile => _inner.CostProfile;

    /// <inheritdoc/>
    /// <remarks>A commit object's plaintext, decrypted and copied into the destination; anything else as the store under it holds it.</remarks>
    public ValueTask<ObjectRead> ReadAsync(string key, long offset, Memory<byte> destination, string? ifToken, CancellationToken cancellationToken) =>
        CommitKey.TryParse(key, out ulong version)
            ? ReadCommitIntoAsync(key, version, offset, destination, cancellationToken)
            : _inner.ReadAsync(key, offset, destination, ifToken, cancellationToken);

    /// <inheritdoc/>
    /// <remarks>A commit object's plaintext as <see cref="ReadAsync"/> reads it, its absence asked of the store under this one without an exception.</remarks>
    public ValueTask<ObjectRead?> ReadIfPresentAsync(string key, long offset, Memory<byte> destination, string? ifToken, CancellationToken cancellationToken) =>
        CommitKey.TryParse(key, out ulong version)
            ? ReadCommitIntoAsync(key, version, offset, destination, ifPresent: true, cancellationToken)
            : _inner.ReadIfPresentAsync(key, offset, destination, ifToken, cancellationToken);

    /// <inheritdoc/>
    public async ValueTask<ObjectRead> ReadTailAsync(string key, Memory<byte> destination, CancellationToken cancellationToken)
    {
        if (!CommitKey.TryParse(key, out ulong version))
        {
            return await _inner.ReadTailAsync(key, destination, cancellationToken).ConfigureAwait(false);
        }

        long length = await CommitLengthAsync(key, cancellationToken).ConfigureAwait(false);
        return await ReadCommitIntoAsync(key, version, Math.Max(0, length - destination.Length), destination, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public ValueTask<ObjectHead?> HeadAsync(string key, CancellationToken cancellationToken) => _inner.HeadAsync(key, cancellationToken);

    /// <inheritdoc/>
    public async ValueTask<PutOutcome> PutAsync(string key, PipeReader content, long length, PutCondition condition, CancellationToken cancellationToken)
    {
        (PutOutcome outcome, _) = await PutSealedAsync(key, content, length, condition, cancellationToken).ConfigureAwait(false);
        return outcome;
    }

    /// <inheritdoc/>
    public async ValueTask<PutOutcome> PutAsync(string key, PipeReader content, long length, long maxLength, PutCondition condition, CancellationToken cancellationToken)
    {
        (PutOutcome outcome, _) = await PutSealedAsync(key, content, length, condition, cancellationToken, maxLength).ConfigureAwait(false);
        return outcome;
    }

    /// <inheritdoc/>
    public async ValueTask<PutOutcome> PutAsync(string key, ReadOnlySequence<byte> content, PutCondition condition, CancellationToken cancellationToken)
    {
        (PutOutcome outcome, _) = await PutSealedAsync(key, content, condition, cancellationToken).ConfigureAwait(false);
        return outcome;
    }

    /// <summary>A commit object's bytes from <paramref name="offset"/>, its plaintext when it is sealed, copied into <paramref name="destination"/>.</summary>
    private async ValueTask<ObjectRead> ReadCommitIntoAsync(string key, ulong version, long offset, Memory<byte> destination, CancellationToken cancellationToken) =>
        await ReadCommitIntoAsync(key, version, offset, destination, ifPresent: false, cancellationToken).ConfigureAwait(false)
        ?? throw ObjectNotFoundException.For(key);

    /// <summary>
    /// <see cref="ReadCommitIntoAsync(string, ulong, long, Memory{byte}, CancellationToken)"/>, with <paramref name="ifPresent"/>
    /// an absent commit object answered null, asked of the store under this one without an exception.
    /// </summary>
    private async ValueTask<ObjectRead?> ReadCommitIntoAsync(
        string key, ulong version, long offset, Memory<byte> destination, bool ifPresent, CancellationToken cancellationToken)
    {
        ObjectRange? read;
        if (!KnownPlain)
        {
            read = await ReadCommitAsync(key, version, offset, destination.Length, ifPresent, cancellationToken).ConfigureAwait(false);
        }
        else if (offset == 0)
        {
            read = await PlainCommitAsync(key, destination.Length, ifPresent, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            read = await InnerRangeAsync(key, offset, destination.Length, ifPresent, cancellationToken).ConfigureAwait(false);
        }

        if (read is not { } found)
        {
            return null;
        }

        using ObjectRange range = found;
        range.Bytes.CopyTo(destination.Span);
        long length = range.ObjectLength >= 0 ? range.ObjectLength : await CommitLengthAsync(key, cancellationToken).ConfigureAwait(false);
        return new ObjectRead(range.Length, length, range.Token);
    }

    /// <inheritdoc/>
    public ValueTask DeleteAsync(IReadOnlyList<string> keys, CancellationToken cancellationToken)
    {
        foreach (string key in keys)
        {
            Forget(key);
        }

        return _inner.DeleteAsync(keys, cancellationToken);
    }

    /// <inheritdoc/>
    public IAsyncEnumerable<ObjectListing> ListAsync(string prefix, string? startAfter, CancellationToken cancellationToken) =>
        _inner.ListAsync(prefix, startAfter, cancellationToken);

    /// <summary>Wipes the keys of the commit objects it opened, each once no read decrypts with it; the store under it stays the caller's.</summary>
    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            lock (_gate)
            {
                foreach (CommitLayout layout in _layouts.Values)
                {
                    layout.Release();
                }

                _layouts.Clear();
                _clock.Clear();
            }
        }

        return ValueTask.CompletedTask;
    }

    // ---- puts ------------------------------------------------------------------------------

    /// <summary>
    /// Creates an object from bytes in memory: handed to the store under this one where they lie when
    /// they go plain, sealed on their way, as a stream's are, when they are one of an encrypted
    /// dataset's commit or data objects.
    /// </summary>
    internal async ValueTask<(PutOutcome Outcome, long StoredLength)> PutSealedAsync(
        string key, ReadOnlySequence<byte> content, PutCondition condition, CancellationToken cancellationToken)
    {
        bool commit = CommitKey.TryParse(key, out _);
        if (commit)
        {
            // The first commit of a dataset created plain in a session that holds a keyring.
            Interlocked.CompareExchange(ref _kind, Plain, Unknown);
        }

        if (!Seals || (!commit && !TryUid(key, out _) && !TryRollupUid(key, out _)))
        {
            return (await _inner.PutAsync(key, content, condition, cancellationToken).ConfigureAwait(false), content.Length);
        }

        return await PutSealedAsync(key, PipeReader.Create(content), content.Length, condition, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Creates an object, sealed when it is one of an encrypted dataset's commit or data objects and as
    /// given otherwise, and answers what the store answered and the bytes it now holds.
    /// </summary>
    /// <param name="key">The object's key.</param>
    /// <param name="content">Its bytes, streamed.</param>
    /// <param name="length">Their length, or -1 when unknown.</param>
    /// <param name="condition">When the put may write.</param>
    /// <param name="cancellationToken">Cancels the put.</param>
    /// <param name="maxLength">
    /// When the length is unknown, the most bytes the content holds, or -1: sealed, the bound of what
    /// that many plaintext bytes take.
    /// </param>
    internal async ValueTask<(PutOutcome Outcome, long StoredLength)> PutSealedAsync(
        string key, PipeReader content, long length, PutCondition condition, CancellationToken cancellationToken, long maxLength = -1)
    {
        bool commit = CommitKey.TryParse(key, out ulong version);
        bool data = !commit && TryUid(key, out _);
        UInt128 rollup = default;
        bool rolledUp = !commit && !data && TryRollupUid(key, out rollup);
        if (commit)
        {
            // The first commit of a dataset created plain in a session that holds a keyring.
            Interlocked.CompareExchange(ref _kind, Plain, Unknown);
        }

        if (!Seals || (!commit && !data && !rolledUp))
        {
            return (await _inner.PutAsync(key, content, length, maxLength, condition, cancellationToken).ConfigureAwait(false), length);
        }

        byte[] id = DatasetId();
        KeyName name;
        lock (_gate)
        {
            name = (commit ? _pending : null) ?? _current
                ?? throw new InvalidOperationException("The dataset's data key is not known yet: its latest commit object is read before anything is put.");
        }

        byte[] objectId = new byte[SealedFormat.ObjectIdBytes];
        if (commit)
        {
            RandomNumberGenerator.Fill(objectId);
        }
        else if (rolledUp)
        {
            // Bound as a data object is, to the uid its entry names, which its reader checks (OpenDataAsync).
            UidBytes(rollup).CopyTo(objectId, 0);
        }
        else
        {
            _ = TryUid(key, out Guid uid);
            uid.TryWriteBytes(objectId);
        }

        SealParameters parameters = new SealParameters(FrameLog2, objectId, Binding(id, commit ? version : null), id, ReadOnlyMemory<byte>.Empty);
        int descriptorLength = SealDescriptor.LengthOf(name.KeyId, id.Length, name.Wrapped.Length);

        // A content of unknown length is put as unknown, its sealed length following from the
        // plaintext's once it has ended.
        long sealedLength = length < 0 ? -1 : SealedFormat.SealedLength(descriptorLength, length, 1 << FrameLog2);
        long sealedBound = length >= 0 || maxLength < 0 ? -1 : SealedFormat.SealedLength(descriptorLength, maxLength, 1 << FrameLog2);
        DataKey dataKey = await _keys.UnwrapAsync(name.KeyId, name.Wrapped, id, cancellationToken).ConfigureAwait(false);

        Pipe pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 1 << 20, resumeWriterThreshold: 1 << 19, useSynchronizationContext: false));
        Task<(Exception? Failure, long Taken)> produce = ProduceAsync(pipe.Writer, content, length, parameters, dataKey, cancellationToken);
        PutOutcome outcome;
        try
        {
            outcome = await _inner.PutAsync(key, pipe.Reader, sealedLength, sealedBound, condition, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await pipe.Reader.CompleteAsync().ConfigureAwait(false);
            await produce.ConfigureAwait(false);
            throw;
        }

        (Exception? failure, long taken) = await produce.ConfigureAwait(false);
        if (outcome == PutOutcome.Created && failure is not null)
        {
            throw failure;
        }

        if (sealedLength < 0)
        {
            sealedLength = SealedFormat.SealedLength(descriptorLength, taken, 1 << FrameLog2);
        }

        if (commit && outcome == PutOutcome.Created)
        {
            lock (_gate)
            {
                if (version > _currentVersion)
                {
                    Adopt(name);
                    _currentVersion = version;
                }

                if (ReferenceEquals(name, _pending))
                {
                    _pending = null;
                }
            }
        }

        return (outcome, sealedLength);
    }

    /// <summary>
    /// Seals <paramref name="content"/> into <paramref name="sealedBytes"/> as the put reads it, a
    /// mebibyte flushed at a time; <paramref name="length"/> is -1 for a content of unknown length. The
    /// failure is returned rather than thrown: a put that finds the key taken lets go of the bytes
    /// before their end, and that is no failure of the put. The plaintext's bytes are returned with it.
    /// </summary>
    private static async Task<(Exception? Failure, long Taken)> ProduceAsync(
        PipeWriter sealedBytes, PipeReader content, long length, SealParameters parameters, DataKey dataKey, CancellationToken cancellationToken)
    {
        bool handedOver = false;
        // Released in the finally below whatever happens: the process's account.
        SealingSegmentSink sink = new SealingSegmentSink(sealedBytes, parameters, _ =>
        {
            handedOver = true;
            return new ValueTask<DataKey>(dataKey);
        })
        {
            Account = QueryMemoryBudget.Process.Account,
        };
        Exception? failure = null;
        long taken = 0;
        try
        {
            while (true)
            {
                ReadResult result = await content.ReadAsync(cancellationToken).ConfigureAwait(false);
                foreach (ReadOnlyMemory<byte> segment in result.Buffer)
                {
                    await sink.WriteAsync(segment, cancellationToken).ConfigureAwait(false);
                }

                taken += result.Buffer.Length;
                content.AdvanceTo(result.Buffer.End);
                if (length >= 0 && taken > length)
                {
                    throw new ObjectStoreException($"The content was announced as {length} bytes and runs past them.");
                }

                if (sink.UnflushedBytes >= 1 << 20)
                {
                    await sink.FlushAsync(cancellationToken).ConfigureAwait(false);
                }

                if (result.IsCompleted)
                {
                    break;
                }
            }

            if (length >= 0 && taken != length)
            {
                throw new ObjectStoreException($"The content was announced as {length} bytes and ended after {taken}.");
            }

            await sink.FinishAsync(cancellationToken).ConfigureAwait(false);
            await sink.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception caught)
        {
            failure = caught;
        }
        finally
        {
            sink.Release();
            if (!handedOver)
            {
                dataKey.Dispose();
            }

            await content.CompleteAsync(failure).ConfigureAwait(false);
            await sealedBytes.CompleteAsync(failure).ConfigureAwait(false);
        }

        return (failure, taken);
    }

    // ---- commit objects --------------------------------------------------------------------

    /// <summary>The plaintext length of a commit object, which a head does not say: the stored length less the envelope, for a sealed one.</summary>
    internal async ValueTask<long> CommitLengthAsync(string key, CancellationToken cancellationToken)
    {
        if (!Seals || !CommitKey.TryParse(key, out ulong version))
        {
            ObjectHead head = await _inner.HeadAsync(key, cancellationToken).ConfigureAwait(false) ?? throw ObjectNotFoundException.For(key);
            return head.Length;
        }

        CommitLayout? layout = Hold(key);
        if (layout is null)
        {
            Resolved resolved = (await ResolveAsync(key, version, 1, ifPresent: false, cancellationToken).ConfigureAwait(false))!.Value;
            resolved.Head.Dispose();
            layout = resolved.Layout!;
        }

        long plainLength = layout.PlainLength;
        layout.Release();
        return plainLength;
    }

    /// <summary>A range of the store under this one; with <paramref name="ifPresent"/>, null for an absent key rather than thrown.</summary>
    private async ValueTask<ObjectRange?> InnerRangeAsync(string key, long offset, int length, bool ifPresent, CancellationToken cancellationToken) =>
        ifPresent
            ? await _inner.GetRangeIfPresentAsync(key, offset, length, cancellationToken).ConfigureAwait(false)
            : await _inner.GetRangeAsync(key, offset, length, cancellationToken).ConfigureAwait(false);

    /// <summary>The head of a commit object of a plain dataset, whose magic is still checked: a sealed one among them is refused.</summary>
    private async ValueTask<ObjectRange?> PlainCommitAsync(string key, int length, bool ifPresent, CancellationToken cancellationToken)
    {
        if (await InnerRangeAsync(key, 0, length, ifPresent, cancellationToken).ConfigureAwait(false) is not { } range)
        {
            return null;
        }

        if (StartsWith(range, SealedFormat.HeaderMagic))
        {
            range.Dispose();
            throw Mixed(key, sealedAmongPlain: true);
        }

        return range;
    }

    private async ValueTask<ObjectRange?> ReadCommitAsync(
        string key, ulong version, long offset, int length, bool ifPresent, CancellationToken cancellationToken, KeptPage? keep = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        for (int attempt = 0; ; attempt++)
        {
            CommitLayout? layout = Hold(key);
            Resolved resolved = default;
            if (layout is null)
            {
                if (await ResolveAsync(key, version, offset + (long)length, ifPresent, cancellationToken).ConfigureAwait(false) is not { } found)
                {
                    return null;
                }

                resolved = found;
                if (resolved.Layout is null)
                {
                    // The dataset turned out plain: the bytes asked for, cut out of the read.
                    using (resolved.Head)
                    {
                        return Cut(resolved.Head, offset, length);
                    }
                }

                layout = resolved.Layout;
            }

            try
            {
                long plainLength = layout.PlainLength;
                if (offset >= plainLength && !(offset == 0 && plainLength == 0))
                {
                    throw new ArgumentOutOfRangeException(nameof(offset), offset, $"'{key}' holds {plainLength} bytes, so the range starts past its end.");
                }

                int wanted = (int)Math.Min(length, plainLength - offset);
                if (wanted == 0)
                {
                    return new ObjectRange(new SegmentLease(ReadOnlyMemory<byte>.Empty), layout.Token, plainLength);
                }

                (long frameStart, long frameEnd) = layout.Frames(offset, wanted);
                (long cipherStart, long cipherEnd) = layout.Cipher(frameStart, frameEnd);
                if (resolved.Layout is not null && cipherEnd <= resolved.Head.Length)
                {
                    // Handed over only once the frames authenticate.
                    byte[]? heldBytes = keep is null ? null : layout.Kept(resolved.Head.Contiguous().Span, 0, frameStart, frameEnd, offset);
                    ObjectRange opened = layout.Open(resolved.Head.Contiguous().Span, 0, frameStart, frameEnd, offset, wanted, layout.Token);
                    keep?.Bytes = heldBytes;
                    return opened;
                }

                if (await InnerRangeAsync(key, cipherStart, checked((int)(cipherEnd - cipherStart)), ifPresent, cancellationToken).ConfigureAwait(false)
                    is not { } read)
                {
                    // Gone since its layout was read.
                    Forget(key);
                    return null;
                }

                using ObjectRange cipher = read;
                if (!string.Equals(layout.Token, cipher.Token, StringComparison.Ordinal))
                {
                    // Removed and created again under its key since its layout was read.
                    Forget(key, layout);
                    if (attempt == 0)
                    {
                        continue;
                    }

                    throw new VortexFormatException($"'{key}' changed under this reader: it was {layout.Token} and is now {cipher.Token}.");
                }

                if (cipher.Length != cipherEnd - cipherStart)
                {
                    throw new CommitFormatException($"'{key}' ends before the frames its layout names.");
                }

                byte[]? keptBytes = keep is null ? null : layout.Kept(cipher.Contiguous().Span, cipherStart, frameStart, frameEnd, offset);
                ObjectRange range = layout.Open(cipher.Contiguous().Span, cipherStart, frameStart, frameEnd, offset, wanted, cipher.Token);
                keep?.Bytes = keptBytes;
                return range;
            }
            finally
            {
                resolved.Head.Dispose();
                layout.Release();
            }
        }
    }

    /// <summary>
    /// Reads a commit object's head, with as much of its frames as a range ending at
    /// <paramref name="plainEnd"/> needs, and makes its layout: the descriptor, the length the store
    /// gave, the binding to the dataset and the version, and the key, its commitment checked. The
    /// caller holds the layout, and releases it. The layout is null when the object turns out plain
    /// on a dataset whose kind was not known yet, the read handed back as it is.
    /// </summary>
    private async ValueTask<Resolved?> ResolveAsync(string key, ulong version, long plainEnd, bool ifPresent, CancellationToken cancellationToken)
    {
        int frameSize = 1 << FrameLog2;
        long reach = Math.Clamp(plainEnd, 1, SpeculativeBytes);
        long frames = ((reach - 1) / frameSize) + 1;
        int window = checked((int)(HeaderAllowance + (frames * (frameSize + SealedFormat.TagBytes))));
        if (await InnerRangeAsync(key, 0, window, ifPresent, cancellationToken).ConfigureAwait(false) is not { } head)
        {
            return null;
        }

        bool kept = false;
        try
        {
            if (!StartsWith(head, SealedFormat.HeaderMagic))
            {
                if (Seals || !StartsWith(head, CommitMagic))
                {
                    throw Seals
                        ? Mixed(key, sealedAmongPlain: false)
                        : new CommitFormatException($"'{key}' starts with neither a commit object's magic nor a sealed object's.");
                }

                Interlocked.CompareExchange(ref _kind, Plain, Unknown);
                kept = true;
                return new Resolved(null, head);
            }

            ReadOnlySpan<byte> bytes = head.Contiguous().Span;
            if (bytes.Length < SealedFormat.HeaderPrefixBytes)
            {
                throw new CommitFormatException($"'{key}' is {bytes.Length} bytes, too few for a sealed header.");
            }

            int descriptorLength = BinaryPrimitives.ReadInt32LittleEndian(bytes[8..]);
            if (descriptorLength <= 0 || descriptorLength > SealedFormat.MaxDescriptorBytes)
            {
                throw new CommitFormatException($"'{key}' claims a descriptor of {descriptorLength} bytes.");
            }

            // The header as the store holds it, which a synopsis cache keeps with the frames of a page (KeptPage).
            SealDescriptor descriptor;
            byte[] headerBytes;
            if (SealedFormat.HeaderPrefixBytes + descriptorLength <= bytes.Length)
            {
                descriptor = Descriptor(bytes.Slice(SealedFormat.HeaderPrefixBytes, descriptorLength), descriptorLength, key);
                headerBytes = bytes[..(SealedFormat.HeaderPrefixBytes + descriptorLength)].ToArray();
            }
            else
            {
                using ObjectRange whole = await _inner
                    .GetRangeAsync(key, 0, SealedFormat.HeaderPrefixBytes + descriptorLength, cancellationToken).ConfigureAwait(false);
                ReadOnlySpan<byte> header = whole.Contiguous().Span;
                if (header.Length != SealedFormat.HeaderPrefixBytes + descriptorLength)
                {
                    throw new CommitFormatException($"'{key}' ends inside its sealed header.");
                }

                descriptor = Descriptor(header[SealedFormat.HeaderPrefixBytes..], descriptorLength, key);
                headerBytes = header.ToArray();
            }

            long objectLength = head.ObjectLength >= 0
                ? head.ObjectLength
                : head.Length < window
                    ? head.Length
                    : (await _inner.HeadAsync(key, cancellationToken).ConfigureAwait(false) ?? throw ObjectNotFoundException.For(key)).Length;
            long framesStart = SealedFormat.HeaderPrefixBytes + descriptorLength;
            long plainLength = SealedFormat.PlainLength(
                objectLength - SealedFormat.OneEpochTrailerBytes(descriptorLength) - framesStart, descriptor.FrameSize);
            if (plainLength < 0)
            {
                throw new CommitFormatException($"'{key}' is {objectLength} bytes, which no whole sealed commit object of its descriptor measures: it is torn.");
            }

            CommitLayout layout = await LayoutAsync(key, version, descriptor, headerBytes, plainLength, head.Token, cancellationToken).ConfigureAwait(false);
            Remember(key, version, layout);
            kept = true;
            return new Resolved(layout, head);
        }
        finally
        {
            if (!kept)
            {
                head.Dispose();
            }
        }
    }

    /// <summary>
    /// The cipher of a commit object whose header, as the store holds it, is <paramref name="header"/>, once its descriptor is
    /// checked against the dataset and the version, and its commitment against the key.
    /// </summary>
    private async ValueTask<CommitLayout> LayoutAsync(
        string key, ulong version, SealDescriptor descriptor, byte[] header, long plainLength, string token, CancellationToken cancellationToken)
    {
        if (descriptor.KeyContext.Length != SealedFormat.ObjectIdBytes)
        {
            throw VortexEncryptionException.Unauthenticated($"'{key}' names no dataset in its key context: it is not one of this dataset's commit objects.");
        }

        byte[] id;
        lock (_gate)
        {
            // The first commit object read names the dataset, as a handle trusts the latest version it lists.
            _datasetId ??= descriptor.KeyContext.ToArray();
            id = _datasetId;
            Volatile.Write(ref _kind, Sealed);
        }

        if (!descriptor.KeyContext.Span.SequenceEqual(id) || !descriptor.Binding.SequenceEqual(Binding(id, version)))
        {
            throw VortexEncryptionException.Unauthenticated(
                $"'{key}' is bound to another dataset or another version: it was copied or moved under this key.");
        }

        DataKey dataKey = await _keys.UnwrapAsync(descriptor, cancellationToken).ConfigureAwait(false);
        try
        {
            return new CommitLayout(key, descriptor, header, plainLength, token, Cipher(dataKey, descriptor, key));
        }
        finally
        {
            dataKey.Dispose();
        }
    }

    /// <summary>
    /// A range of commit object <paramref name="key"/>'s plaintext, as a read of it gives, and what a synopsis cache keeps of it
    /// for a tree page: the object's header and the frames that hold the range, as the store holds them, with their places
    /// (<see cref="OpenKeptPageAsync"/>). The kept form is null when the dataset turned out plain.
    /// </summary>
    internal async ValueTask<(ObjectRange Range, byte[]? Kept)> ReadCommitKeptAsync(
        string key, ulong version, long offset, int length, CancellationToken cancellationToken)
    {
        KeptPage keep = new KeptPage();
        ObjectRange range = await ReadCommitAsync(key, version, offset, length, ifPresent: false, cancellationToken, keep).ConfigureAwait(false)
            ?? throw ObjectNotFoundException.For(key);
        return (range, keep.Bytes);
    }

    /// <summary>
    /// The <paramref name="length"/> bytes of the page whose kept form <paramref name="kept"/> is, decrypted: the header in it
    /// checked as a read from the store checks it, against this dataset and the commit object's
    /// <paramref name="version"/>, its key unwrapped by the session and every frame authenticated. Null when it does not
    /// open: malformed, another dataset's or version's, a key the session cannot unwrap, a frame that fails. The caller
    /// checks the page against its hash.
    /// </summary>
    /// <remarks>
    /// Only once the store knows the dataset from a commit object it read, or from its creation: a kept form never names the
    /// dataset, which the first commit object read does.
    /// </remarks>
    internal async ValueTask<byte[]?> OpenKeptPageAsync(ulong version, ReadOnlyMemory<byte> kept, int length, CancellationToken cancellationToken)
    {
        byte[] id;
        lock (_gate)
        {
            if (_kind != Sealed || _datasetId is null)
            {
                return null;
            }

            id = _datasetId;
        }

        if (!KeptPage.TryRead(kept.Span, out int headerLength, out long plainLength, out long frameStart, out long offset)
            || length <= 0 || offset < frameStart || offset + length > plainLength)
        {
            return null;
        }

        string key = CommitKey.For(version);
        SealDescriptor descriptor;
        try
        {
            ReadOnlySpan<byte> header = kept.Span.Slice(KeptPage.HeadBytes, headerLength);
            int descriptorLength = BinaryPrimitives.ReadInt32LittleEndian(header[8..]);
            if (!header.StartsWith(SealedFormat.HeaderMagic) || descriptorLength != headerLength - SealedFormat.HeaderPrefixBytes)
            {
                return null;
            }

            descriptor = Descriptor(header[SealedFormat.HeaderPrefixBytes..], descriptorLength, key);
        }
        catch (VortexException)
        {
            return null;
        }

        if (descriptor.KeyContext.Length != SealedFormat.ObjectIdBytes
            || !descriptor.KeyContext.Span.SequenceEqual(id) || !descriptor.Binding.SequenceEqual(Binding(id, version)))
        {
            return null;
        }

        CommitLayout layout;
        try
        {
            DataKey dataKey = await _keys.UnwrapAsync(descriptor, cancellationToken).ConfigureAwait(false);
            try
            {
                byte[] header = kept.Span.Slice(KeptPage.HeadBytes, headerLength).ToArray();
                layout = new CommitLayout(key, descriptor, header, plainLength, KeptPage.Token, Cipher(dataKey, descriptor, key));
            }
            finally
            {
                dataKey.Dispose();
            }
        }
        catch (VortexEncryptionException)
        {
            return null;
        }

        try
        {
            (long start, long end) = layout.Frames(offset, length);
            (long cipherStart, long cipherEnd) = layout.Cipher(start, end);
            ReadOnlySpan<byte> frames = kept.Span[(KeptPage.HeadBytes + headerLength)..];
            if (start != frameStart || frames.Length != cipherEnd - cipherStart)
            {
                return null;
            }

            using ObjectRange page = layout.Open(frames, cipherStart, start, end, offset, length, KeptPage.Token);
            return page.Bytes.ToArray();
        }
        catch (VortexEncryptionException)
        {
            return null;
        }
        finally
        {
            layout.Release();
        }
    }

    /// <summary>
    /// What a synopsis cache keeps of a sealed dataset's tree page: the header of the commit object that holds it and the
    /// frames that hold it, as the store holds them, after their places, so that a handle opened later reads the page with no
    /// request. Its header: the header's length, the object's plaintext length, the plaintext offset of the first frame and
    /// of the page, little-endian.
    /// </summary>
    private sealed class KeptPage
    {
        /// <summary>The bytes before the commit object's header.</summary>
        internal const int HeadBytes = 4 + 8 + 8 + 8;

        /// <summary>The token of a range opened from a kept form, which no store gave.</summary>
        internal const string Token = "kept";

        /// <summary>The kept form a read of the store made, or null.</summary>
        internal byte[]? Bytes { get; set; }

        /// <summary>The kept form of the frames <paramref name="frames"/>, from plaintext <paramref name="frameStart"/>, that hold a page at plaintext <paramref name="offset"/>.</summary>
        internal static byte[] Write(ReadOnlySpan<byte> header, long plainLength, long frameStart, long offset, ReadOnlySpan<byte> frames)
        {
            byte[] kept = new byte[HeadBytes + header.Length + frames.Length];
            BinaryPrimitives.WriteInt32LittleEndian(kept, header.Length);
            BinaryPrimitives.WriteInt64LittleEndian(kept.AsSpan(4), plainLength);
            BinaryPrimitives.WriteInt64LittleEndian(kept.AsSpan(12), frameStart);
            BinaryPrimitives.WriteInt64LittleEndian(kept.AsSpan(20), offset);
            header.CopyTo(kept.AsSpan(HeadBytes));
            frames.CopyTo(kept.AsSpan(HeadBytes + header.Length));
            return kept;
        }

        /// <summary>What the head of <paramref name="kept"/> says; false when it cannot be a kept form.</summary>
        internal static bool TryRead(ReadOnlySpan<byte> kept, out int headerLength, out long plainLength, out long frameStart, out long offset)
        {
            headerLength = 0;
            plainLength = frameStart = offset = 0;
            if (kept.Length < HeadBytes + SealedFormat.HeaderPrefixBytes)
            {
                return false;
            }

            headerLength = BinaryPrimitives.ReadInt32LittleEndian(kept);
            plainLength = BinaryPrimitives.ReadInt64LittleEndian(kept[4..]);
            frameStart = BinaryPrimitives.ReadInt64LittleEndian(kept[12..]);
            offset = BinaryPrimitives.ReadInt64LittleEndian(kept[20..]);
            return headerLength > SealedFormat.HeaderPrefixBytes
                && headerLength <= SealedFormat.HeaderPrefixBytes + SealedFormat.MaxDescriptorBytes
                && headerLength <= kept.Length - HeadBytes
                && plainLength > 0 && frameStart >= 0 && offset >= 0;
        }
    }

    /// <summary>The first epoch's cipher, its commitment checked in constant time.</summary>
    private static EpochCipher Cipher(DataKey dataKey, SealDescriptor descriptor, string key)
    {
        Span<byte> epochKey = stackalloc byte[SealedFormat.KeyBytes];
        Span<byte> commitment = stackalloc byte[SealedFormat.CommitmentBytes];
        try
        {
            SealedFormat.Derive(dataKey.Key, descriptor.Salt, descriptor.Hash, 0, 0, epochKey, commitment);
            if (!CryptographicOperations.FixedTimeEquals(commitment, descriptor.Commitment))
            {
                throw VortexEncryptionException.Unauthenticated(
                    $"The key of '{key}' is not the one its commitment names: the object was altered, or its data key is another's.");
            }

            return new EpochCipher(epochKey);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(epochKey);
        }
    }

    /// <summary>The layout kept for <paramref name="key"/>, held for the caller, who releases it; null when none is kept.</summary>
    private CommitLayout? Hold(string key)
    {
        lock (_gate)
        {
            if (!_layouts.TryGetValue(key, out CommitLayout? layout))
            {
                return null;
            }

            layout.Used = true;
            layout.Hold();
            return layout;
        }
    }

    /// <summary>
    /// Keeps a layout its caller holds, unless one of the same object is kept already, which stays; and makes the data key
    /// of the newest commit read the one writers seal under.
    /// </summary>
    private void Remember(string key, ulong version, CommitLayout layout)
    {
        lock (_gate)
        {
            if (version > _currentVersion)
            {
                Adopt(new KeyName(layout.Descriptor.KeyId, layout.Descriptor.WrappedKey.ToArray()));
                _currentVersion = version;
            }

            if (_disposed != 0)
            {
                return;
            }

            if (_layouts.TryGetValue(key, out CommitLayout? kept))
            {
                // Two reads resolved the object at once: the layout kept first stays, and this one goes with its read.
                if (string.Equals(kept.Token, layout.Token, StringComparison.Ordinal))
                {
                    return;
                }

                LetGo(kept);
            }

            layout.Hold();
            _layouts[key] = layout;
            _clock.AddLast(layout.Node);
            while (_layouts.Count > MaxLayouts)
            {
                LinkedListNode<CommitLayout> oldest = _clock.First!;
                _clock.Remove(oldest);
                if (oldest.Value.Used)
                {
                    oldest.Value.Used = false;
                    _clock.AddLast(oldest);
                }
                else
                {
                    _layouts.Remove(oldest.Value.Key);
                    oldest.Value.Release();
                }
            }
        }
    }

    /// <summary>Lets go of the layout kept for <paramref name="key"/>, or only of <paramref name="stale"/> when it is given and still kept.</summary>
    private void Forget(string key, CommitLayout? stale = null)
    {
        lock (_gate)
        {
            if (_layouts.TryGetValue(key, out CommitLayout? layout) && (stale is null || ReferenceEquals(layout, stale)))
            {
                LetGo(layout);
            }
        }
    }

    /// <summary>Takes a kept layout out of the layouts and the clock and releases the store's hold on it; under the gate.</summary>
    private void LetGo(CommitLayout layout)
    {
        _layouts.Remove(layout.Key);
        _clock.Remove(layout.Node);
        layout.Release();
    }

    // ---- data objects ----------------------------------------------------------------------

    /// <summary>
    /// A reader over the data object under <paramref name="key"/>: a sealed reader on an encrypted
    /// dataset, its object id checked against <paramref name="uid"/> when the entry names one, which
    /// keeps its sealed bytes in <paramref name="cache"/> when one is given; the object as it lies
    /// otherwise.
    /// </summary>
    /// <remarks>
    /// <paramref name="tailBytes"/>, the plaintext's last bytes the open that follows reads, sizes the reader's first read
    /// (<see cref="SealedSegmentReader.OpenAsync"/>): the object whole when it is read whole, its footer otherwise.
    /// </remarks>
    /// <exception cref="VortexEncryptionException">The object is plain in an encrypted dataset, or not the one its entry names.</exception>
    internal async ValueTask<ISegmentReader> OpenDataAsync(
        string key, UInt128 uid, long length, CancellationToken cancellationToken, ISealedFrameCache? cache = null, bool footerless = false, long tailBytes = 0)
    {
        ObjectStoreSource source = new ObjectStoreSource(_inner, key, length);
        if (!Seals)
        {
            return source;
        }

        try
        {
            // A read with no open, and no cache that keeps the trailer, opens from the trailer the last such read kept: it
            // reads the regions its table of contents declares, not the file's tail, which the envelope's end read and
            // decrypted each question for nothing, a fifth of a sealed lookup.
            byte[]? trailer = footerless && cache is null && _trailers.TryGet(key, out byte[] held) ? held : null;
            SealedSegmentReader reader = await SealedSegmentReader.OpenAsync(
                source,
                ownsInner: true,
                Unwrapping(key, uid),
                cancellationToken,
                cache: cache,
                trailer: trailer,
                keepTrailer: footerless && cache is null && trailer is null,
                tailBytes: footerless ? 0 : tailBytes).ConfigureAwait(false);
            if (reader.Trailer is { } read)
            {
                _trailers.Keep(key, read, read.Length + TrailerOverhead, out _);
            }

            return reader;
        }
        catch (VortexFormatException cause)
        {
            await source.DisposeAsync().ConfigureAwait(false);
            bool plain = await EndsPlainAsync(_inner, key, cancellationToken).ConfigureAwait(false);
            if (plain)
            {
                throw Mixed(key, sealedAmongPlain: false);
            }

            // Another sealed object put under the key, of another length than the entry records: the
            // authenticated entry and the object disagree, a binding that fails as an object id would.
            if (source.LengthRefused)
            {
                throw VortexEncryptionException.Unauthenticated(
                    $"'{key}' is not the object its entry names: its length is not the one its entry records.", cause);
            }

            throw;
        }
        catch
        {
            await source.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// The reader over a data object of the dataset behind <paramref name="store"/>, sealed or plain as
    /// the dataset is, told the object's length when its entry records it, which spares a request. A
    /// sealed reader keeps its sealed bytes in <paramref name="cache"/> when one is given.
    /// </summary>
    internal static ValueTask<ISegmentReader> OpenDataAsync(
        IObjectStore store, string key, UInt128 uid, long length, CancellationToken cancellationToken, ISealedFrameCache? cache = null,
        bool footerless = false, long tailBytes = 0) =>
        store is SealedObjectStore sealedStore
            ? sealedStore.OpenDataAsync(key, uid, length, cancellationToken, cache, footerless, tailBytes)
            : new ValueTask<ISegmentReader>(new ObjectStoreSource(store, key, length));

    /// <summary>
    /// The reader over a data object of the dataset behind <paramref name="store"/> whose bytes were read whole into
    /// <paramref name="bytes"/>, sealed or plain as the dataset is: the reader <see cref="OpenDataAsync(IObjectStore, string, UInt128, long, CancellationToken, ISealedFrameCache?, bool, long)"/>
    /// opens over the store, its envelope bound to the same object id, with no read of the store.
    /// </summary>
    internal static ValueTask<ISegmentReader> OpenDataAsync(IObjectStore store, ReadOnlyMemory<byte> bytes, string key, UInt128 uid, CancellationToken cancellationToken) =>
        store is SealedObjectStore { Seals: true } sealedStore
            ? sealedStore.OpenReadAsync(bytes, key, uid, cancellationToken)
            : new ValueTask<ISegmentReader>(new MemorySegmentSource(bytes));

    /// <summary>The sealed reader over <paramref name="bytes"/>, the object <paramref name="key"/> read whole.</summary>
    private async ValueTask<ISegmentReader> OpenReadAsync(ReadOnlyMemory<byte> bytes, string key, UInt128 uid, CancellationToken cancellationToken)
    {
        MemorySegmentSource source = new MemorySegmentSource(bytes);
        try
        {
            return await SealedSegmentReader.OpenAsync(source, ownsInner: true, Unwrapping(key, uid), cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await source.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// The data key of the object <paramref name="key"/>, unwrapped once its envelope is found to bind the object id its entry
    /// records, <paramref name="uid"/>; any id when the entry records none.
    /// </summary>
    private Func<SealDescriptor, CancellationToken, ValueTask<DataKey>> Unwrapping(string key, UInt128 uid) => (descriptor, token) =>
    {
        if (uid != UInt128.Zero && !descriptor.ObjectId.SequenceEqual(UidBytes(uid)))
        {
            throw VortexEncryptionException.Unauthenticated(
                $"'{key}' is not the object its entry names: its envelope binds another object id.");
        }

        return _keys.UnwrapAsync(descriptor, token);
    };

    /// <summary>
    /// What verification finds wrong with a sealed object's envelope beyond its frames: two copies of
    /// the descriptor that are not the same bytes. Null when they are, or when the dataset is plain.
    /// </summary>
    internal async ValueTask<string?> CheckEnvelopeAsync(string key, CancellationToken cancellationToken)
    {
        if (!Seals)
        {
            return null;
        }

        using ObjectRange prefix = await _inner.GetRangeAsync(key, 0, HeaderAllowance, cancellationToken).ConfigureAwait(false);
        ReadOnlyMemory<byte> head = prefix.Contiguous();
        if (head.Length < SealedFormat.HeaderPrefixBytes || !head.Span.StartsWith(SealedFormat.HeaderMagic))
        {
            return $"'{key}' does not start as a sealed object";
        }

        int descriptorLength = BinaryPrimitives.ReadInt32LittleEndian(head.Span[8..]);
        if (descriptorLength <= 0 || SealedFormat.HeaderPrefixBytes + descriptorLength > head.Length)
        {
            return string.Create(CultureInfo.InvariantCulture, $"'{key}' claims a descriptor of {descriptorLength} bytes");
        }

        ObjectHead stored = await _inner.HeadAsync(key, cancellationToken).ConfigureAwait(false) ?? throw ObjectNotFoundException.For(key);
        int tail = (int)Math.Min(stored.Length, SealedFormat.OneEpochTrailerBytes(descriptorLength) + HeaderAllowance);
        using ObjectRange end = await _inner.GetRangeAsync(key, stored.Length - tail, tail, cancellationToken).ConfigureAwait(false);
        return Compare(key, head.Span.Slice(SealedFormat.HeaderPrefixBytes, descriptorLength), end.Contiguous().Span, stored.Length);

        static string? Compare(string key, ReadOnlySpan<byte> descriptor, ReadOnlySpan<byte> trailer, long objectLength)
        {
            int trailerLength;
            try
            {
                trailerLength = SealedLayout.TrailerLength(trailer, objectLength);
            }
            catch (VortexFormatException malformed)
            {
                return $"'{key}': {malformed.Message}";
            }

            if (trailerLength > trailer.Length || trailerLength < descriptor.Length)
            {
                return string.Create(CultureInfo.InvariantCulture, $"'{key}' has a trailer of {trailerLength} bytes, which cannot hold its descriptor");
            }

            return trailer[^trailerLength..][..descriptor.Length].SequenceEqual(descriptor)
                ? null
                : $"'{key}' carries two different descriptors, at its head and in its trailer";
        }
    }

    // ---- helpers ---------------------------------------------------------------------------

    private byte[] DatasetId()
    {
        lock (_gate)
        {
            return _kind == Sealed && _datasetId is { } id
                ? id
                : throw new InvalidOperationException("The dataset is not encrypted, or its latest commit object is not read yet.");
        }
    }

    /// <summary>What an object of the dataset is bound to: the SHA-256 of the dataset's id, and of a commit object's version after it.</summary>
    private static byte[] Binding(ReadOnlySpan<byte> datasetId, ulong? version)
    {
        Span<byte> input = stackalloc byte[SealedFormat.ObjectIdBytes + 8];
        datasetId.CopyTo(input);
        int length = SealedFormat.ObjectIdBytes;
        if (version is { } committed)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(input[length..], committed);
            length += 8;
        }

        return SHA256.HashData(input[..length]);
    }

    /// <summary>The uid a data object's key names: <c>data/&lt;uid&gt;.vortex</c>, the uid in 32 hexadecimal digits.</summary>
    internal static bool TryUid(string key, out Guid uid)
    {
        uid = Guid.Empty;
        return key.Length == CommitKey.DataPrefix.Length + 32 + CommitKey.DataSuffix.Length
            && key.StartsWith(CommitKey.DataPrefix, StringComparison.Ordinal)
            && key.EndsWith(CommitKey.DataSuffix, StringComparison.Ordinal)
            && Guid.TryParseExact(key.AsSpan(CommitKey.DataPrefix.Length, 32), "N", out uid);
    }

    /// <summary>The uid a rollup's key names: <c>rollups/&lt;uid&gt;.vxr</c>, the uid in 32 hexadecimal digits (<see cref="CommitKey.ForRollup"/>).</summary>
    internal static bool TryRollupUid(string key, out UInt128 uid)
    {
        uid = default;
        return key.Length == CommitKey.RollupPrefix.Length + 32 + CommitKey.RollupSuffix.Length
            && key.StartsWith(CommitKey.RollupPrefix, StringComparison.Ordinal)
            && key.EndsWith(CommitKey.RollupSuffix, StringComparison.Ordinal)
            && UInt128.TryParse(key.AsSpan(CommitKey.RollupPrefix.Length, 32), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uid);
    }

    /// <summary>The 16 bytes of an entry's uid as a sealed object's id holds them: the identity's own bytes.</summary>
    internal static byte[] UidBytes(UInt128 uid)
    {
        byte[] bytes = new byte[16];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, (ulong)(uid >> 64));
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(8), (ulong)uid);
        return bytes;
    }

    private static SealDescriptor Descriptor(ReadOnlySpan<byte> bytes, int length, string key)
    {
        SealDescriptor descriptor = SealDescriptor.Read(bytes, out int consumed);
        if (consumed != length)
        {
            throw new CommitFormatException($"The descriptor of '{key}' takes {consumed} bytes and its header says {length}.");
        }

        return descriptor;
    }

    private static bool StartsWith(in ObjectRange range, ReadOnlySpan<byte> magic)
    {
        if (range.Length < magic.Length)
        {
            return false;
        }

        Span<byte> first = stackalloc byte[8];
        range.Bytes.Slice(0, magic.Length).CopyTo(first);
        return first[..magic.Length].SequenceEqual(magic);
    }

    /// <summary>The bytes <c>[offset, offset + length)</c> of a read that began at offset zero, copied out, as the store would have answered them.</summary>
    private static ObjectRange Cut(in ObjectRange read, long offset, int length)
    {
        if (offset >= read.Length && !(offset == 0 && read.Length == 0))
        {
            throw new ArgumentOutOfRangeException(nameof(offset), offset, "The range starts past the end of the object.");
        }

        int available = (int)Math.Min(length, read.Length - offset);
        byte[] copy = read.Bytes.Slice(offset, available).ToArray();
        return new ObjectRange(new SegmentLease(copy), read.Token, read.ObjectLength);
    }

    private static async ValueTask<bool> EndsPlainAsync(IObjectStore store, string key, CancellationToken cancellationToken)
    {
        // The object's own end, whatever length its entry recorded: a plain file put in its place
        // has another length.
        try
        {
            byte[] end = new byte[4];
            ObjectRead read = await store.ReadTailAsync(key, end, cancellationToken).ConfigureAwait(false);
            return read.BytesRead == end.Length && end.AsSpan().SequenceEqual("VTXF"u8);
        }
        catch (Exception unread) when (unread is not (OperationCanceledException or OutOfMemoryException))
        {
            // The object cannot even be read back to tell: the format error says more. A cancellation is the caller's, and
            // goes on: told as a plain end, it became a format error.
            VortexTelemetry.LetGo(unread, "sealed.plain_end");
            return false;
        }
    }

    private static VortexEncryptionException Mixed(string key, bool sealedAmongPlain) =>
        VortexEncryptionException.Refused(sealedAmongPlain
            ? $"'{key}' is sealed and the dataset's commit objects are plain: a dataset is sealed whole or not at all."
            : $"'{key}' is plain and the dataset is encrypted: a dataset is sealed whole or not at all, and a plain object in it is refused.");

    /// <summary>What a first read of a commit object made of it: its layout, null for a plain one, and the read itself.</summary>
    private readonly record struct Resolved(CommitLayout? Layout, ObjectRange Head);

    /// <summary>A data key as a sealed object names it: the key that wrapped it and the wrapped bytes.</summary>
    private sealed record KeyName(string KeyId, byte[] Wrapped);

    /// <summary>
    /// What a commit object's head says, and its key: everything a range of it needs to be read in one request. It is made
    /// held once, for whoever made it, and wipes its key when the last hold is released.
    /// </summary>
    private sealed class CommitLayout
    {
        private readonly long _framesStart;
        private readonly EpochCipher _cipher;
        private int _holds = 1;

        internal CommitLayout(string key, SealDescriptor descriptor, byte[] header, long plainLength, string token, EpochCipher cipher)
        {
            Key = key;
            Node = new LinkedListNode<CommitLayout>(this);
            Descriptor = descriptor;
            Header = header;
            _framesStart = header.Length;
            PlainLength = plainLength;
            Token = token;
            _cipher = cipher;
        }

        /// <summary>The object's header as the store holds it, its frames after it.</summary>
        internal byte[] Header { get; }

        /// <summary>The commit object's key.</summary>
        internal string Key { get; }

        /// <summary>Its place on the store's clock while the store keeps it.</summary>
        internal LinkedListNode<CommitLayout> Node { get; }

        /// <summary>Whether a read took it from the store's layouts since the clock last passed it; under the store's gate.</summary>
        internal bool Used { get; set; }

        internal SealDescriptor Descriptor { get; }

        internal long PlainLength { get; }

        internal string Token { get; }

        private int FrameSize => Descriptor.FrameSize;

        private long FrameCount => SealedFormat.FrameCount(PlainLength, FrameSize);

        /// <summary>The plaintext bounds of the frames that hold <c>[offset, offset + length)</c>.</summary>
        internal (long Start, long End) Frames(long offset, int length)
        {
            long start = offset / FrameSize * FrameSize;
            long end = Math.Min((((offset + length - 1) / FrameSize) + 1) * FrameSize, PlainLength);
            return (start, end);
        }

        /// <summary>The object range of the frames between plaintext <paramref name="frameStart"/> and <paramref name="frameEnd"/>.</summary>
        internal (long Start, long End) Cipher(long frameStart, long frameEnd)
        {
            long first = frameStart / FrameSize;
            long last = (frameEnd - 1) / FrameSize;
            long stride = FrameSize + SealedFormat.TagBytes;
            return (_framesStart + (first * stride), _framesStart + (last * stride) + (frameEnd - (last * FrameSize)) + SealedFormat.TagBytes);
        }

        /// <summary>Decrypts the frames out of <paramref name="cipher"/>, whose first byte is object offset <paramref name="cipherBase"/>, and hands out the range asked for.</summary>
        internal ObjectRange Open(ReadOnlySpan<byte> cipher, long cipherBase, long frameStart, long frameEnd, long offset, int length, string token)
        {
            int plainBytes = checked((int)(frameEnd - frameStart));
            WipedBuffer buffer = WipedBuffer.Rent(plainBytes);
            try
            {
                Span<byte> plain = buffer.Array.AsSpan(0, plainBytes);
                AesGcm aes = _cipher.Rent();
                try
                {
                    for (long at = frameStart; at < frameEnd; at += FrameSize)
                    {
                        long index = at / FrameSize;
                        int frame = (int)Math.Min(FrameSize, PlainLength - at);
                        long cipherOffset = _framesStart + (index * (FrameSize + SealedFormat.TagBytes));
                        int relative = checked((int)(cipherOffset - cipherBase));
                        EpochCipher.Open(
                            aes, index, index == FrameCount - 1, cipher.Slice(relative, frame), cipher.Slice(relative + frame, SealedFormat.TagBytes),
                            plain.Slice((int)(at - frameStart), frame), cipherOffset);
                    }
                }
                finally
                {
                    _cipher.Return(aes);
                }

                return new ObjectRange(new SegmentLease(buffer.Array.AsMemory((int)(offset - frameStart), length), buffer), token, PlainLength);
            }
            catch
            {
                buffer.Dispose();
                throw;
            }
        }

        /// <summary>
        /// The kept form of the frames between plaintext <paramref name="frameStart"/> and <paramref name="frameEnd"/>, out of
        /// <paramref name="cipher"/>, whose first byte is object offset <paramref name="cipherBase"/>, for a page at plaintext
        /// <paramref name="offset"/>: what <see cref="Open"/> authenticated, as the store holds it.
        /// </summary>
        internal byte[] Kept(ReadOnlySpan<byte> cipher, long cipherBase, long frameStart, long frameEnd, long offset)
        {
            (long start, long end) = Cipher(frameStart, frameEnd);
            ReadOnlySpan<byte> frames = cipher.Slice(checked((int)(start - cipherBase)), checked((int)(end - start)));
            return KeptPage.Write(Header, PlainLength, frameStart, offset, frames);
        }

        /// <summary>One more hold; only on a layout that is held already, as one the store keeps is.</summary>
        internal void Hold() => Interlocked.Increment(ref _holds);

        /// <summary>Lets go of a hold: the last one wipes the key.</summary>
        internal void Release()
        {
            if (Interlocked.Decrement(ref _holds) == 0)
            {
                _cipher.Dispose();
            }
        }
    }

    /// <summary>The array of a block of the pool, wiped as it goes back: a commit object's plaintext does not outlive its lease there.</summary>
    private sealed class WipedBuffer : IDisposable
    {
        private byte[]? _array;

        private WipedBuffer(byte[] array) => _array = array;

        internal byte[] Array => _array ?? throw new ObjectDisposedException(nameof(WipedBuffer));

        internal static WipedBuffer Rent(int length) => new WipedBuffer(Blocks.Rent<byte>(Math.Max(length, 1)).Array());

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _array, null) is { } array)
            {
                CryptographicOperations.ZeroMemory(array);
                Blocks.ReturnBytes(array);
            }
        }
    }
}
