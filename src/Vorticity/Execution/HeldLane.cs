using System.Diagnostics;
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
/// </remarks>
internal sealed class HeldLane(LaneBudget lanes, long entered)
{
    /// <summary>
    /// How long a flow computes before it lets the works that wait for a lane go first: a question that groups a billion rows
    /// would keep a count of a millisecond waiting for all of them, where the threads of the machine shared its cores by
    /// slices of a few milliseconds.
    /// </summary>
    private static readonly long s_slice = Stopwatch.Frequency / 100;

    private long _entered = entered;
    private long _since = Stopwatch.GetTimestamp();

    // 1 while the lane is given back for a wait inside the flow's work (Leave), which the flow, or what ends its wait, takes
    // again once.
    private int _left;

    /// <summary>The waits for the store to take what the flow wrote that the lane was given back for (<see cref="WhileAsync{T}(ValueTask{T})"/>), which were not done when the flow came to them.</summary>
    internal int GivenBack { get; private set; }

    /// <summary>Gives the lane back for good: the flow ends.</summary>
    internal void Exit()
    {
        if (Interlocked.Exchange(ref _left, 1) == 0)
        {
            lanes.Exit(_entered);
        }
    }

    /// <summary>The flow begins a wait inside its work: its lane goes back until <see cref="Retake"/>. Nothing when it went already.</summary>
    internal void Leave() => Exit();

    /// <summary>The wait is over, and the flow goes on, on a lane taken whether one is free or not (<see cref="LaneBudget.Retake"/>). Nothing when it holds one.</summary>
    internal void Retake()
    {
        if (Volatile.Read(ref _left) == 1)
        {
            _entered = lanes.Retake();
            _since = Stopwatch.GetTimestamp();
            Volatile.Write(ref _left, 0);
        }
    }

    /// <summary>
    /// Where the flow holds nothing another waits for: whether it is to stand aside, more lanes being held than there are, or
    /// others waiting for one while it had its slice.
    /// </summary>
    internal bool MustStandAside => lanes.Crowded || (lanes.Waiting > 0 && Stopwatch.GetTimestamp() - _since >= s_slice);

    /// <summary>
    /// Gives the lane to the works that wait for one, and waits for it behind them: where <see cref="MustStandAside"/>, the flow
    /// holding nothing another waits for.
    /// </summary>
    internal async ValueTask StandAsideAsync(CancellationToken cancellationToken)
    {
        Exit();
        _entered = await lanes.EnterAsync(cancellationToken).ConfigureAwait(false);
        _since = Stopwatch.GetTimestamp();
        Volatile.Write(ref _left, 0);
    }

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
    private ValueTask AgainAsync() => StandAsideAsync(CancellationToken.None);
}
