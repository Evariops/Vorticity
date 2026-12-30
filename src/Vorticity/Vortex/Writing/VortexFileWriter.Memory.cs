using System;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Aggregating;
using Vorticity.Buffers;
using Vorticity.Execution;

namespace Vorticity;

public sealed partial class VortexFileWriter
{
    // The memory of a writer on its own, under its session's jobs' budget; null for one that is part of a work, whose memory
    // its work deals (VortexWriteOptions.Room), or whose account is a question's.
    private readonly OwnRoom? _own;

    /// <summary>
    /// What a writer on its own may hold: what the jobs' budget of its session, the process's without one, has room for. It
    /// asks for a block before it takes it (<see cref="HoldRoomAsync"/>), and finds the answers a job gives its writer.
    /// </summary>
    /// <remarks>
    /// Nothing asked, a writer whose caller never flushes held its whole file encoded until it completed it: 78 MiB for a
    /// file of 76 MB, under a budget of 2.
    /// </remarks>
    private sealed class OwnRoom(VortexFileWriter writer, QueryMemoryBudget budget) : Writing.WriteRoom
    {
        // Its place in the line, among the questions and the writers that began before and after it.
        private readonly long _began = QueryMemoryBudget.Begins();

        internal override bool Admits(long bytes) => budget.HasRoom(bytes);

        internal override bool Holds => budget.HasRoom(0);

        /// <inheritdoc cref="QueryMemoryBudget.WorthWriting"/>
        internal long WorthWriting => budget.WorthWriting;

        /// <inheritdoc cref="QueryMemoryBudget.Lacks"/>
        internal bool Lacks(long bytes) => budget.Lacks(bytes);

        /// <summary>The writer works from now on, and gives memory back with nothing from outside; or does no more, with -1.</summary>
        internal void GoesOn(int change) => budget.GoesOn(change);

        /// <summary>The chunks encoded that the file's pipe holds, counted for the writer, go to the file: the file is the same.</summary>
        internal override ValueTask MakeRoomAsync() =>
            writer._filePipe is { UnflushedBytes: > 0 } ? writer.FlushSinkAsync(CancellationToken.None) : ValueTask.CompletedTask;

        /// <summary>
        /// Waits for <paramref name="bytes"/> in the budget's line, the writer holding nothing more it could give back; false,
        /// and nothing reserved, once nothing else goes on that would make the room: the writer goes on past the budget then.
        /// </summary>
        internal async ValueTask<bool> WaitAsync(long bytes, MemoryReserve reserve, CancellationToken cancellationToken)
        {
            using QueryMemory memory = new QueryMemory(budget, _began);
            using MemoryStep step = memory.Step();
            GoesOn(-1);
            try
            {
                if (await budget.TurnAsync(bytes, step, gives: false, cancellationToken).ConfigureAwait(false) is not { } grant)
                {
                    return false;
                }

                reserve.Adopt(grant.TakeOver());
                return true;
            }
            finally
            {
                GoesOn(1);
            }
        }
    }

    /// <summary>
    /// Reserves <paramref name="bytes"/> a writer on its own is about to take, on the flow that drives it, between two blocks.
    /// Without the room, what it holds goes first, by what it costs the file: its blocks in flight land, its chunks encoded
    /// go to the file, then those its columns gather, shorter than they would be. It waits in the budget's line after that,
    /// and goes past the budget once nothing else goes on that would make the room.
    /// </summary>
    /// <returns>What was reserved, for <see cref="MemoryReserve.Close"/> once the block is taken; 0 for none.</returns>
    private ValueTask<long> HoldRoomAsync(long bytes, CancellationToken cancellationToken)
    {
        if (_own is not { } own || bytes <= 0)
        {
            return default;
        }

        return Raise(bytes) is > 0 and long raised ? new ValueTask<long>(raised) : MakeRoomForAsync(own, bytes, cancellationToken);
    }

    private async ValueTask<long> MakeRoomForAsync(OwnRoom own, long bytes, CancellationToken cancellationToken)
    {
        await LandAsync().ConfigureAwait(false);
        await EmissionsEndAsync().ConfigureAwait(false);
        await own.MakeRoomAsync().ConfigureAwait(false);
        if (Raise(bytes) > 0)
        {
            return bytes;
        }

        if (Atomic.Read(ref _gatheredHeld) + _pendingBytes >= own.WorthWriting)
        {
            await EndShortAsync(cancellationToken).ConfigureAwait(false);
            await own.MakeRoomAsync().ConfigureAwait(false);
            if (Raise(bytes) > 0)
            {
                return bytes;
            }
        }

        return await Execution.HeldLane.AwaitAsync(own.WaitAsync(bytes, Account.Reserve!, cancellationToken)).ConfigureAwait(false) ? bytes : 0;
    }

    /// <summary>Ends the writer's group of rows for want of memory: what its columns gather, and what waits for its chunk, is written.</summary>
    private async ValueTask EndShortAsync(CancellationToken cancellationToken)
    {
        _ = await EndRowsAsync(cancellationToken).ConfigureAwait(false);
        GroupsCutShort++;
    }

    /// <summary>The groups of rows a writer on its own ended for want of memory, whose chunks are shorter than asked.</summary>
    internal int GroupsCutShort { get; private set; }
}
