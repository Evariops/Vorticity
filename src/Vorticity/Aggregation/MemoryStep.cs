using System;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Execution;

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

    // The lane of the flow that drives the piece, given back while it waits: held then, it kept from computing the very work
    // the piece waited for.
    private readonly HeldLane? _lane = HeldLane.Current;

    // Reserved in the question's memory, and drawn by no block yet.
    private long _ahead;

    // The room the piece goes on by, of which it holds nothing.
    private long _seen;

    private int _waiting;
    private bool _ended;

    // Nothing else goes on that would make the room the piece asked for, which the process could not hold ahead: its blocks
    // come as the first of the line's, until what it holds ahead is given back.
    private bool _alone;

    internal MemoryStep(QueryMemory memory)
    {
        _memory = memory;
        memory.StepBegan();
    }

    /// <summary>When its question began (<see cref="QueryMemory.Began"/>).</summary>
    internal long Began => _memory.Began;

    /// <summary>The bytes reserved ahead that no block drew yet.</summary>
    internal long Ahead => _ahead;

    /// <summary>
    /// Reserves <paramref name="bytes"/> for a block about to be taken, from what the piece holds ahead first, then as
    /// <see cref="QueryMemory.TryGrowNeeded"/>; false, and nothing reserved, when the budget does not grant the rest.
    /// </summary>
    /// <param name="bytes">The bytes to reserve.</param>
    /// <param name="needed">Whether the block cannot do without them; false for what it would only reserve ahead (<see cref="QueryMemory.TryGrow"/>).</param>
    internal bool TryGrow(long bytes, bool needed = true)
    {
        long rest = bytes - Math.Min(_ahead, bytes);
        if (rest > 0 && !(needed ? _memory.TryGrowNeeded(rest) || (_alone && _memory.TryForce(rest, first: true)) : _memory.TryGrow(rest)))
        {
            return false;
        }

        _ahead -= bytes - rest;
        return true;
    }

    /// <summary>
    /// Takes back <paramref name="bytes"/> of a block the piece replaced or let go. One that was refused before keeps them
    /// ahead for its next blocks: given back to the budget, which others held whole, they were gone, and a table that
    /// doubles its arrays went one block further each time it started again. A part was read from its scratch 160 times.
    /// </summary>
    internal void GiveBack(long bytes)
    {
        if (Asked > 0 && !_ended)
        {
            _ahead += bytes;
        }
        else
        {
            _memory.Shrink(bytes);
        }
    }

    /// <summary>
    /// Whether the piece holds <paramref name="bytes"/> ahead, reserving now what it lacks of them while the room is there and
    /// no other work waits for it; false, and nothing more reserved, when it is to wait for them (<see cref="HoldAsync"/>).
    /// </summary>
    internal bool Holds(long bytes)
    {
        long more = bytes - _ahead;
        if (more <= 0)
        {
            return true;
        }

        if (!_memory.LineIsEmpty || !_memory.TryGrowInRoom(more))
        {
            return false;
        }

        _ahead += more;
        return true;
    }

    /// <summary>
    /// Whether nothing waits for memory, and there is room for <paramref name="bytes"/> that no other work goes on by: the piece
    /// goes on by it, holding nothing ahead, until <see cref="GiveBackAhead"/>.
    /// </summary>
    internal bool Sees(long bytes)
    {
        if (!_memory.TrySee(bytes))
        {
            return false;
        }

        _seen += bytes;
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
    /// process cannot hold them, were the others' memory given back, no other work going on that would give some back.
    /// </summary>
    /// <param name="bytes">The bytes to hold.</param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <param name="writes">Whether the piece is what writes the rows its question can write to the scratch (<see cref="QueryMemory.GivesWay"/>), which are not written once more for it.</param>
    internal async ValueTask<bool> HoldAsync(long bytes, CancellationToken cancellationToken, bool writes = false)
    {
        if (Holds(bytes))
        {
            return true;
        }

        while (!await RoomAsync(bytes, cancellationToken, writes).ConfigureAwait(false))
        {
            long more = bytes - _ahead;
            if (_memory.TryForce(more, first: true))
            {
                _ahead += more;
                break;
            }

            if (_memory.NoneElseGoesOn(more))
            {
                if (_memory.TryPass(more))
                {
                    _ahead += more;
                    break;
                }

                if (!_alone)
                {
                    _alone = true;
                    _memory.First(1);
                }

                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// As <see cref="HoldAsync"/>, but false, and nothing more reserved, once nothing else goes on that would make the room:
    /// the piece may then be made smaller, or go past the ceiling. What its question can write aside
    /// (<see cref="QueryMemory.GivesWay"/>) goes first.
    /// </summary>
    /// <param name="bytes">The bytes to hold.</param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <param name="writes">As for <see cref="HoldAsync"/>.</param>
    /// <param name="gives">
    /// The bytes the piece holds that it gives back when told no, then asks again: false comes then for the first of the line
    /// too, another question's, which needs that memory (<see cref="ToldToGive"/>).
    /// </param>
    internal async ValueTask<bool> RoomAsync(long bytes, CancellationToken cancellationToken, bool writes = false, long gives = 0)
    {
        long more = bytes - _ahead;
        if (more <= 0)
        {
            return true;
        }

        bool held = _memory.LineIsEmpty && _memory.TryGrowInRoom(more);
        Func<CancellationToken, ValueTask>? givesWay = writes ? null : _memory.GivesWay;
        while (!held)
        {
            ToldToGive = false;
            held = await _memory.TurnAsync(more, this, givesWay is null ? gives : Math.Max(gives, _memory.Held), cancellationToken).ConfigureAwait(false);
            if (held || givesWay is null)
            {
                break;
            }

            // Behind the pieces that write, which may wait in the line themselves.
            Task given = givesWay(cancellationToken).AsTask();
            using (Behind(given))
            {
                await given.ConfigureAwait(false);
            }

            givesWay = null;
        }

        if (held)
        {
            _ahead += more;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Holds <paramref name="each"/> bytes ahead for each of <paramref name="most"/> runs merged at once, or for half as many,
    /// and half again, once nothing else goes on that would make their room: a merge of fewer runs writes their rows once
    /// more, where the cursors of sixteen took a mebibyte and a half past a budget that others filled. Two go past it in turn.
    /// </summary>
    /// <returns>The runs a merge may read at once.</returns>
    internal async ValueTask<int> HoldRunsAsync(int most, long each, CancellationToken cancellationToken)
    {
        int runs = most;
        while (runs > 2 && !await RoomAsync(runs * each, cancellationToken).ConfigureAwait(false))
        {
            runs = Math.Max(2, runs / 2);
        }

        if (runs <= 2)
        {
            _ = await HoldAsync(runs * each, cancellationToken).ConfigureAwait(false);
        }

        return runs;
    }

    /// <summary>Whether the last wait ended for the piece to give back what it holds, which an older question waits for.</summary>
    internal bool ToldToGive { get; private set; }

    /// <summary>The piece's wait ends for it to give back what it holds: it goes on again.</summary>
    internal void TellToGive()
    {
        ToldToGive = true;
        _giving = true;
        _memory.Budget.Giving(1);
        Resume();
    }

    // Told to give back what it holds, until it waits again or ends: the first of a line tells no other meanwhile.
    private bool _giving;

    private void Gave()
    {
        if (_giving)
        {
            _giving = false;
            _memory.Budget.Giving(-1);
        }
    }

    /// <summary><paramref name="bytes"/> of what the piece holds ahead are another account's of its question from now on, which gives them back.</summary>
    internal void HandOver(long bytes) => _ahead -= bytes;

    /// <summary>What the piece holds ahead stays the question's when it ends: a lane's working memory, which the pass gives back.</summary>
    internal void Keep() => _ahead = 0;

    /// <summary>The piece waits in its budget's line: out of the work that goes on.</summary>
    internal void Park()
    {
        Gave();
        if (Interlocked.Exchange(ref _waiting, 1) == 0)
        {
            _memory.StepWaits(1);
            _lane?.Leave();
        }
    }

    /// <summary>The piece goes on, its turn come or its wait cancelled: called by both, counted once.</summary>
    internal void Resume()
    {
        if (Interlocked.Exchange(ref _waiting, 0) == 1)
        {
            _memory.StepWaits(-1);
            _lane?.Retake();
        }
    }

    /// <summary>
    /// The piece out of the work that goes on, until disposed, while it waits for <paramref name="other"/>, another piece of its
    /// question's work that ends or gives back memory: the other may be in the budget's line itself.
    /// </summary>
    internal Waiting Behind(Task other)
    {
        if (!other.IsCompleted)
        {
            Park();
        }

        return new Waiting(this);
    }

    /// <summary><see cref="Behind(Task)"/> for <paramref name="step"/>, nothing for no step.</summary>
    internal static Waiting Behind(MemoryStep? step, Task other) => step?.Behind(other) ?? default;

    /// <summary>A wait behind another piece of work (<see cref="Behind(Task)"/>), ended once disposed.</summary>
    internal readonly struct Waiting : IDisposable
    {
        private readonly MemoryStep? _step;

        internal Waiting(MemoryStep step) => _step = step;

        public void Dispose() => _step?.Resume();
    }

    /// <summary>Whether the flow that drives the piece is to give its lane to others now (<see cref="HeldLane.MustStandAside"/>).</summary>
    internal bool MustStandAside => _lane is { MustStandAside: true };

    /// <summary>
    /// Where <see cref="MustStandAside"/>, and the piece holds nothing another waits for, between two batches: its flow's lane
    /// given to the works that wait for one, and the piece out of the work that goes on until it has one again.
    /// </summary>
    internal async ValueTask StandAsideAsync(CancellationToken cancellationToken)
    {
        Task aside = _lane!.StandAsideAsync(cancellationToken).AsTask();
        using (Behind(aside))
        {
            await aside.ConfigureAwait(false);
        }
    }

    /// <summary>What the piece holds ahead, which its blocks did not draw, given back, and the room it went on by left to others.</summary>
    internal void GiveBackAhead()
    {
        if (_seen > 0)
        {
            _memory.Unsee(_seen);
            _seen = 0;
        }

        long ahead = _ahead;
        _ahead = 0;
        if (_alone)
        {
            _alone = false;
            _memory.First(-1);
        }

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
        Gave();
        GiveBackAhead();
        Resume();
        _memory.StepEnded();
    }
}
