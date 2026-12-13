using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace Vorticity.Execution;

/// <summary>
/// The threads a session computes on beside its callers' own, shared by everything of the session: at most
/// <see cref="Lanes"/> of them at once, the session's <see cref="VortexSessionOptions.MaxDegreeOfParallelism"/>, however
/// many writes, scans and jobs there are.
/// </summary>
/// <remarks>
/// <para>
/// Work holds a lane while it computes, so that the degree is cores at work rather than threads asked for: the loops of an
/// owner's crew (<see cref="LaneCrew"/>), the helpers of a piece of work (<see cref="Execution.Lanes"/>), a scan's splits
/// decoded ahead of its consumer, a job's own flow, each runs only on a lane <see cref="TryEnter"/> grants, and a piece of a
/// thread that holds one runs on it. What holds a lane never waits for another, which a holder that waits for the waiter
/// would never give back: it takes one that is free now, or does the work on its own. Only what holds none, a job about
/// to start, waits for one (<see cref="EnterAsync"/>), and the loops give theirs to it at their claim's end.
/// </para>
/// <para>
/// A lane is a count, not a thread: whichever thread holds it computes on it, a thread of the pool, or a caller's. A lane
/// given back goes to the work that waits for one first, else calls the crew that wanted one first, whose work waits in
/// its queue (<see cref="Want"/>). The time the lanes were held says how much of the degree the session used, and the most
/// held at once that the degree held.
/// </para>
/// </remarks>
internal sealed class LaneBudget
{
    private readonly SemaphoreSlim _free;
    private readonly Lock _wantGate = new Lock();
    private LaneCrew? _firstWanting;
    private LaneCrew? _lastWanting;
    private int _wanting;
    private long _held;
    private int _peak;
    private int _waiting;
    private long _woken;
    private long _entriesRun;
    private long _yields;

    /// <param name="lanes">The lanes, at least one.</param>
    internal LaneBudget(int lanes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(lanes);
        Lanes = lanes;
        _free = new SemaphoreSlim(lanes, lanes);
    }

    /// <summary>
    /// The lanes of work that has no session, a writer made without one: as many as the processor has, so that such work
    /// spread over its own degree never runs on more threads than there are cores.
    /// </summary>
    internal static LaneBudget Process { get; } = new LaneBudget(Environment.ProcessorCount);

    /// <summary>The lanes there are.</summary>
    internal int Lanes { get; }

    /// <summary>The loops of the crews woken since the budget was made: each a trip through the pool.</summary>
    internal long HelpersWoken => Interlocked.Read(ref _woken);

    /// <summary>The claims the crews' loops ran, a claim of a piece counted as one.</summary>
    internal long EntriesRun => Interlocked.Read(ref _entriesRun);

    /// <summary>The loops that gave their lane to work waiting for one, at a claim's end.</summary>
    internal long Yields => Interlocked.Read(ref _yields);

    /// <summary>The time the lanes were held, every lane's added up, in <see cref="Stopwatch"/> ticks: the degree the session used.</summary>
    internal long HeldTicks => Interlocked.Read(ref _held);

    /// <summary>The lanes held now.</summary>
    internal int Held => Lanes - _free.CurrentCount;

    /// <summary>The most lanes held at once since the budget was made, or since <see cref="ResetPeak"/>, which never passes <see cref="Lanes"/>.</summary>
    internal int PeakHeld => Volatile.Read(ref _peak);

    /// <summary>The works that hold no lane and wait for one (<see cref="EnterAsync"/>): the crews' loops give theirs at a claim's end.</summary>
    internal int Waiting => Volatile.Read(ref _waiting);

    /// <summary>
    /// Waits for a lane, and returns when it was taken, for <see cref="Exit"/>: completed at once, with no async state, when
    /// one is free. Only for what holds no lane.
    /// </summary>
    internal ValueTask<long> EnterAsync(CancellationToken cancellationToken) =>
        TryEnter(out long entered) ? new ValueTask<long>(entered) : WaitAsync(cancellationToken);

    private async ValueTask<long> WaitAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _waiting);
        try
        {
            await _free.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref _waiting);
        }

        NotePeak();
        return Stopwatch.GetTimestamp();
    }

    /// <summary>Takes a lane if one is free, and says when, for <see cref="Exit"/>.</summary>
    internal bool TryEnter(out long entered)
    {
        if (TakeFree())
        {
            NotePeak();
            entered = Stopwatch.GetTimestamp();
            return true;
        }

        entered = 0;
        return false;
    }

    /// <summary>
    /// Gives back the lane taken at <paramref name="entered"/>: to the work that waits for one first, else to a crew whose work
    /// waits for one.
    /// </summary>
    /// <remarks>
    /// A crew is called only while the lane is free: one the semaphore gave to a waiter, or another took meanwhile, would
    /// call the first crew for nothing, which would find no lane and ask again behind the others. The lane taken meanwhile
    /// calls it as it is given back.
    /// </remarks>
    internal void Exit(long entered)
    {
        Interlocked.Add(ref _held, Stopwatch.GetTimestamp() - entered);
        _free.Release();
        if (Volatile.Read(ref _wanting) > 0 && _free.CurrentCount > 0)
        {
            CallWanting();
        }
    }

    /// <summary>
    /// Puts <paramref name="crew"/>, whose work waits while no lane is free, among those the next lanes given back call, once:
    /// the oldest first.
    /// </summary>
    internal void Want(LaneCrew crew)
    {
        lock (_wantGate)
        {
            if (crew.Wanting)
            {
                return;
            }

            crew.Wanting = true;
            crew.NextWanting = null;
            if (_lastWanting is { } last)
            {
                last.NextWanting = crew;
            }
            else
            {
                _firstWanting = crew;
            }

            _lastWanting = crew;
            _wanting++;
        }
    }

    /// <summary>Takes <paramref name="crew"/>, which ended, off those that want a lane.</summary>
    internal void Unwant(LaneCrew crew)
    {
        lock (_wantGate)
        {
            if (!crew.Wanting)
            {
                return;
            }

            LaneCrew? before = null;
            for (LaneCrew? at = _firstWanting; at is not null; before = at, at = at.NextWanting)
            {
                if (ReferenceEquals(at, crew))
                {
                    if (before is null)
                    {
                        _firstWanting = at.NextWanting;
                    }
                    else
                    {
                        before.NextWanting = at.NextWanting;
                    }

                    if (ReferenceEquals(_lastWanting, at))
                    {
                        _lastWanting = before;
                    }

                    break;
                }
            }

            crew.Wanting = false;
            crew.NextWanting = null;
            _wanting--;
        }
    }

    /// <summary>A loop of a crew woken, for <see cref="HelpersWoken"/>.</summary>
    internal void NoteWoken() => Interlocked.Increment(ref _woken);

    /// <summary>A claim a crew's loop ran, for <see cref="EntriesRun"/>.</summary>
    internal void NoteEntryRun() => Interlocked.Increment(ref _entriesRun);

    /// <summary>A loop gave its lane to a waiter at a claim's end, for <see cref="Yields"/>.</summary>
    internal void NoteYield() => Interlocked.Increment(ref _yields);

    /// <summary>
    /// Calls the crew that wanted a lane first, which wakes a loop on the lane given back, or wants it again; past those that
    /// have nothing queued now, their owners having taken their work back, while the lane is still free.
    /// </summary>
    private void CallWanting()
    {
        while (true)
        {
            LaneCrew? crew;
            lock (_wantGate)
            {
                crew = _firstWanting;
                if (crew is null)
                {
                    return;
                }

                _firstWanting = crew.NextWanting;
                if (_firstWanting is null)
                {
                    _lastWanting = null;
                }

                crew.Wanting = false;
                crew.NextWanting = null;
                _wanting--;
            }

            if (crew.LaneFreed() || _free.CurrentCount == 0)
            {
                return;
            }
        }
    }

    /// <summary>Takes a lane free now, without waiting: false when none is.</summary>
    private bool TakeFree() => _free.Wait(0, CancellationToken.None);

    /// <summary>Starts <see cref="PeakHeld"/> again from the lanes held now, for a measure of one work: a bench's job.</summary>
    internal void ResetPeak() => Volatile.Write(ref _peak, Held);

    /// <summary>Raises the peak to the lanes held now: once a lane taken, a compare and swap that rarely loops.</summary>
    private void NotePeak()
    {
        int held = Held;
        int peak;
        while (held > (peak = Volatile.Read(ref _peak)) && Interlocked.CompareExchange(ref _peak, held, peak) != peak)
        {
        }
    }
}
