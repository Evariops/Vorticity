using System;
using System.Threading;
using System.Threading.Tasks;

namespace Vorticity.Aggregating;

/// <summary>
/// A piece of a question's work that takes memory as it goes, and that goes on later or starts again when it is refused
/// some: a part read back from the scratch, a lane admitted. What it lacks is what it held when it was refused and the block
/// refused, both read, never what the piece is thought to need: it waits in the budget's line for that much
/// (<see cref="QueryMemoryBudget.TurnAsync"/>), then draws on it first, and so goes a block further each time at least.
/// </summary>
/// <remarks>
/// One flow at a time drives it. While it runs it counts among the work that goes on under its budget, which will give
/// memory back without anything from outside; while it waits it does not. That count, not an amount set aside, is what
/// keeps the questions of a budget from waiting on each other for good: once none goes on, the first of the line does.
/// </remarks>
internal sealed class MemoryStep : IDisposable
{
    private readonly QueryMemory _memory;

    // Reserved in the question's memory, and drawn by no block yet.
    private long _ahead;

    private int _waiting;
    private bool _ended;

    internal MemoryStep(QueryMemory memory)
    {
        _memory = memory;
        memory.StepBegan();
    }

    /// <summary>The bytes reserved ahead that no block drew yet.</summary>
    internal long Ahead => _ahead;

    /// <summary>
    /// Reserves <paramref name="bytes"/> for a block about to be taken, from what the piece holds ahead first, then as
    /// <see cref="QueryMemory.TryGrowNeeded"/>; false, and nothing reserved, when the budget does not grant the rest.
    /// </summary>
    internal bool TryGrow(long bytes)
    {
        long rest = bytes - Math.Min(_ahead, bytes);
        if (rest > 0 && !_memory.TryGrowNeeded(rest))
        {
            return false;
        }

        _ahead -= bytes - rest;
        return true;
    }

    /// <summary>
    /// The piece was refused the <paramref name="refused"/> bytes of a block while its tables held <paramref name="held"/>, all
    /// given back since: what it holds ahead goes back too, and <see cref="Asked"/> is what it starts again with.
    /// </summary>
    internal void Refused(long held, long refused)
    {
        // Past what was asked before, too: blocks given back along the way may leave it holding less than it drew.
        Asked = Math.Max(Asked, held) + refused;
        GiveBackAhead();
    }

    /// <summary>The piece starts again in smaller parts, which hold less than it did: what it held is no measure of them.</summary>
    internal void Smaller() => Asked = 0;

    /// <summary>What the piece starts again with once refused (<see cref="Refused"/>): what it held then and the block refused, both read.</summary>
    internal long Asked { get; private set; }

    /// <summary>
    /// Holds <paramref name="bytes"/> ahead before the piece goes on: at once when the budget has the room and no other work
    /// waits for it, in turn otherwise, and past the ceiling once nothing else goes on that would make it. False when the
    /// process itself cannot hold them, no other question's work going on in it.
    /// </summary>
    internal async ValueTask<bool> HoldAsync(long bytes, CancellationToken cancellationToken)
    {
        while (!await RoomAsync(bytes, cancellationToken).ConfigureAwait(false))
        {
            long more = bytes - _ahead;
            if (_memory.TryForce(more))
            {
                _ahead += more;
                break;
            }

            if (_memory.AloneInProcess)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// As <see cref="HoldAsync"/>, but false, and nothing more reserved, once nothing else goes on that would make the room:
    /// the piece may then be made smaller, or go past the ceiling.
    /// </summary>
    internal async ValueTask<bool> RoomAsync(long bytes, CancellationToken cancellationToken)
    {
        long more = bytes - _ahead;
        if (more <= 0)
        {
            return true;
        }

        if ((_memory.LineIsEmpty && _memory.TryGrow(more)) || await _memory.TurnAsync(more, this, cancellationToken).ConfigureAwait(false))
        {
            _ahead += more;
            return true;
        }

        return false;
    }

    /// <summary>What the piece holds ahead stays the question's when it ends: a lane's working memory, which the pass gives back.</summary>
    internal void Keep() => _ahead = 0;

    /// <summary>The piece waits in its budget's line: out of the work that goes on.</summary>
    internal void Park()
    {
        if (Interlocked.Exchange(ref _waiting, 1) == 0)
        {
            _memory.StepWaits(1);
        }
    }

    /// <summary>The piece goes on, its turn come or its wait cancelled: called by both, counted once.</summary>
    internal void Resume()
    {
        if (Interlocked.Exchange(ref _waiting, 0) == 1)
        {
            _memory.StepWaits(-1);
        }
    }

    private void GiveBackAhead()
    {
        long ahead = _ahead;
        _ahead = 0;
        if (ahead > 0)
        {
            _memory.Shrink(ahead);
        }
    }

    /// <summary>The piece is done, or failed: what it held ahead goes back.</summary>
    public void Dispose()
    {
        if (_ended)
        {
            return;
        }

        _ended = true;
        GiveBackAhead();
        Resume();
        _memory.StepEnded();
    }
}
