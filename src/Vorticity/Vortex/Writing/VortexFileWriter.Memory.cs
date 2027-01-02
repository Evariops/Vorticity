using System.Threading;
using System.Threading.Tasks;
using Vorticity.Buffers;
using Vorticity.Execution;
using Vorticity.Paging;

namespace Vorticity;

public sealed partial class VortexFileWriter
{
    // What the writer takes its memory in: a work of its own under its session's jobs' budget, or the one of the job it writes for.
    private readonly WriterMemory _memory;

    /// <summary>
    /// What the writer's blocks are counted in, its builders' stores and arenas, its dictionaries', its indexes' and its
    /// lanes'. It refuses none: the writer waits for the room before it takes a block's copy (<see cref="HoldRoomAsync"/>),
    /// and cannot go back on a chunk half encoded.
    /// </summary>
    internal MemoryAccount Account => _memory.Account;

    /// <summary>
    /// Has <paramref name="bytes"/> the writer is about to take lent, on the flow that drives it, between two blocks. Without
    /// the room, what it holds goes first, by what it costs the file: its blocks in flight land and its chunks in emission
    /// end, those encoded go to the file, and its job gives back what it started ahead, all of which leaves the file the same;
    /// then the rows its columns gather are written, in chunks shorter than they would be. It waits after that, and once the
    /// memory will never have the room, lets go of its columns' counts, then goes on without it.
    /// </summary>
    /// <returns>What was lent, for <see cref="WriterMemory.Close"/> once the block is taken; 0 for none.</returns>
    /// <remarks>
    /// Nothing asked, a writer whose caller never flushes held its whole file encoded until it completed it: 78 MiB for a
    /// file of 76 MB, under a budget of 2.
    /// </remarks>
    private ValueTask<long> HoldRoomAsync(long bytes, CancellationToken cancellationToken)
    {
        if (bytes <= 0)
        {
            return default;
        }

        return _memory.Raise(bytes) is > 0 and long raised ? new ValueTask<long>(raised) : MakeRoomForAsync(bytes, cancellationToken);
    }

    private async ValueTask<long> MakeRoomForAsync(long bytes, CancellationToken cancellationToken)
    {
        await LandAsync().ConfigureAwait(false);
        LetIdleGo();
        await EmissionsEndAsync().ConfigureAwait(false);
        await FlushChunksAsync().ConfigureAwait(false);
        if (_memory.Raise(bytes) > 0)
        {
            return bytes;
        }

        if (_memory.GiveBackAhead is { } giveBack)
        {
            await giveBack().ConfigureAwait(false);
            if (_memory.Raise(bytes) > 0)
            {
                return bytes;
            }
        }

        if (Atomic.Read(ref _gatheredHeld) + _pendingBytes >= _memory.WorthWriting)
        {
            await EndShortAsync(cancellationToken).ConfigureAwait(false);
            await FlushChunksAsync().ConfigureAwait(false);
            if (_memory.Raise(bytes) > 0)
            {
                return bytes;
            }
        }

        if (await _memory.Room.StockAsync(bytes, cancellationToken).ConfigureAwait(false))
        {
            return bytes;
        }

        // Nobody has anything left to give: the counts of its columns go rather than the budget, those that hold the most first. No
        // question needs them to answer.
        while (_indexes?.LetCountsGo() == true)
        {
            if (_memory.Raise(bytes) > 0)
            {
                return bytes;
            }
        }

        return 0;
    }

    /// <summary>The chunks encoded that the file's pipe holds, counted for the writer, go to the file: the file is the same.</summary>
    private ValueTask FlushChunksAsync() =>
        _filePipe is { UnflushedBytes: > 0 } ? FlushSinkAsync(CancellationToken.None) : ValueTask.CompletedTask;

    /// <summary>Ends the writer's group of rows for want of memory: what its columns gather, and what waits for its chunk, is written.</summary>
    private async ValueTask EndShortAsync(CancellationToken cancellationToken)
    {
        _ = await EndRowsAsync(cancellationToken).ConfigureAwait(false);
        GroupsCutShort++;
    }

    /// <summary>The groups of rows the writer ended for want of memory, whose chunks are shorter than asked.</summary>
    internal int GroupsCutShort { get; private set; }
}
