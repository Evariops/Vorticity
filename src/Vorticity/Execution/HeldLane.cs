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
/// Only the flow that holds it gives it back and takes it again, in its own order, or the reads it has go on together, which
/// share it. It may hold a gate or a table as it waits, which another flow with a lane waits for: it takes its lane again at
/// once, past the count if it must (<see cref="Leave()"/>, <see cref="Retake"/>), and gives the lane up where it holds nothing
/// of the kind, between two batches or two runs of a merge (<see cref="StandAsideAsync"/>).
/// </para>
/// <para>
/// A wait for a flow that takes a lane itself, the reader of a channel, a slice merged ahead, must give the lane back: held
/// meanwhile, it may be the one that flow waits for. Any other wait that does not leaves a core idle, and no more.
/// </para>
/// <para>
/// A flow finds its lane by <see cref="Current"/>, which its awaits carry: a piece of its work made far below what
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
    private long _since;
    private int _state;
    private volatile bool _standsAside;
    private volatile bool _resumes;

    // The wait for a lane of the reads of the flow that stand aside, one for all of them, while one does.
    private TaskCompletionSource<bool>? _turn;

    /// <summary>The lane of <paramref name="lanes"/> a flow took at <paramref name="entered"/>.</summary>
    internal HeldLane(LaneBudget lanes, long entered)
        : this(lanes)
    {
        Took(entered);
    }

    /// <summary>The lane of <paramref name="lanes"/> a caller's steps take, each as it begins (<see cref="EnterAsync"/>).</summary>
    internal HeldLane(LaneBudget lanes)
    {
        _lanes = lanes;
        Parent = Current;
    }

    /// <summary>The lane of the flow that started this one, which waits for it sooner or later; null for a caller's own.</summary>
    internal HeldLane? Parent { get; }

    /// <summary>Whether its flow computes now, and does not wait, or is about to: the memory it waited for is there.</summary>
    internal bool IsComputing => Volatile.Read(ref _state) == Holds || _resumes;

    /// <summary>The flow, which waits for memory, has its answer, and goes on as soon as a thread runs it.</summary>
    internal void Resumes() => _resumes = true;

    /// <summary>Whether its flow ended, or is its caller's between two steps: it does nothing until then, and gives nothing back.</summary>
    internal bool IsOut => Volatile.Read(ref _state) == Out && !_standsAside;

    /// <summary>The lane of the flow this runs on, null for one that has none.</summary>
    internal static HeldLane? Current => s_current.Value;

    /// <summary>
    /// Makes <paramref name="lane"/> the current one for the rest of the async method that calls this, its awaits and what it
    /// starts: only from an async method, whose context does not flow back to its caller.
    /// </summary>
    internal static void MakeCurrent(HeldLane? lane)
    {
        if (ReferenceEquals(s_current.Value, lane))
        {
            return;
        }

        // Where the caller suppressed the flow, for the rest of the method too: the lane would be lost at its first await.
        if (ExecutionContext.IsFlowSuppressed())
        {
            ExecutionContext.RestoreFlow();
        }

        s_current.Value = lane;
    }

    /// <summary><paramref name="context"/>, or the caller's without one, with <paramref name="lane"/> current, or none.</summary>
    internal static ExecutionContext Within(ExecutionContext? context, HeldLane? lane)
    {
        using ContextScope scope = ContextScope.Enter(context);
        if (!ReferenceEquals(s_current.Value, lane))
        {
            s_current.Value = lane;
        }

        return ExecutionContext.Capture()!;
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
    /// <see cref="AwaitAsync{T}(ValueTask{T})"/> for a wait for memory, which who gives it knows of: nobody is told that the
    /// lane computes no more.
    /// </summary>
    internal static ValueTask<T> AwaitMemoryAsync<T>(ValueTask<T> wait)
    {
        if (Current is not { } lane)
        {
            return wait;
        }

        if (!wait.IsCompleted)
        {
            return lane.AsideForAsync(wait, isForMemory: true);
        }

        lane._resumes = false;
        return wait;
    }

    /// <summary>
    /// Awaits <paramref name="reader"/>, who comes for what the current flow made ready, or never does: the flow is out of its
    /// work until then, and waits for a lane again behind the works that do.
    /// </summary>
    internal static ValueTask AwaitReaderAsync(ValueTask reader, CancellationToken cancellationToken) =>
        reader.IsCompleted || Current is not { } lane ? reader : lane.OutForAsync(reader, cancellationToken);

    /// <summary>
    /// The current flow's lane given back while it awaits <paramref name="other"/>, until disposed; nothing when that is done, or
    /// for a flow that has none.
    /// </summary>
    internal static Wait While(Task other) => new Wait(other.IsCompleted ? null : Current);

    /// <summary><see cref="While(Task)"/>, for a wait that is <paramref name="done"/> or not.</summary>
    internal static Wait While(bool done) => new Wait(done ? null : Current);

    /// <summary>Gives the lane back for good, or until the caller's next step: the flow, or its step, ends.</summary>
    internal void Exit()
    {
        if (Interlocked.Exchange(ref _state, Out) == Holds)
        {
            _lanes.Exit(Entered);
            Paging.MemoryEngine.LaneLeft();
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
    internal void Leave() => Leave(isForMemory: false);

    private void Leave(bool isForMemory)
    {
        if (Interlocked.CompareExchange(ref _state, Waits, Holds) == Holds)
        {
            _lanes.Exit(Entered);
            if (!isForMemory)
            {
                Paging.MemoryEngine.LaneLeft();
            }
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
            Since(_lanes.Retake());
        }

        _resumes = false;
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
    /// <remarks>
    /// The reads of a flow that go on together, a top's objects, share its lane, and each stands aside between two batches:
    /// the first gives the lane back, and all of them wait for one, together. Each waiting for its own, the lanes of all but one
    /// were never given back, until the session had none left and every question waited for good.
    /// </remarks>
    internal async ValueTask StandAsideAsync(CancellationToken cancellationToken)
    {
        TaskCompletionSource<bool> own = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        while (Interlocked.CompareExchange(ref _turn, own, null) is { } others)
        {
            if (await others.Task.WaitAsync(cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            // The read that waited for all of them was called off, and not this one.
        }

        _standsAside = true;
        bool isTaken = false;
        try
        {
            Exit();
            await EnterAsync(cancellationToken).ConfigureAwait(false);
            isTaken = true;
        }
        finally
        {
            // Before the next read that stands aside may say so itself.
            _standsAside = false;
            Volatile.Write(ref _turn, null);
            own.SetResult(isTaken);
        }
    }

    /// <summary><see cref="StandAsideAsync"/> for the current flow, where it holds nothing another waits for: at once where it need not (<see cref="MustStandAside"/>), or for a flow that has no lane.</summary>
    internal static ValueTask GiveWayAsync(CancellationToken cancellationToken) =>
        Current is { MustStandAside: true } lane ? lane.StandAsideAsync(cancellationToken) : ValueTask.CompletedTask;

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
    private async ValueTask<T> AsideForAsync<T>(ValueTask<T> wait, bool isForMemory = false)
    {
        Leave(isForMemory);
        try
        {
            return await wait.ConfigureAwait(false);
        }
        finally
        {
            Retake();
        }
    }

    private async ValueTask OutForAsync(ValueTask reader, CancellationToken cancellationToken)
    {
        Exit();
        await reader.ConfigureAwait(false);
        await EnterAsync(cancellationToken).ConfigureAwait(false);
    }

    private void Took(long entered)
    {
        Since(entered);
        Volatile.Write(ref _state, Holds);
    }

    /// <summary>When the lane held was taken, for <see cref="LaneBudget.Exit"/>: 0 unless the budget times its lanes.</summary>
    private long Entered => _lanes.TimesHolds ? _since : 0;

    /// <summary>The flow computes from <paramref name="entered"/> on, when the budget times its lanes, from now on otherwise.</summary>
    private void Since(long entered) => _since = entered != 0 ? entered : Stopwatch.GetTimestamp();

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
