using System;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Paging;

namespace Vorticity.Execution;

/// <summary>
/// The ways work starts beside its caller: each one a method the caller awaits, its helpers methods of their own that leave
/// the caller's thread by <see cref="Leave"/>, and nothing queued on the pool by hand.
/// </summary>
/// <remarks>
/// <para>
/// A helper takes its lane of the session's as it starts, never before: a helper the pool runs late holds none meanwhile,
/// and one that finds none free as it starts leaves its share to the caller and to the others. As many helpers start as
/// lanes are free when the work starts, which is a hint and not a hold.
/// </para>
/// <para>
/// Work cut in items takes one more helper as a lane goes free, between two of its items, until they are all taken: on those
/// free as it started alone, the end of one question ran on a lane while the others that had held them were done.
/// </para>
/// <para>
/// A helper that comes so, and <see cref="RunOnAsync"/>, for a caller that decides with the lane in hand whether the work goes
/// beside it or stays on its own flow, are the exceptions: the lane taken goes with the work, and is held while the pool runs
/// it.
/// </para>
/// <para>
/// A helper runs under its caller's execution context: what a method captures as it awaits, and restores as it goes on,
/// whatever thread it goes on on. An activity current when the work starts is current in each of its helpers.
/// </para>
/// </remarks>
internal static class Lanes
{
    /// <summary>
    /// What work that starts beside its caller awaits first: the rest of the method runs on the pool, on the queue of the
    /// thread that leaves, whatever synchronization context that thread has, under the caller's execution context. The
    /// spelling of a method whose frame the process keeps (<see cref="KeptAsyncMethodBuilder"/>), whose frame the pool then
    /// runs itself.
    /// </summary>
    /// <remarks>
    /// A method of the runtime's builder, one that returns a task, leaves by <see cref="LeaveFromTask"/>: awaiting this one,
    /// it would have its frame wrapped in a work item of 40 bytes, which the runtime makes for no frame of its own.
    /// </remarks>
    internal static Departure Leave() => default;

    /// <summary>
    /// What a method of the runtime's builder, one that returns a task, awaits to leave its caller's thread as
    /// <see cref="Leave"/> does: the runtime queues its own frame on the pool, with nothing made around it.
    /// </summary>
    /// <remarks>
    /// A method whose frame the process keeps leaves by <see cref="Leave"/>: awaiting this one, its frame would be wrapped in
    /// a work item of 40 bytes, which the runtime spares only its own frames.
    /// </remarks>
    internal static ConfiguredTaskAwaitable LeaveFromTask() => Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);

    /// <summary>
    /// What <see cref="Leave"/> gives a method to await: it always suspends, and the rest of the method runs on the pool. A
    /// frame the process keeps is queued itself (<see cref="KeptFrame.ResumeOnPool"/>); any other continuation goes through
    /// the forced yield of a completed task.
    /// </summary>
    internal readonly struct Departure : ICriticalNotifyCompletion
    {
        /// <summary>The awaiter, which is the departure itself.</summary>
        public Departure GetAwaiter() => this;

        /// <summary>Never: the method always leaves.</summary>
        public bool IsCompleted => false;

        /// <summary>Nothing: a departure carries no result.</summary>
        public void GetResult()
        {
        }

        /// <inheritdoc/>
        public void OnCompleted(Action continuation) => LeaveFromTask().GetAwaiter().OnCompleted(continuation);

        /// <inheritdoc/>
        public void UnsafeOnCompleted(Action continuation) => LeaveFromTask().GetAwaiter().UnsafeOnCompleted(continuation);
    }

    /// <summary>
    /// What a flow awaits to go on behind the work the pool has queued already: a reader that takes its turn behind the
    /// workers that hold every thread of the pool, a wait on a lock another flow holds a while.
    /// </summary>
    /// <remarks>
    /// <see cref="Leave"/> puts the rest of the method on the queue of the thread that leaves, which runs it next: no turn
    /// for the others. This goes to the pool's own queue, behind them. It is the pool's only where the caller has no
    /// synchronization context, which the library's flows, past their first await, have not.
    /// </remarks>
    internal static YieldAwaitable YieldBehind() => Task.Yield();

    /// <summary>
    /// Runs <paramref name="body"/> for each of items <c>[0, count)</c>, on the caller and on up to <paramref name="most"/>
    /// − 1 helpers beside it, every one taking the next item as it finishes one; rethrows the first an item threw, the items
    /// no one claimed yet left. An item cancelled by <paramref name="cancellationToken"/> runs no further.
    /// </summary>
    /// <remarks>
    /// Completed at once, with no async state, when the caller runs every item itself: no item or one, a degree of one, or
    /// no lane of <paramref name="lanes"/> free all the while.
    /// </remarks>
    internal static ValueTask ForAsync(LaneBudget lanes, int count, int most, Action<int> body, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        for (int item = 0; item < count; item++)
        {
            // The caller's flow alone until a lane is free to share what is left with.
            if (most > 1 && count - item > 1 && lanes.HasFree)
            {
                return ForkAsync(new Fork(lanes, item, count, Math.Min(most, count - item) - 1, body, cancellationToken));
            }

            cancellationToken.ThrowIfCancellationRequested();
            body(item);
        }

        return default;
    }

    /// <summary>
    /// Runs <paramref name="body"/> for each of items <c>[0, count)</c>, on the caller and on up to
    /// <paramref name="workers"/> − 1 helpers beside it, every one taking the next item as it finishes one and holding its
    /// lane until it ends; the first failure cancels the others and is thrown.
    /// </summary>
    /// <remarks>
    /// The body is the token's to watch: it gets a token cancelled by the caller's and by the first failure. Completed with
    /// the body's own task when there is one item, and with no helper when the caller runs them all: a degree of one, or no
    /// lane free all the while.
    /// </remarks>
    internal static ValueTask ForAsync(
        LaneBudget lanes, int count, int workers, Func<int, CancellationToken, ValueTask> body, CancellationToken cancellationToken, Work? memory = null)
    {
        if (count <= 0)
        {
            return default;
        }

        if (count == 1)
        {
            return body(0, cancellationToken);
        }

        workers = Math.Min(workers, count);
        return workers <= 1 ? InTurnAsync(count, body, cancellationToken) : SideBySideAsync(lanes, count, workers, body, cancellationToken, memory);
    }

    /// <summary>
    /// Runs <paramref name="workers"/> workers at most, the first on the caller's flow and each other a helper on a lane of
    /// <paramref name="lanes"/>: as many as are free now, and one more as another goes free (<see cref="GrowingLanes.Grow"/>),
    /// which a worker asks for between two of its pieces. Waits for all; the first failure cancels
    /// <paramref name="failed"/>, which the workers watch, and is thrown once every worker ended.
    /// </summary>
    /// <remarks>
    /// The workers share their work, so that one that never came leaves its share to the others. The failure thrown is
    /// the one that caused the others: a worker's fault rather than the cancellation that <paramref name="failed"/> made
    /// every other worker meet, wherever the faulted one lies among them. A cancellation is thrown only when nothing else
    /// failed.
    /// </remarks>
    /// <param name="lanes">The lanes the helpers take, or null for helpers that wait on requests beside the degree (<see cref="Waits"/>), which all start at once.</param>
    /// <param name="workers">The workers at most, the caller's included.</param>
    /// <param name="worker">A worker's work, given its number and what it asks for one more worker, null when each has started.</param>
    /// <param name="more">Whether a piece is left that no worker took.</param>
    /// <param name="failed">What the first failure cancels, which the workers watch.</param>
    /// <param name="memory">The work whose memory each worker takes a part of (<see cref="GrowingLanes"/>); null for workers that take little.</param>
    internal static async ValueTask RunAsync(LaneBudget? lanes, int workers, Func<int, GrowingLanes?, ValueTask> worker, Func<bool> more, CancellationTokenSource failed, Work? memory = null)
    {
        if (lanes is null)
        {
            Task[] each = new Task[workers];
            for (int w = 1; w < workers; w++)
            {
                each[w] = BesideAsync(w);
            }

            each[0] = GuardedAsync(worker, 0, null, failed);
            await each[0].ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await HeldLane.AwaitAsync(new ValueTask(Task.WhenAll(each))).ConfigureAwait(false);
            return;
        }

        GrowingLanes? growing = null;
        using GrowingLanes crew = growing = new GrowingLanes(lanes, workers, number => GuardedAsync(worker, number, growing, failed), more, memory);
        _ = crew.Enter();
        await crew.BeginAsync().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

        // The caller's share is done: its lane goes to others meanwhile. A fault is thrown before any cancellation.
        await HeldLane.AwaitAsync(new ValueTask(crew.EndedAsync())).ConfigureAwait(false);

        async Task BesideAsync(int number)
        {
            await LeaveFromTask();
            HeldLane.MakeCurrent(null);
            await GuardedAsync(worker, number, null, failed).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Starts up to <paramref name="wanted"/> helpers beside the caller, as many as lanes of <paramref name="lanes"/> are free
    /// now, each running <paramref name="worker"/> with its number from 1 on a lane it takes as it starts and holds until
    /// it ends: their tasks, for the caller to await. The caller is worker 0, if it works.
    /// </summary>
    /// <remarks>
    /// The workers share their work: a helper that finds no lane free as it starts ends at once, its share left to the
    /// caller and to the others.
    /// </remarks>
    internal static Task[] Start(LaneBudget lanes, int wanted, Func<int, ValueTask> worker)
    {
        int starting = Math.Min(wanted, lanes.Lanes - lanes.Held);
        if (starting <= 0)
        {
            return [];
        }

        Task[] started = new Task[starting];
        for (int w = 0; w < starting; w++)
        {
            started[w] = StartedAsync(lanes, w + 1, worker);
        }

        return started;
    }

    /// <summary>
    /// Runs <paramref name="worker"/> beside the caller on the lane of <paramref name="lanes"/> the caller took as
    /// <paramref name="entered"/>, which the worker gives back as it ends, whatever becomes of it.
    /// </summary>
    /// <remarks>
    /// For a caller that decides with the lane in hand whether the work goes beside it or stays on its own flow, since what
    /// holds a lane never waits for another: the lane is held while the pool runs the work.
    /// </remarks>
    internal static async Task<T> RunOnAsync<T>(LaneBudget lanes, long entered, Func<ValueTask<T>> worker)
    {
        HeldLane lane = new HeldLane(lanes, entered);
        try
        {
            HeldLane.MakeCurrent(lane);
            await LeaveFromTask();
            return await worker().ConfigureAwait(false);
        }
        finally
        {
            lane.Exit();
        }
    }

    /// <summary>
    /// Runs <paramref name="worker"/> on <paramref name="state"/> beside the caller on <paramref name="lane"/>, which the caller
    /// took for it (<see cref="HeldLane.TryEnter"/>) and which goes back as the worker ends, whatever becomes of it.
    /// </summary>
    /// <remarks>
    /// For a caller that hands lanes over round after round, such as a key-ordered read once a window: the state goes in
    /// rather than captured, so that a static worker costs no closure or delegate, and the frame is one the process keeps,
    /// so that a round costs no task, on whatever thread it ends. The lane is kept from one round to the next, and
    /// <paramref name="under"/>, the context it is current in (<see cref="HeldLane.Within"/>), with it. Awaited once, as every
    /// value task is.
    /// </remarks>
    [AsyncMethodBuilder(typeof(KeptAsyncMethodBuilder<>))]
    internal static async ValueTask<T> RunOnAsync<TState, T>(HeldLane lane, ExecutionContext under, TState state, Func<TState, ValueTask<T>> worker)
    {
        try
        {
            ExecutionContext.Restore(under);
            await Leave();
            return await worker(state).ConfigureAwait(false);
        }
        finally
        {
            lane.Exit();
        }
    }

    /// <inheritdoc cref="RunOnAsync{T}(LaneBudget, long, Func{ValueTask{T}})"/>
    internal static async Task RunOnAsync(LaneBudget lanes, long entered, Func<ValueTask> worker)
    {
        HeldLane lane = new HeldLane(lanes, entered);
        try
        {
            HeldLane.MakeCurrent(lane);
            await LeaveFromTask();
            await worker().ConfigureAwait(false);
        }
        finally
        {
            lane.Exit();
        }
    }

    /// <summary>
    /// Runs <paramref name="work"/> beside the caller once a lane of <paramref name="lanes"/> is free, which it holds until it
    /// ends: for work a reader waits on that must run whatever the lanes, which waits for one holding none, as a job does
    /// before it starts.
    /// </summary>
    internal static async Task RunHeldAsync(LaneBudget lanes, Func<ValueTask> work, CancellationToken cancellationToken)
    {
        await LeaveFromTask();
        HeldLane lane = new HeldLane(lanes, await lanes.EnterAsync(cancellationToken).ConfigureAwait(false));
        HeldLane.MakeCurrent(lane);
        try
        {
            await work().ConfigureAwait(false);
        }
        finally
        {
            lane.Exit();
        }
    }

    /// <summary>
    /// Takes up to <paramref name="wanted"/> lanes of <paramref name="lanes"/> free now, for work handed to
    /// <see cref="RunOnAsync"/> once the caller knows how many it has: what each lane's entry was, as many as were free.
    /// </summary>
    /// <remarks>One array of the lanes taken: a list grown as they came, then copied, took 880 bytes for 31 lanes.</remarks>
    [SkipLocalsInit]
    internal static long[] Take(LaneBudget lanes, int wanted)
    {
        Span<long> entries = wanted <= 64 ? stackalloc long[64] : new long[wanted];
        int taken = 0;
        while (taken < wanted && lanes.TryEnter(out long entered))
        {
            entries[taken++] = entered;
        }

        return taken == 0 ? [] : entries[..taken].ToArray();
    }

    /// <summary>Takes a lane of <paramref name="lanes"/> if one is free now: whether one was, its entry in <paramref name="entered"/>.</summary>
    internal static bool TryTake(LaneBudget lanes, out long entered) => lanes.TryEnter(out entered);

    [AsyncMethodBuilder(typeof(KeptAsyncMethodBuilder))]
    private static async ValueTask ForkAsync(Fork fork)
    {
        fork.Begin();
        fork.Work();
        using (HeldLane.While(fork.Ended))
        {
            // Only one that runs starts another: past the last that ended, none is to come.
            for (int h = 0; fork.TryHelper(h, out ValueTask helper); h++)
            {
                await helper.ConfigureAwait(false);
            }
        }

        fork.End();
    }

    /// <summary>A helper of <paramref name="fork"/>: its items, on a lane it takes as it starts, unless none is left by then.</summary>
    [AsyncMethodBuilder(typeof(KeptAsyncMethodBuilder))]
    private static async ValueTask HelpAsync(LaneBudget lanes, Fork fork)
    {
        await Leave();
        if (fork.Exhausted || !lanes.TryEnter(out long entered))
        {
            return;
        }

        try
        {
            fork.Work(new HeldLane(lanes, entered));
        }
        finally
        {
            lanes.Exit(entered);
        }
    }

    /// <summary>A helper of <paramref name="fork"/> that came as a lane went free, which was taken for it at <paramref name="entered"/>.</summary>
    [AsyncMethodBuilder(typeof(KeptAsyncMethodBuilder))]
    private static async ValueTask HelpOnAsync(LaneBudget lanes, long entered, Fork fork)
    {
        try
        {
            await Leave();
            fork.Work(new HeldLane(lanes, entered));
        }
        finally
        {
            lanes.Exit(entered);
        }
    }

    /// <summary>Items <c>[0, count)</c> of <paramref name="body"/>, one after the other on the caller's flow.</summary>
    internal static async ValueTask InTurnAsync(int count, Func<int, CancellationToken, ValueTask> body, CancellationToken cancellationToken)
    {
        for (int item = 0; item < count; item++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await body(item, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Items <c>[0, count)</c> of <paramref name="body"/> on the caller and <paramref name="workers"/> − 1 helpers beside it at
    /// most, each on a lane of <paramref name="lanes"/>, or on none without lanes; the first failure cancels the others and is
    /// thrown.
    /// </summary>
    [AsyncMethodBuilder(typeof(KeptAsyncMethodBuilder))]
    internal static async ValueTask SideBySideAsync(
        LaneBudget? lanes, int count, int workers, Func<int, CancellationToken, ValueTask> body, CancellationToken cancellationToken, Work? memory = null)
    {
        int next = -1;
        using CancellationTokenSource failed = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        CancellationToken token = failed.Token;
        await RunAsync(
            lanes,
            workers,
            async (worker, crew) =>
            {
                // A helper leaves its share to the others where other work waits for its lane, or more are held than there are.
                int item;
                while (!(worker > 0 && HeldLane.Current is { MustStandAside: true }) && (item = Interlocked.Increment(ref next)) < count)
                {
                    token.ThrowIfCancellationRequested();
                    crew?.Grow();
                    await body(item, token).ConfigureAwait(false);
                }
            },
            () => Volatile.Read(ref next) + 1 < count,
            failed,
            memory).ConfigureAwait(false);
    }

    /// <summary>A helper of <see cref="Start"/>: its worker, on a lane it takes as it starts, or nothing when none is free.</summary>
    private static async Task StartedAsync(LaneBudget lanes, int number, Func<int, ValueTask> worker)
    {
        await LeaveFromTask();
        if (!lanes.TryEnter(out long entered))
        {
            return;
        }

        HeldLane lane = new HeldLane(lanes, entered);
        HeldLane.MakeCurrent(lane);
        try
        {
            await worker(number).ConfigureAwait(false);
        }
        finally
        {
            lane.Exit();
        }
    }

    private static async Task GuardedAsync(Func<int, GrowingLanes?, ValueTask> worker, int number, GrowingLanes? more, CancellationTokenSource failed)
    {
        try
        {
            await worker(number, more).ConfigureAwait(false);
        }
        catch
        {
            await failed.CancelAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>The items [<paramref name="first"/>, <paramref name="count"/>) of one <see cref="ForAsync(LaneBudget, int, int, Action{int}, CancellationToken)"/>, which its caller and its helpers claim one at a time.</summary>
    private sealed class Fork(LaneBudget lanes, int first, int count, int helpers, Action<int> body, CancellationToken cancellationToken)
    {
        private readonly Lock _gate = new Lock();
        private readonly ValueTask[] _helpers = new ValueTask[helpers];
        private int _started;
        private int _next = first - 1;
        private Exception? _error;

        /// <summary>Whether every item is claimed: a helper the pool runs that late takes no lane.</summary>
        internal bool Exhausted => Volatile.Read(ref _next) >= count - 1;

        /// <summary>Whether every helper started ended.</summary>
        internal bool Ended
        {
            get
            {
                lock (_gate)
                {
                    return Array.TrueForAll(_helpers, static helper => helper.IsCompleted);
                }
            }
        }

        /// <summary>As many helpers start as lanes are free now.</summary>
        internal void Begin()
        {
            lock (_gate)
            {
                for (int free = lanes.Lanes - lanes.Held; free > 0 && _started < _helpers.Length; free--)
                {
                    Keep(HelpAsync(lanes, this));
                }
            }
        }

        /// <summary>The task of helper <paramref name="number"/>, for the caller to await once; false past the last started.</summary>
        internal bool TryHelper(int number, out ValueTask helper)
        {
            lock (_gate)
            {
                helper = number < _started ? _helpers[number] : default;
                return number < _started;
            }
        }

        /// <summary>Under the gate: the task of a helper started, for the caller to await (<see cref="TryHelper"/>).</summary>
        private void Keep(ValueTask helper)
        {
            _helpers[_started] = helper;
            Volatile.Write(ref _started, _started + 1);
        }

        /// <summary>One more helper on a lane free now, taken for it, while an item is left.</summary>
        private void Grow()
        {
            if (Volatile.Read(ref _started) >= _helpers.Length || !lanes.HasFree || Exhausted)
            {
                return;
            }

            lock (_gate)
            {
                if (_started < _helpers.Length && lanes.TryEnter(out long entered))
                {
                    Keep(HelpOnAsync(lanes, entered, this));
                }
            }
        }

        /// <summary>
        /// Runs the items left, one claim at a time, until none is, or, on a helper's <paramref name="lane"/>, until other work
        /// is to have it. The first failure is kept and stops the claims, and a cancellation stops them too; neither throws here.
        /// </summary>
        internal void Work(HeldLane? lane = null)
        {
            int item;
            while (lane is not { MustStandAside: true } && (item = Interlocked.Increment(ref _next)) < count)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    Volatile.Write(ref _next, count);
                    return;
                }

                Grow();
                try
                {
                    body(item);
                }
                catch (Exception error)
                {
                    // The items no one claimed yet are left, rather than run for a result nobody takes.
                    Interlocked.CompareExchange(ref _error, error, null);
                    Volatile.Write(ref _next, count);
                }
            }
        }

        /// <summary>Every helper ended: the first failure thrown, or the cancellation.</summary>
        internal void End()
        {
            if (_error is { } error)
            {
                ExceptionDispatchInfo.Throw(error);
            }

            cancellationToken.ThrowIfCancellationRequested();
        }
    }
}
