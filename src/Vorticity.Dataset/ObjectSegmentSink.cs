using System;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.IO;
using Vorticity.Paging;
using Vorticity.Writing;

namespace Vorticity.Dataset;

/// <summary>
/// An <see cref="ISegmentSink"/> that writes one object of an <see cref="IObjectStore"/> into its <see cref="Pending"/> bytes,
/// which hold it whole up to a threshold and send it to the store past it. Disposing the sink ends the writing, and only that:
/// a writer disposes its sink before the file is known to be complete, and the pending object is then committed or given up,
/// which its own owner decides (<see cref="PendingObject.CommitAsync"/>, <see cref="PendingObject.DiscardAsync"/>).
/// </summary>
internal sealed class ObjectSegmentSink : ISegmentSink, IAsyncDisposable
{
    /// <summary>The most bytes an object takes unless the dataset says otherwise: none, the store refuses what its parts cannot reach.</summary>
    public const long DefaultMaxBytes = long.MaxValue;

    /// <summary>
    /// The bytes past which the object is sent as it is written rather than held: the part threshold every store uses by
    /// default, under which an object goes in one request anyway and the dataset reads its statistics from memory, without a
    /// request.
    /// </summary>
    internal const long DefaultStreamedFromBytes = 32L << 20;

    private readonly long _maxBytes;

    // Whether the writer disposed the sink: it takes no bytes after that.
    private bool _ended;

    /// <summary>
    /// Opens a sink that will create <paramref name="key"/>, its bytes counted under the process's memory budget until they
    /// are committed or given up; <paramref name="maxBytes"/> of 0 means <see cref="DefaultMaxBytes"/>, and
    /// <paramref name="streamedFrom"/> of 0 <see cref="DefaultStreamedFromBytes"/>. A <paramref name="bound"/> is the most
    /// bytes the object takes if it streams (<see cref="PendingObject.Bound"/>); -1 for none.
    /// </summary>
    public ObjectSegmentSink(IObjectStore store, string key, long maxBytes = 0, long streamedFrom = 0, long bound = -1)
        : this(new PendingObject(store, key, WriterMemory.OfProcess(), streamedFrom == 0 ? DefaultStreamedFromBytes : streamedFrom, bound), maxBytes)
    {
    }

    /// <summary>A sink that writes into <paramref name="pending"/>; <paramref name="maxBytes"/> of 0 means <see cref="DefaultMaxBytes"/>.</summary>
    internal ObjectSegmentSink(PendingObject pending, long maxBytes = 0)
    {
        ArgumentNullException.ThrowIfNull(pending);
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        Pending = pending;
        _maxBytes = maxBytes == 0 ? DefaultMaxBytes : maxBytes;
    }

    /// <summary>The bytes the sink writes into, which outlive it until they are committed or given up.</summary>
    internal PendingObject Pending { get; }

    /// <inheritdoc/>
    public long Position => Pending.Written;

    /// <inheritdoc/>
    public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        if (_ended)
        {
            throw new InvalidOperationException(
                $"'{Pending.Key}' is closed: its writer disposed it, and a sink takes no bytes after that.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        long wanted = Pending.Written + data.Length;
        if (wanted > _maxBytes)
        {
            throw new ObjectStoreException(
                $"'{Pending.Key}' would take {wanted} bytes, over the {_maxBytes} an object may take " +
                "(DatasetOptions.MaxObjectBytes).");
        }

        // An object held whole goes with its length; one streamed was announced to the store as at most its
        // bound, which the store refuses content past, so the rewrite hears of it here, at the write.
        if (Pending.Bound >= 0 && wanted > Pending.Bound)
        {
            throw new ObjectPastBoundException(
                $"'{Pending.Key}' would take {wanted} bytes, past the {Pending.Bound} its rewrite announced to the store.");
        }

        return Pending.WriteAsync(data, cancellationToken);
    }

    /// <inheritdoc/>
    public void KeepTail() => Pending.KeepTail();

    /// <summary>
    /// Does nothing: nothing is durable until the object exists, and the object exists all at once or not at all, which is
    /// <see cref="PendingObject.CommitAsync"/>.
    /// </summary>
    public ValueTask FlushAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.CompletedTask;
    }

    /// <summary>Ends the writing: the sink takes no more bytes, and its pending bytes wait for their commit.</summary>
    public ValueTask DisposeAsync()
    {
        _ended = true;
        return ValueTask.CompletedTask;
    }
}
