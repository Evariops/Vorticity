using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace Vorticity.Execution;

/// <summary>
/// The lane a flow holds for as long as it runs, a compaction job's or a question's, given back while the flow waits for what
/// computes nothing, the store taking what the flow wrote, its turn for memory, and taken again after: a lane held while a
/// request is out does nothing the degree is for, and another work computes on it meanwhile.
/// </summary>
/// <remarks>
/// <para>
/// Only the flow that holds it gives it back and takes it again, in its own order. A job's flow takes it again in its turn
/// (<see cref="WhileAsync{T}(ValueTask{T})"/>), holding none while it waits, which is what a work that holds no lane may do
/// (<see cref="LaneBudget.EnterAsync"/>), and a lane given back goes to the works that wait for one before any work takes a
/// free one: the flow is served by the next lane anyone gives back, a unit's end, a worker's, another flow waiting on its
/// store, even while its slices merged ahead hold theirs waiting for it.
/// </para>
/// <para>
/// A question's flow may hold a gate or a table as it waits, which another flow with a lane waits for: it takes its lane
/// again at once, past the count if it must (<see cref="Leave"/>, <see cref="Retake"/>), and gives the lane up where it holds
/// nothing of the kind, between two batches (<see cref="StandAsideAsync"/>).
/// </para>
/// <para>
/// A question's flow finds its lane by <see cref="Current"/>, which its awaits carry: a piece of its work made far below what
/// took the lane, a part read back from the scratch, gives it back as it waits. What starts beside the flow has a lane of its
/// own, or none, and never its owner's.
/// </para>
/// </remarks>
internal sealed class HeldLane
{
    private static readonly AsyncLocal<HeldLane?> s_current = new AsyncLocal<HeldLane?>();

    /// <summary>
    /// How long a flow computes before it lets the works that wait for a lane go first: a question that groups a billion rows
    /// would keep a count of a millisecond waiting for all of them, where the threads of the machine shared its cores by
    /// slices of a few milliseconds.
    /// </summary>
    private static readonly long s_slice = Stopwatch.Frequency / 100;

    // Out of its work: before a caller's step, between two of them, once the flow ended.
    private const int Out = 0;
    private const int Holds = 1;

    // Within its work, its lane given back for a wait, which the flow, or what ends its wait, takes again once.
    private const int Waits = 2;

    private readonly LaneBudget _lanes;
    private long _entered;
    private long _since;
    private int _state;

    /// <summary>The lane of <paramref name="lanes"/> a flow took at <paramref name="entered"/>.</summary>
    internal HeldLane(LaneBudget lanes, long entered)
    {
        _lanes = lanes;
        Took(entered);
    }

    /// <summary>The lane of <paramref name="lanes"/> a caller's steps take, each as it begins (<see cref="EnterAsync"/>).</summary>
    internal HeldLane(LaneBudget lanes) => _lanes = lanes;

    /// <summary>The lane of the flow this runs on, null for one that has none.</summary>
    internal static HeldLane? Current => s_current.Value;

    /// <summary>
    /// Makes <paramref name="lane"/> the current one for the rest of the async method that calls this, its awaits and what it
    /// starts: only from an async method, whose context does not flow back to its caller.
    /// </summary>
    internal static void MakeCurrent(HeldLane? lane)
    {
        if (!ReferenceEquals(s_current.Value, lane))
        {
            s_current.Value = lane;
        }
    }

    /// <summary>
    /// <paramref name="context"/>, or the caller's without one, with <paramref name="lane"/> current, or none; null where the caller's
    /// context does not flow.
    /// </summary>
    internal static ExecutionContext? Within(ExecutionContext? context, HeldLane? lane)
    {
        if ((context ?? ExecutionContext.Capture()) is not { } under)
        {
            return null;
        }

        if (context is null && ReferenceEquals(Current, lane))
        {
            return under;
        }

        ExecutionContext? within = null;
        ExecutionContext.Run(
            under,
            _ =>
            {
                s_current.Value = lane;
                within = ExecutionContext.Capture();
            },
            null);
        return within;
    }

    /// <summary>Whether the flow this runs on holds a lane of <paramref name="lanes"/>, for good or given back for a wait: what it calls takes no second one.</summary>
    internal static bool Has(LaneBudget lanes) => Current is { } held && ReferenceEquals(held._lanes, lanes) && Volatile.Read(ref held._state) != Out;

    /// <summary>
    /// Runs <paramref name="work"/>, a step a caller awaits, on a lane of <paramref name="lanes"/>: once one is free, held until
    /// the step ends but for its waits; on the flow's own when the caller holds one already.
    /// </summary>
    internal static async ValueTask<T> StepAsync<T>(LaneBudget lanes, Func<ValueTask<T>> work, CancellationToken cancellationToken)
    {
        if (Has(lanes))
        {
            return await work().ConfigureAwait(false);
        }

        HeldLane lane = new HeldLane(lanes, await lanes.EnterAsync(cancellationToken).ConfigureAwait(false));
        MakeCurrent(lane);
        try
        {
            return await work().ConfigureAwait(false);
        }
        finally
        {
            lane.Exit();
        }
    }

    /// <summary>Awaits <paramref name="wait"/> with the current flow's lane given back meanwhile: at once when it is done, or for a flow that has none.</summary>
    internal static ValueTask AwaitAsync(ValueTask wait) => wait.IsCompleted || Current is not { } lane ? wait : lane.AsideForAsync(wait);

    /// <inheritdoc cref="AwaitAsync(ValueTask)"/>
    internal static ValueTask<T> AwaitAsync<T>(ValueTask<T> wait) => wait.IsCompleted || Current is not { } lane ? wait : lane.AsideForAsync(wait);

    /// <summary>
    /// The current flow's lane given back while it awaits <paramref name="other"/>, until disposed; nothing when that is done, or
    /// for a flow that has none.
    /// </summary>
    internal static Wait While(Task other) => new Wait(other.IsCompleted ? null : Current);

    /// <summary><see cref="While(Task)"/>, for a wait that is <paramref name="done"/> or not.</summary>
    internal static Wait While(bool done) => new Wait(done ? null : Current);

    /// <summary>The waits for the store to take what the flow wrote that the lane was given back for (<see cref="WhileAsync{T}(ValueTask{T})"/>), which were not done when the flow came to them.</summary>
    internal int GivenBack { get; private set; }

    /// <summary>Gives the lane back for good, or until the caller's next step: the flow, or its step, ends.</summary>
    internal void Exit()
    {
        if (Interlocked.Exchange(ref _state, Out) == Holds)
        {
            _lanes.Exit(_entered);
        }
    }

    /// <summary>A step of the caller's begins: its lane, free now. False when none is, or work waits for one (<see cref="EnterAsync"/>).</summary>
    internal bool TryEnter()
    {
        if (!_lanes.TryEnter(out long entered))
        {
            return false;
        }

        Took(entered);
        return true;
    }

    /// <summary>A step of the caller's begins: its lane, waited for behind the works that wait for one already.</summary>
    internal async ValueTask EnterAsync(CancellationToken cancellationToken) =>
        Took(await _lanes.EnterAsync(cancellationToken).ConfigureAwait(false));

    /// <summary>The flow is to end what it began, whatever the lanes: on one taken whether it is free or not.</summary>
    internal void EnterNow() => Took(_lanes.Retake());

    /// <summary>The flow begins a wait inside its work: its lane goes back until <see cref="Retake"/>. Nothing when it went already.</summary>
    internal void Leave()
    {
        if (Interlocked.CompareExchange(ref _state, Waits, Holds) == Holds)
        {
            _lanes.Exit(_entered);
        }
    }

    /// <summary>
    /// The wait is over, and the flow goes on, on a lane taken whether one is free or not (<see cref="LaneBudget.Retake"/>).
    /// Nothing when it holds one, or is out of its work: a read begun ahead may end once the step that began it has.
    /// </summary>
    internal void Retake()
    {
        if (Interlocked.CompareExchange(ref _state, Holds, Waits) == Waits)
        {
            _entered = _lanes.Retake();
            _since = Stopwatch.GetTimestamp();
        }
    }

    /// <summary>
    /// Where the flow holds nothing another waits for: whether it is to stand aside, more lanes being held than there are, or
    /// others waiting for one while it had its slice.
    /// </summary>
    internal bool MustStandAside => _lanes.Crowded || (_lanes.Waiting > 0 && Stopwatch.GetTimestamp() - _since >= s_slice);

    /// <summary>
    /// Gives the lane to the works that wait for one, and waits for it behind them: where <see cref="MustStandAside"/>, the flow
    /// holding nothing another waits for.
    /// </summary>
    internal async ValueTask StandAsideAsync(CancellationToken cancellationToken)
    {
        Exit();
        await EnterAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary><see cref="StandAsideAsync"/> for the current flow, where it holds nothing another waits for: at once where it need not (<see cref="MustStandAside"/>), or for a flow that has no lane.</summary>
    internal static ValueTask GiveWayAsync(CancellationToken cancellationToken) =>
        Current is { MustStandAside: true } lane ? lane.StandAsideAsync(cancellationToken) : ValueTask.CompletedTask;

    /// <summary>
    /// Awaits <paramref name="wait"/>: at once when it is done, and otherwise with the lane given back meanwhile and taken
    /// again after, whatever became of the wait.
    /// </summary>
    internal ValueTask<T> WhileAsync<T>(ValueTask<T> wait) => wait.IsCompleted ? wait : GiveBackAsync(wait);

    /// <inheritdoc cref="WhileAsync{T}(ValueTask{T})"/>
    internal ValueTask WhileAsync(ValueTask wait) => wait.IsCompleted ? wait : GiveBackAsync(wait);

    /// <summary>
    /// As <see cref="WhileAsync{T}(ValueTask{T})"/>, for a step of the flow that mostly waits without writing what the flow
    /// made, its inputs' opens or its commit: not counted in <see cref="GivenBack"/>.
    /// </summary>
    internal ValueTask<T> AsideAsync<T>(ValueTask<T> step) => step.IsCompleted ? step : GiveBackAsync(step, counted: false);

    [AsyncMethodBuilder(typeof(KeptAsyncMethodBuilder))]
    private async ValueTask AsideForAsync(ValueTask wait)
    {
        Leave();
        try
        {
            await wait.ConfigureAwait(false);
        }
        finally
        {
            Retake();
        }
    }

    [AsyncMethodBuilder(typeof(KeptAsyncMethodBuilder<>))]
    private async ValueTask<T> AsideForAsync<T>(ValueTask<T> wait)
    {
        Leave();
        try
        {
            return await wait.ConfigureAwait(false);
        }
        finally
        {
            Retake();
        }
    }

    private async ValueTask<T> GiveBackAsync<T>(ValueTask<T> wait, bool counted = true)
    {
        GivenBack += counted ? 1 : 0;
        Exit();
        try
        {
            return await wait.ConfigureAwait(false);
        }
        finally
        {
            await AgainAsync().ConfigureAwait(false);
        }
    }

    private async ValueTask GiveBackAsync(ValueTask wait)
    {
        GivenBack++;
        Exit();
        try
        {
            await wait.ConfigureAwait(false);
        }
        finally
        {
            await AgainAsync().ConfigureAwait(false);
        }
    }

    /// <summary>The lane taken again in its turn, whatever was cancelled meanwhile.</summary>
    private ValueTask AgainAsync() => EnterAsync(CancellationToken.None);

    private void Took(long entered)
    {
        _entered = entered;
        _since = Stopwatch.GetTimestamp();
        Volatile.Write(ref _state, Holds);
    }

    /// <summary>A wait of a flow without its lane (<see cref="While(Task)"/>), ended once disposed.</summary>
    internal readonly struct Wait : IDisposable
    {
        private readonly HeldLane? _lane;

        internal Wait(HeldLane? lane)
        {
            _lane = lane;
            lane?.Leave();
        }

        public void Dispose() => _lane?.Retake();
    }
}
