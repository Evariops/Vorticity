using System;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;
using Vorticity.Buffers;

namespace Vorticity.Execution;

/// <summary>
/// The builder of an async method whose frame, once it suspends, is one the process keeps between calls rather than one
/// of its own: taken from a stack of the method's spares, given back when its caller takes the result, on whatever
/// threads the two happen.
/// </summary>
/// <typeparam name="TResult">The method's result.</typeparam>
/// <remarks>
/// <para>
/// The runtime's <c>PoolingAsyncValueTaskMethodBuilder&lt;TResult&gt;</c>, banned since every method went to this one, keeps a frame on the thread that gives it back,
/// then on the processor it runs on, and finds one only on the thread or the processor that asks. A method that suspends
/// on an asynchronous read starts on its caller's thread and ends on a thread of the pool, which gives the frame back
/// where the next call does not look: a call in two found none, every frame of an open allocated anew, some 290 bytes
/// for the tail's frame alone. Kept for the process, a frame given back on one thread is the next call's on any other.
/// </para>
/// <para>
/// A method that does not suspend takes no frame, its result held in the builder. One that does keeps the execution
/// context its caller had at each wait and resumes under it, as the runtime's frames do. The spares of a method are as
/// many as its calls under way at once, up to <see cref="KeptFrames{T}.Bound"/>, and the registry of kept memory lets
/// them go as it does every spare.
/// </para>
/// <para>
/// A frame that resumes on the pool is the pool's work item itself, as the runtime queues its own frames: after
/// <see cref="Lanes.Leave"/>, and after a <see cref="LaneSignal{T}"/>, which queues the frames it knows. Any other wait
/// that resumes its waiter on the pool, a task completed elsewhere or the framework's own sources, knows only the
/// frame's <see cref="KeptFrame.Resume"/> and wraps it in a work item of its own, 32 to 40 bytes a resumption, which the
/// runtime spares only its own frames.
/// </para>
/// </remarks>
internal struct KeptAsyncMethodBuilder<TResult>
{
    private KeptFrame<TResult>? _frame;
    private TResult _result;
    private Exception? _failure;

    /// <summary>A builder for a call.</summary>
    public static KeptAsyncMethodBuilder<TResult> Create() => default;

    /// <summary>The call's result: its value or its failure when it did not suspend, its frame otherwise.</summary>
    public ValueTask<TResult> Task
    {
        get
        {
            if (_frame is { } frame)
            {
                return new ValueTask<TResult>(frame, frame.Version);
            }

            return _failure switch
            {
                null => new ValueTask<TResult>(_result),
                OperationCanceledException cancelled => new CancelledCall<TResult>(cancelled).Typed,
                { } failure => ValueTask.FromException<TResult>(failure),
            };
        }
    }

    /// <summary>The call as a task of no result, for a method of none.</summary>
    internal readonly ValueTask Untyped
    {
        get
        {
            if (_frame is { } frame)
            {
                return new ValueTask(frame, frame.Version);
            }

            return _failure switch
            {
                null => ValueTask.CompletedTask,
                OperationCanceledException cancelled => new CancelledCall<TResult>(cancelled).Untyped,
                { } failure => ValueTask.FromException(failure),
            };
        }
    }

    /// <summary>Runs the method to its first wait, under its caller's context, which it restores after.</summary>
    public void Start<TStateMachine>(ref TStateMachine stateMachine)
        where TStateMachine : IAsyncStateMachine =>
        AsyncValueTaskMethodBuilder<TResult>.Create().Start(ref stateMachine);

    /// <summary>Unused: the frame holds the state machine itself.</summary>
    public void SetStateMachine(IAsyncStateMachine stateMachine)
    {
    }

    /// <summary>Ends the call with <paramref name="result"/>.</summary>
    public void SetResult(TResult result)
    {
        if (_frame is null)
        {
            _result = result;
        }
        else
        {
            _frame.SetResult(result);
        }
    }

    /// <summary>Ends the call with <paramref name="exception"/>.</summary>
    public void SetException(Exception exception)
    {
        if (_frame is null)
        {
            _failure = exception;
        }
        else
        {
            _frame.SetException(exception);
        }
    }

    /// <summary>Suspends the method on <paramref name="awaiter"/>.</summary>
    public void AwaitOnCompleted<TAwaiter, TStateMachine>(ref TAwaiter awaiter, ref TStateMachine stateMachine)
        where TAwaiter : INotifyCompletion
        where TStateMachine : IAsyncStateMachine =>
        awaiter.OnCompleted(Frame(ref stateMachine).Resume);

    /// <summary>
    /// Suspends the method on <paramref name="awaiter"/>, which flows no context of its own: a leave of the caller's thread
    /// queues the frame itself on the pool.
    /// </summary>
    public void AwaitUnsafeOnCompleted<TAwaiter, TStateMachine>(ref TAwaiter awaiter, ref TStateMachine stateMachine)
        where TAwaiter : ICriticalNotifyCompletion
        where TStateMachine : IAsyncStateMachine
    {
        // The test is on a type the compiler knows for each call site, which the JIT folds away.
        if (typeof(TAwaiter) == typeof(Lanes.Departure))
        {
            Frame(ref stateMachine).ResumeOnPool();
        }
        else
        {
            awaiter.UnsafeOnCompleted(Frame(ref stateMachine).Resume);
        }
    }

    /// <summary>The call's frame, taken at its first wait, and the context it resumes under after this one.</summary>
    private KeptFrame<TResult, TStateMachine> Frame<TStateMachine>(ref TStateMachine stateMachine)
        where TStateMachine : IAsyncStateMachine
    {
        ExecutionContext? context = ExecutionContext.Capture();
        if (_frame is KeptFrame<TResult, TStateMachine> running)
        {
            running.Context = context;
            return running;
        }

        KeptFrame<TResult, TStateMachine> frame = KeptFrame<TResult, TStateMachine>.Take();

        // Named before the state machine is copied into the frame, so that the copy's builder names it too.
        _frame = frame;
        frame.StateMachine = stateMachine;
        frame.Context = context;
        return frame;
    }
}

/// <summary>The builder of an async method of no result whose frame the process keeps: see <see cref="KeptAsyncMethodBuilder{TResult}"/>.</summary>
internal struct KeptAsyncMethodBuilder
{
    private KeptAsyncMethodBuilder<KeptFrame.None> _inner;

    /// <summary>A builder for a call.</summary>
    public static KeptAsyncMethodBuilder Create() => default;

    /// <summary>The call: done or failed when it did not suspend, its frame otherwise.</summary>
    public ValueTask Task => _inner.Untyped;

    /// <summary>Runs the method to its first wait, under its caller's context, which it restores after.</summary>
    public void Start<TStateMachine>(ref TStateMachine stateMachine)
        where TStateMachine : IAsyncStateMachine =>
        AsyncValueTaskMethodBuilder.Create().Start(ref stateMachine);

    /// <summary>Unused: the frame holds the state machine itself.</summary>
    public void SetStateMachine(IAsyncStateMachine stateMachine)
    {
    }

    /// <summary>Ends the call.</summary>
    public void SetResult() => _inner.SetResult(default);

    /// <summary>Ends the call with <paramref name="exception"/>.</summary>
    public void SetException(Exception exception) => _inner.SetException(exception);

    /// <summary>Suspends the method on <paramref name="awaiter"/>.</summary>
    public void AwaitOnCompleted<TAwaiter, TStateMachine>(ref TAwaiter awaiter, ref TStateMachine stateMachine)
        where TAwaiter : INotifyCompletion
        where TStateMachine : IAsyncStateMachine =>
        _inner.AwaitOnCompleted(ref awaiter, ref stateMachine);

    /// <summary>Suspends the method on <paramref name="awaiter"/>, which flows no context of its own.</summary>
    public void AwaitUnsafeOnCompleted<TAwaiter, TStateMachine>(ref TAwaiter awaiter, ref TStateMachine stateMachine)
        where TAwaiter : ICriticalNotifyCompletion
        where TStateMachine : IAsyncStateMachine =>
        _inner.AwaitUnsafeOnCompleted(ref awaiter, ref stateMachine);
}

/// <summary>
/// A call that was cancelled before it suspended: canceled, as the runtime's builders end such a call and as a frame ends
/// one cancelled after a wait, rather than faulted, its exception thrown as it was raised. Made on the cancellation alone.
/// </summary>
/// <typeparam name="TResult">The call's result.</typeparam>
internal sealed class CancelledCall<TResult> : IValueTaskSource<TResult>, IValueTaskSource
{
    private ManualResetValueTaskSourceCore<TResult> _core;

    /// <summary>A call ended by <paramref name="cancelled"/>.</summary>
    internal CancelledCall(OperationCanceledException cancelled) => _core.SetException(cancelled);

    /// <summary>The call, of its result.</summary>
    internal ValueTask<TResult> Typed => new ValueTask<TResult>(this, _core.Version);

    /// <summary>The call, of no result.</summary>
    internal ValueTask Untyped => new ValueTask(this, _core.Version);

    /// <inheritdoc/>
    public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

    /// <inheritdoc/>
    public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
        _core.OnCompleted(continuation, state, token, flags);

    /// <inheritdoc/>
    public TResult GetResult(short token) => _core.GetResult(token);

    /// <inheritdoc/>
    void IValueTaskSource.GetResult(short token) => _core.GetResult(token);
}

/// <summary>What the frames of every result share: how a wait resumes one.</summary>
internal abstract class KeptFrame
{
    /// <summary>What an awaiter calls to resume the method in line, made once a frame.</summary>
    internal abstract Action Resume { get; }

    /// <summary>
    /// Queues the frame itself on the pool, on the queue of the thread that calls, to resume the method there: no work item
    /// is made, as none is for the runtime's own frames.
    /// </summary>
    internal abstract void ResumeOnPool();

    /// <summary>The result of a method of none.</summary>
    internal readonly struct None
    {
    }
}

/// <summary>
/// A frame of an async method the process keeps: its state machine, the context it resumes under, and its completion,
/// which its caller awaits. Given back once the caller takes the result.
/// </summary>
/// <typeparam name="TResult">The method's result.</typeparam>
internal abstract class KeptFrame<TResult> : KeptFrame, IValueTaskSource<TResult>, IValueTaskSource
{
    // The caller resumes on the thread that ends the method, as the runtime's frames resume theirs.
    private ManualResetValueTaskSourceCore<TResult> _core;

    /// <summary>The token of the call under way.</summary>
    internal short Version => _core.Version;

    /// <summary>Ends the call with <paramref name="result"/>, resuming its caller.</summary>
    internal void SetResult(TResult result) => _core.SetResult(result);

    /// <summary>Ends the call with <paramref name="exception"/>, resuming its caller.</summary>
    internal void SetException(Exception exception) => _core.SetException(exception);

    /// <summary>
    /// Ends the call's token and drops its result: a second taking of it then throws rather than give the frame back
    /// twice.
    /// </summary>
    protected void Reset() => _core.Reset();

    /// <summary>Drops what the call held and keeps the frame for the next.</summary>
    protected abstract void GiveBack();

    /// <inheritdoc/>
    public TResult GetResult(short token)
    {
        Ended(token);
        try
        {
            return _core.GetResult(token);
        }
        finally
        {
            GiveBack();
        }
    }

    /// <inheritdoc/>
    void IValueTaskSource.GetResult(short token)
    {
        Ended(token);
        try
        {
            _core.GetResult(token);
        }
        finally
        {
            GiveBack();
        }
    }

    /// <inheritdoc/>
    public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

    /// <inheritdoc/>
    public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
        _core.OnCompleted(continuation, state, token, flags);

    /// <summary>
    /// Throws, keeping the frame, when <paramref name="token"/> is not the call's or the call has not ended: a frame given
    /// back under a call still running would be another call's.
    /// </summary>
    private void Ended(short token)
    {
        if (token != _core.Version || _core.GetStatus(token) == ValueTaskSourceStatus.Pending)
        {
            ThrowMisuse();
        }
    }

    [DoesNotReturn]
    private static void ThrowMisuse() =>
        throw new InvalidOperationException("The result of an async call was taken before the call ended, or twice.");
}

/// <summary>The frame of one async method, its state machine held in place.</summary>
/// <typeparam name="TResult">The method's result.</typeparam>
/// <typeparam name="TStateMachine">The method's state machine.</typeparam>
/// <remarks>
/// The one work item of the pool the library writes by hand, and the one place it queues work there itself: the pool runs
/// the frame as it runs the runtime's own, with nothing made around it.
/// </remarks>
internal sealed class KeptFrame<TResult, TStateMachine> : KeptFrame<TResult>, IThreadPoolWorkItem
    where TStateMachine : IAsyncStateMachine
{
    private static readonly ContextCallback ResumeUnder = static frame =>
        Unsafe.As<KeptFrame<TResult, TStateMachine>>(frame!).StateMachine.MoveNext();

    private readonly Action _resume;

    /// <summary>The method's state, which runs in place.</summary>
    internal TStateMachine StateMachine = default!;

    /// <summary>The context the method had at its last wait, which it resumes under; null where its flow was suppressed.</summary>
    internal ExecutionContext? Context;

    private KeptFrame() => _resume = MoveNext;

    /// <inheritdoc/>
    internal override Action Resume => _resume;

    /// <inheritdoc/>
    internal override void ResumeOnPool() => ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: true);

    /// <inheritdoc/>
    void IThreadPoolWorkItem.Execute() => MoveNext();

    /// <summary>A frame of the method's spares, or a new one: each was reset as it was given back.</summary>
    internal static KeptFrame<TResult, TStateMachine> Take() =>
        KeptFrames<KeptFrame<TResult, TStateMachine>>.Take() ?? new KeptFrame<TResult, TStateMachine>();

    /// <inheritdoc/>
    protected override void GiveBack()
    {
        StateMachine = default!;
        Context = null;
        Reset();
        _ = KeptFrames<KeptFrame<TResult, TStateMachine>>.Give(this);
    }

    private void MoveNext()
    {
        if (Context is { } context)
        {
            ExecutionContext.Run(context, ResumeUnder, this);
        }
        else
        {
            StateMachine.MoveNext();
        }
    }
}

/// <summary>The frames a method keeps between its calls, one stack a method, as many as its calls under way at once.</summary>
/// <typeparam name="T">The method's frame.</typeparam>
/// <remarks>
/// Bounded for the reads in flight rather than for the processors: a method that waits on a read has as many calls under
/// way as the reads a session lets fly at once, 128 by default, where the writer's spares keep one a processor. Past that
/// bound a frame went to the collector, and with its delegate weighed more than the runtime's own: with 32 kept, 128 and
/// 256 calls at once took 138 and 161 bytes a call where the runtime's builder takes 112.
/// </remarks>
internal static class KeptFrames<T>
    where T : class
{
    /// <summary>The frames a method keeps at most: twice the reads a session lets fly at once by default.</summary>
    internal const int Bound = 256;

    private static readonly KeptObjects<T> Kept = new KeptObjects<T>("async frames: " + typeof(T).Name, Bound, bytesEach: 0);

    /// <summary>A frame given back earlier, or null when none is kept.</summary>
    internal static T? Take() => Kept.Take();

    /// <summary>Keeps <paramref name="frame"/> for a later call; false past the bound, and it is left to the collector.</summary>
    internal static bool Give(T frame) => Kept.Give(frame);
}
