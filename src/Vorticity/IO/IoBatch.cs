using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Buffers;
using Vorticity.Execution;
using Vorticity.Serialization.Schemas;
using Vorticity.Writing;

namespace Vorticity.IO;

/// <summary>
/// A batch of positional reads of one file, each into a block of the pool whose address never moves, and what follows
/// them: the slots of a request set filled, the runs of a request set published as views, or the block of one read handed
/// over. Kept between batches, its arrays grown once.
/// </summary>
/// <remarks>
/// <para>
/// No thread of the library waits for the device. Linux serves on the caller's thread what its page cache holds
/// (<see cref="IPositionalReader.TryReadWithoutWaiting"/>); every other read is the system's asynchronous read
/// (<see cref="IPositionalReader.ReadAsync"/>): on Windows an overlapped read the completion port ends
/// (<see cref="OverlappedReads"/>); on Unix the framework's, until io_uring serves it there. The reads of a batch are in
/// flight together, <see cref="InFlight"/> at most, so that a cold device serves them side by side.
/// </para>
/// <para>
/// A failure fails the batch once every read in flight has ended: no read writes into a block the batch has given back.
/// </para>
/// </remarks>
internal sealed class IoBatch
{
    /// <summary>The reads of a batch in flight at once at most.</summary>
    private const int InFlight = 64;

    private IPositionalReader _reader = null!;
    private CancellationToken _cancellation;
    private BlockOwner?[] _blocks = [];
    private int[] _lengths = [];
    private long[] _offsets = [];
    private int[] _read = [];
    private int[] _slots = [];
    private int[] _pending = [];
    private readonly Execution.Begun<int>[] _flight = new Execution.Begun<int>[InFlight];
    private int _count;

    /// <summary>A batch of reads of <paramref name="reader"/>, empty.</summary>
    internal static IoBatch Rent(IPositionalReader reader, CancellationToken cancellationToken)
    {
        IoBatch batch = SpareSlots<IoBatch>.Take() ?? new IoBatch();
        batch._reader = reader;
        batch._cancellation = cancellationToken;
        return batch;
    }

    /// <summary>The reads added.</summary>
    internal int Count => _count;

    /// <summary>Adds the read of <paramref name="length"/> bytes at <paramref name="offset"/> into the start of <paramref name="block"/>, which is the batch's until it ends.</summary>
    internal void Add(BlockOwner block, int length, long offset) => Add(block, length, offset, -1);

    /// <summary>As <see cref="Add(BlockOwner, int, long)"/>, the block going to slot <paramref name="slot"/> of the request set once read.</summary>
    internal void Add(BlockOwner block, int length, long offset, int slot)
    {
        if (_count == _blocks.Length)
        {
            int capacity = Math.Max(16, 2 * _count);
            Array.Resize(ref _blocks, capacity);
            Array.Resize(ref _lengths, capacity);
            Array.Resize(ref _offsets, capacity);
            Array.Resize(ref _read, capacity);
            Array.Resize(ref _slots, capacity);
            Array.Resize(ref _pending, capacity);
        }

        _blocks[_count] = block;
        _lengths[_count] = length;
        _offsets[_count] = offset;
        _slots[_count] = slot;
        _read[_count] = 0;
        _count++;
    }

    /// <summary>Reads the one read added and hands its block over; the batch goes back to its kind.</summary>
    [AsyncMethodBuilder(typeof(KeptAsyncMethodBuilder<>))]
    internal async ValueTask<SegmentOwner> ReadOneAsync()
    {
        try
        {
            await ReadAllAsync().ConfigureAwait(false);
            SegmentOwner owner = _blocks[0]!;
            _blocks[0] = null;
            return owner;
        }
        finally
        {
            DisposeBlocks();
            Return();
        }
    }

    /// <summary>
    /// Reads every read added, then fills each read's slot of <paramref name="requests"/> with its block and completes the
    /// set; on a failure gives the blocks back and abandons the set's pending slots.
    /// </summary>
    [AsyncMethodBuilder(typeof(KeptAsyncMethodBuilder))]
    internal async ValueTask FillAsync(SegmentRequestSet requests)
    {
        try
        {
            await ReadAllAsync().ConfigureAwait(false);
            for (int i = 0; i < _count; i++)
            {
                BlockOwner block = _blocks[i]!;
                _blocks[i] = null;
                requests.SetResult(_slots[i], block);
            }

            requests.Complete();
        }
        catch
        {
            requests.AbandonPending();
            throw;
        }
        finally
        {
            DisposeBlocks();
            Return();
        }
    }

    /// <summary>
    /// Reads every read added, run <c>r</c> of <paramref name="scratch"/> into block <c>r</c>, then publishes each run's
    /// segments into <paramref name="requests"/> as <see cref="CoalescedReads.Publish"/> does and completes the set; on a
    /// failure abandons its pending slots. The batch gives the scratch back either way, and its own reference on each block.
    /// </summary>
    [AsyncMethodBuilder(typeof(KeptAsyncMethodBuilder))]
    internal async ValueTask PublishAsync(SegmentRequestSet requests, ReadScratch scratch, SegmentReadOptions options)
    {
        try
        {
            await ReadAllAsync().ConfigureAwait(false);
            for (int r = 0; r < _count; r++)
            {
                CoalescedReads.Publish(requests, _blocks[r]!, in scratch.Runs[r], scratch.Sorted, scratch.Order, options);
            }

            requests.Complete();
        }
        catch
        {
            requests.AbandonPending();
            throw;
        }
        finally
        {
            // Each published slot took its own reference on its run's block: this gives back the batch's.
            for (int r = 0; r < _count; r++)
            {
                _blocks[r]?.Release();
                _blocks[r] = null;
            }

            scratch.Return();
            Return();
        }
    }

    /// <summary>Gives back a batch that will not be read, the blocks added with it: what a caller does when it fails before the reads start.</summary>
    internal void Discard()
    {
        DisposeBlocks();
        Return();
    }

    /// <summary>
    /// Every read added, whole: what the caller's thread is served without waiting first, then the rest by the system,
    /// <see cref="InFlight"/> at once, each read awaited in turn and the next started as one ends. A failure is thrown once
    /// every read started has ended.
    /// </summary>
    [AsyncMethodBuilder(typeof(KeptAsyncMethodBuilder))]
    private async ValueTask ReadAllAsync()
    {
        _cancellation.ThrowIfCancellationRequested();
        int pending = 0;
        for (int i = 0; i < _count; i++)
        {
            int read = _reader.TryReadWithoutWaiting(_blocks[i]!.WritableSpan[.._lengths[i]], _offsets[i]);
            if (read != _lengths[i])
            {
                _read[i] = Math.Max(read, 0);
                _pending[pending++] = i;
            }
        }

        ExceptionDispatchInfo? failure = null;
        int started = 0;
        for (int ended = 0; ended < pending; ended++)
        {
            for (; started < pending && started - ended < InFlight && failure is null; started++)
            {
                try
                {
                    // Kept to be awaited below, each exactly once: the reads are in flight together.
                    _flight[started % InFlight].Keep(ReadRestAsync(_pending[started]));
                }
                catch (Exception error)
                {
                    // A read that fails as it starts is the batch's failure: those in flight still end before it is thrown.
                    failure ??= ExceptionDispatchInfo.Capture(error);
                    break;
                }
            }

            if (ended >= started)
            {
                // A failure stopped the starts, and every read started has ended.
                break;
            }

            int i = _pending[ended];
            try
            {
                _read[i] += await _flight[ended % InFlight].TakeAsync().ConfigureAwait(false);

                // A short count is legal and not the end; none at all is a file shorter than its footer says.
                while (_read[i] < _lengths[i])
                {
                    int more = await ReadRestAsync(i).ConfigureAwait(false);
                    if (more <= 0)
                    {
                        SegmentIo.ThrowTruncatedRead(_offsets[i], _lengths[i], _read[i]);
                    }

                    _read[i] += more;
                }
            }
            catch (Exception error)
            {
                // The first failure is the batch's; the reads in flight still end before it is thrown.
                failure ??= ExceptionDispatchInfo.Capture(error);
            }
        }

        failure?.Throw();
    }

    /// <summary>The system's read of what read <paramref name="i"/> still lacks.</summary>
    private ValueTask<int> ReadRestAsync(int i) =>
        _reader.ReadAsync(_blocks[i]!.WritableMemory(_read[i], _lengths[i] - _read[i]), _offsets[i] + _read[i], _cancellation);

    /// <summary>Gives back to the pool the blocks no slot took and no caller was handed.</summary>
    private void DisposeBlocks()
    {
        for (int i = 0; i < _count; i++)
        {
            _blocks[i]?.Dispose();
            _blocks[i] = null;
        }
    }

    /// <summary>Gives the batch back for the next, dropping what it was told of, which is the caller's.</summary>
    private void Return()
    {
        _count = 0;
        _reader = null!;
        _cancellation = default;
        _ = SpareSlots<IoBatch>.Give(this);
    }
}
