using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Vorticity.Execution;

/// <summary>
/// The threads a session computes on, shared by everything of the session, its callers' questions included: at most
/// <see cref="Lanes"/> of them at once, the session's <see cref="VortexSessionOptions.MaxDegreeOfParallelism"/>, however
/// many writes, scans and jobs there are, but for a flow back from a wait (<see cref="Retake"/>).
/// </summary>
/// <remarks>
/// <para>
/// Work holds a lane while it computes, so that the degree is cores at work rather than threads asked for: the loops of an
/// owner's crew (<see cref="LaneCrew"/>), the helpers of a piece of work (<see cref="Execution.Lanes"/>), a scan's splits
/// decoded ahead of its consumer, a job's own flow, each runs only on a lane <see cref="TryEnter"/> grants, and a piece of a
/// thread that holds one runs on it. What holds a lane never waits for another, which a holder that waits for the waiter
/// would never give back: it takes one that is free now, or does the work on its own. Only what holds none, a job about
/// to start, a caller's step, waits for one (<see cref="EnterAsync"/>), and the loops give theirs to it at their claim's end.
/// </para>
/// <para>
/// A lane is a count, not a thread: whichever thread holds it computes on it, a thread of the pool, or a caller's. A lane
/// given back goes to the work that waits for one first, else calls the crew that wanted one first, whose work waits in
/// its queue (<see cref="Want"/>). The most lanes held at once says what the degree held; the time they were held, how
/// much of it the session used, when it is asked for (<see cref="TimesHolds"/>).
/// </para>
/// <para>
/// The count is taken and given back by a compare and swap, without a lock, and the lock of the waiters is taken only when
/// one waits. A semaphore took its own lock at every take and every give: 32 threads taking a lane between stretches of
/// 45 µs of work spent 0.67 µs a take and give, against 0.16 by a compare and swap. The counts every claim writes lie on
/// lines of their own, apart from the one every take writes and from those every give reads.
/// </para>
/// </remarks>
internal sealed class LaneBudget
{
    // The waiters, oldest first, and what changes them: a lane given back while one waits goes to the oldest.
    private readonly Lock _waitGate = new Lock();
    private Waiter? _firstWaiter;
    private Waiter? _lastWaiter;

    private readonly Lock _wantGate = new Lock();
    private LaneCrew? _firstWanting;
    private LaneCrew? _lastWanting;

    private HeldLine _taken;
    private ReadLine _read;
    private CountLine _counts;

    /// <param name="lanes">The lanes, at least one.</param>
    internal LaneBudget(int lanes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(lanes);
        _read.Lanes = lanes;
    }

    /// <summary>
    /// The process's lanes, one a core it may run on, its container's limit included: those every session shares that is given
    /// no degree of its own, and work that has no session. The one place that reads how many cores there are to compute on. Set
    /// by the benches alone, before any session is made: they compare one lane with one lane.
    /// </summary>
    internal static LaneBudget Process { get; set; } = new LaneBudget(Environment.ProcessorCount);

    /// <summary>The lanes there are, which <see cref="Resize"/> changes.</summary>
    internal int Lanes => Volatile.Read(ref _read.Lanes);

    /// <summary>
    /// Makes the lanes <paramref name="lanes"/> from now on, whatever is held: more go to the works that wait for one at
    /// once; fewer, and those held past them are given back as their flows wait, end or stand aside
    /// (<see cref="HeldLane.MustStandAside"/>), none taken anew until then.
    /// </summary>
    internal void Resize(int lanes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(lanes);

        // A full fence before the waiters are read: one that queues reads the lanes after it counted itself.
        Interlocked.Exchange(ref _read.Lanes, lanes);
        if (Volatile.Read(ref _read.Waiting) > 0)
        {
            WakeWaiters();
        }

        for (int free = lanes - Held; free > 0 && Volatile.Read(ref _read.Wanting) > 0; free--)
        {
            CallWanting();
        }
    }

    /// <summary>The degree of a piece of work whose options ask for <paramref name="asked"/>, where 0 takes the lanes there are.</summary>
    internal int DegreeOf(int asked) => asked > 0 ? asked : Lanes;

    /// <summary>
    /// Whether the time the lanes are held is counted (<see cref="HeldTicks"/>), and the lanes taken
    /// (<see cref="Taken"/>): two reads of the clock a lane, 33 of the 47 ns a take and a give cost alone, for a bench that
    /// asks how much of the degree its work used and how often it took a lane.
    /// </summary>
    internal bool TimesHolds
    {
        get => Volatile.Read(ref _read.TimesHolds);
        set => Volatile.Write(ref _read.TimesHolds, value);
    }

    /// <summary>The lanes taken while <see cref="TimesHolds"/>, by a take, a wait or a hand-over.</summary>
    internal long Taken => Atomic.Read(ref _counts.Taken);

    /// <summary>The loops of the crews woken since the budget was made: each a trip through the pool.</summary>
    internal long HelpersWoken => Atomic.Read(ref _counts.Woken);

    /// <summary>The claims the crews' loops ran, a claim of a piece counted as one.</summary>
    internal long EntriesRun => Atomic.Read(ref _counts.EntriesRun);

    /// <summary>The loops that gave their lane to work waiting for one, at a claim's end.</summary>
    internal long Yields => Atomic.Read(ref _counts.Yields);

    /// <summary>
    /// The time the lanes were held while <see cref="TimesHolds"/>, every lane's added up, in <see cref="Stopwatch"/> ticks:
    /// the degree the session used.
    /// </summary>
    internal long HeldTicks => Atomic.Read(ref _counts.HeldTicks);

    /// <summary>The lanes held now.</summary>
    internal int Held => Volatile.Read(ref _taken.Held);

    /// <summary>
    /// The most lanes held at once since the budget was made, or since <see cref="ResetPeak"/>: <see cref="Lanes"/> at most, but
    /// for those taken again after a wait (<see cref="Retake"/>).
    /// </summary>
    internal int PeakHeld => Volatile.Read(ref _read.Peak);

    /// <summary>Whether a lane is free that no work waits for, nor comes back to from the disk or from its turn for memory (<see cref="Returns"/>).</summary>
    internal bool HasFree => Waiting == 0 && Held + Volatile.Read(ref _counts.Returning) < Lanes;

    /// <summary>
    /// A flow is about to give its lane back for a wait it goes on at once after, the disk's or memory's: until it did
    /// (<see cref="Returned"/>), the lane is no other work's to begin one more flow on.
    /// </summary>
    /// <remarks>
    /// Taken for free, the lanes of four questions that read their groups back from the scratch had each question begin its
    /// four flows on four cores, a table each: under 4 MiB in all, they wrote four times as many runs, read them back in
    /// twelve times as many reads, and took 25 times as long.
    /// </remarks>
    internal void Returns() => Interlocked.Increment(ref _counts.Returning);

    /// <summary>The flow of a <see cref="Returns"/> has its lane again, or ended.</summary>
    internal void Returned() => Interlocked.Decrement(ref _counts.Returning);

    /// <summary>The works that hold no lane and wait for one (<see cref="EnterAsync"/>): the crews' loops give theirs at a claim's end.</summary>
    internal int Waiting => Volatile.Read(ref _read.Waiting);

    /// <summary>
    /// Waits for a lane, and returns when it was taken, for <see cref="Exit"/>: completed at once, with no async state, when
    /// one is free. Only for what holds no lane.
    /// </summary>
    internal ValueTask<long> EnterAsync(CancellationToken cancellationToken) =>
        TryEnter(out long entered) ? new ValueTask<long>(entered) : WaitAsync(cancellationToken);

    private ValueTask<long> WaitAsync(CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<long>(cancellationToken);
        }

        Waiter waiter;
        lock (_waitGate)
        {
            // Counted before the lanes are read again, under the lock the giver of a lane takes when it reads the count:
            // either this read finds the lane given back, or the giver finds this waiter.
            Interlocked.Increment(ref _read.Waiting);
            if (TakeFree())
            {
                Interlocked.Decrement(ref _read.Waiting);
                return new ValueTask<long>(Entered());
            }

            waiter = new Waiter(this);
            if (_lastWaiter is { } last)
            {
                last.Next = waiter;
                waiter.Previous = last;
            }
            else
            {
                _firstWaiter = waiter;
            }

            _lastWaiter = waiter;
        }

        if (cancellationToken.CanBeCanceled)
        {
            waiter.Watch(cancellationToken);
        }

        return new ValueTask<long>(waiter.Task);
    }

    /// <summary>Takes a lane if one is free, and says when, for <see cref="Exit"/>: 0 unless <see cref="TimesHolds"/>.</summary>
    internal bool TryEnter(out long entered)
    {
        // A lane given back while work waits is that work's: none is taken past it.
        if (Volatile.Read(ref _read.Waiting) == 0 && TakeFree())
        {
            entered = Entered();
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
    /// A crew is called only while the lane is free: one a waiter took, or another took meanwhile, would call the first crew
    /// for nothing, which would find no lane and ask again behind the others. The lane taken meanwhile calls it as it is
    /// given back.
    /// </remarks>
    internal void Exit(long entered)
    {
        if (entered != 0)
        {
            Atomic.Add(ref _counts.HeldTicks, Stopwatch.GetTimestamp() - entered);
        }

        // Handed over held to the work that waits first, if one does, unless a flow back from a wait took one past the count
        // (Retake), which this one makes up for.
        if (Volatile.Read(ref _read.Waiting) > 0 && !Crowded && HandOver())
        {
            return;
        }

        Interlocked.Decrement(ref _taken.Held);

        // A waiter counted as the lane went: it read the lanes before they were one fewer, and the lane is its to take.
        if (Volatile.Read(ref _read.Waiting) > 0)
        {
            WakeWaiters();
        }

        if (Volatile.Read(ref _read.Wanting) > 0 && Held < Lanes)
        {
            CallWanting();
        }
    }

    /// <summary>
    /// Takes a lane whether one is free or not, for a flow that gave its own back for a wait inside its work and goes on:
    /// it may hold a gate or a table another work waits for, so it never waits here itself. The lanes held may pass
    /// <see cref="Lanes"/> then, until a flow comes to a point where it holds nothing of the kind and stands aside
    /// (<see cref="HeldLane.StandAsideAsync"/>).
    /// </summary>
    /// <remarks>
    /// Had it waited its turn, one lane was enough to stop two questions for good: a flow back from a read of the scratch, a
    /// merge's gate in hand, waited for the lane held by the one that waited for that gate.
    /// </remarks>
    internal long Retake()
    {
        NotePeak(Interlocked.Increment(ref _taken.Held));
        return Entered();
    }

    /// <summary>Whether more lanes are held than there are, by flows back from a wait (<see cref="Retake"/>).</summary>
    internal bool Crowded => Held > Lanes;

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
            Volatile.Write(ref _read.Wanting, _read.Wanting + 1);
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
            Volatile.Write(ref _read.Wanting, _read.Wanting - 1);
        }
    }

    /// <summary>A loop of a crew woken, for <see cref="HelpersWoken"/>.</summary>
    internal void NoteWoken() => Atomic.Increment(ref _counts.Woken);

    /// <summary>A claim a crew's loop ran, for <see cref="EntriesRun"/>.</summary>
    internal void NoteEntryRun() => Atomic.Increment(ref _counts.EntriesRun);

    /// <summary>A loop gave its lane to a waiter at a claim's end, for <see cref="Yields"/>.</summary>
    internal void NoteYield() => Atomic.Increment(ref _counts.Yields);

    /// <summary>Starts <see cref="PeakHeld"/> again from the lanes held now, for a measure of one work: a bench's job.</summary>
    internal void ResetPeak() => Volatile.Write(ref _read.Peak, Held);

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
                Volatile.Write(ref _read.Wanting, _read.Wanting - 1);
            }

            if (crew.LaneFreed() || Held >= Lanes)
            {
                return;
            }
        }
    }

    /// <summary>Takes a lane free now, whoever waits: false when none is.</summary>
    private bool TakeFree()
    {
        int held = Volatile.Read(ref _taken.Held);
        while (held < Lanes)
        {
            int seen = Interlocked.CompareExchange(ref _taken.Held, held + 1, held);
            if (seen == held)
            {
                NotePeak(held + 1);
                return true;
            }

            held = seen;
        }

        return false;
    }

    /// <summary>Under the waiters' lock or not: the lane held now handed to the oldest waiter, which takes it held. False when none waits.</summary>
    private bool HandOver()
    {
        Waiter? waiter;
        lock (_waitGate)
        {
            waiter = Dequeue();
        }

        waiter?.Take(Entered());
        return waiter is not null;
    }

    /// <summary>The lanes free now handed to the oldest waiters, one each.</summary>
    private void WakeWaiters()
    {
        while (true)
        {
            Waiter? waiter;
            lock (_waitGate)
            {
                if (_firstWaiter is null || !TakeFree())
                {
                    return;
                }

                waiter = Dequeue();
            }

            waiter!.Take(Entered());
        }
    }

    /// <summary>Under the waiters' lock: the oldest waiter, taken off the queue and the count, or null.</summary>
    private Waiter? Dequeue()
    {
        Waiter? waiter = _firstWaiter;
        if (waiter is not null)
        {
            Unlink(waiter);
        }

        return waiter;
    }

    /// <summary>Under the waiters' lock: <paramref name="waiter"/> off the queue and the count.</summary>
    private void Unlink(Waiter waiter)
    {
        if (waiter.Previous is { } previous)
        {
            previous.Next = waiter.Next;
        }
        else
        {
            _firstWaiter = waiter.Next;
        }

        if (waiter.Next is { } next)
        {
            next.Previous = waiter.Previous;
        }
        else
        {
            _lastWaiter = waiter.Previous;
        }

        waiter.Previous = null;
        waiter.Next = null;
        waiter.Queued = false;
        Interlocked.Decrement(ref _read.Waiting);
    }

    /// <summary>When a lane taken now was taken, for <see cref="Exit"/>, and the take counted: 0 and nothing counted unless <see cref="TimesHolds"/>.</summary>
    private long Entered()
    {
        if (!Volatile.Read(ref _read.TimesHolds))
        {
            return 0;
        }

        Atomic.Increment(ref _counts.Taken);
        return Stopwatch.GetTimestamp();
    }

    /// <summary>Raises the peak to <paramref name="held"/>: once a lane taken, a compare and swap that rarely loops.</summary>
    private void NotePeak(int held)
    {
        int peak;
        while (held > (peak = Volatile.Read(ref _read.Peak)) && Interlocked.CompareExchange(ref _read.Peak, held, peak) != peak)
        {
        }
    }

    /// <summary>A work that waits for a lane: completed with the lane held, or canceled while it still waits.</summary>
    private sealed class Waiter(LaneBudget lanes) : TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously)
    {
        private CancellationTokenRegistration _cancel;

        internal Waiter? Previous;
        internal Waiter? Next;
        internal bool Queued = true;

        /// <summary>Cancels the wait when <paramref name="cancellationToken"/> is, if no lane came first.</summary>
        internal void Watch(CancellationToken cancellationToken) =>
            _cancel = cancellationToken.UnsafeRegister(static (state, token) => ((Waiter)state!).Cancel(token), this);

        /// <summary>The lane, held, taken at <paramref name="entered"/>.</summary>
        internal void Take(long entered)
        {
            _cancel.Dispose();
            TrySetResult(entered);
        }

        private void Cancel(CancellationToken cancellationToken)
        {
            lock (lanes._waitGate)
            {
                if (!Queued)
                {
                    return;
                }

                lanes.Unlink(this);
            }

            TrySetCanceled(cancellationToken);
        }
    }

    /// <summary>The count of lanes held, which every take and every give writes, on a line of its own.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 128)]
    private struct HeldLine
    {
        [FieldOffset(64)]
        internal int Held;
    }

    /// <summary>What every take or give reads and rarely writes, on a line of its own.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 128)]
    private struct ReadLine
    {
        [FieldOffset(64)]
        internal int Waiting;

        [FieldOffset(68)]
        internal int Wanting;

        [FieldOffset(72)]
        internal int Peak;

        [FieldOffset(76)]
        internal int Lanes;

        [FieldOffset(80)]
        internal bool TimesHolds;
    }

    /// <summary>The counts the crews' loops write at each claim, and the time held, on a line of their own.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 128)]
    private struct CountLine
    {
        [FieldOffset(64)]
        internal long Woken;

        [FieldOffset(72)]
        internal long EntriesRun;

        [FieldOffset(80)]
        internal long Yields;

        [FieldOffset(88)]
        internal long HeldTicks;

        [FieldOffset(96)]
        internal long Taken;

        [FieldOffset(104)]
        internal int Returning;
    }
}
