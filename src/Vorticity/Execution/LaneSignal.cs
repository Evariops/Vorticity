using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;

namespace Vorticity.Execution;

/// <summary>
/// What one flow awaits and another sets, kept by its owner and used again without an allocation: the source of every wait
/// the library writes by hand.
/// </summary>
/// <remarks>
/// <para>
/// One cycle at a time. <see cref="Reset"/> opens it, a <see cref="Set"/> or a <see cref="Fail"/> closes it, and its one
/// waiter meets the close through <see cref="WaitAsync"/> or <see cref="ResultAsync"/>, at once when the close came first.
/// A cycle is closed once and awaited once.
/// </para>
/// <para>
/// The waiter's flow goes on on the pool, never inside the close: the closer goes on with its own work. A crew's loop that
/// closes what its owner awaits takes its next claim, or parks and leaves its thread to the owner, which the pool queued
/// on that thread first. Run inside the close, the owner's flow, and the code of whoever consumes it, held the loop on its
/// stack until its next await: the work queued meanwhile waited for it.
/// </para>
/// <para>
/// A waiter whose frame the process keeps (<see cref="KeptAsyncMethodBuilder"/>) is queued on the pool as its frame, by
/// the close (<see cref="KeptFrame.ResumeOnPool"/>). Left to the core, which runs a continuation on the pool by wrapping it
/// in a work item of 32 bytes unless it is the runtime's own frame, every wait of such a waiter that suspended allocated.
/// </para>
/// </remarks>
/// <typeparam name="T">What a close carries to the waiter.</typeparam>
internal sealed class LaneSignal<T> : IValueTaskSource<T>, IValueTaskSource
{
    private static readonly Action<object?> ResumeFrame = static frame => Unsafe.As<KeptFrame>(frame!).ResumeOnPool();

    private ManualResetValueTaskSourceCore<T> _core;
    private Exception? _failure;
    private Ending? _ending;

    internal LaneSignal() => _core.RunContinuationsAsynchronously = true;

    /// <summary>Whether the cycle open now was closed: set, or failed.</summary>
    internal bool IsClosed => _core.GetStatus(_core.Version) != ValueTaskSourceStatus.Pending;

    /// <summary>Whether the cycle open now was set, not failed.</summary>
    internal bool IsSet => _core.GetStatus(_core.Version) == ValueTaskSourceStatus.Succeeded;

    /// <summary>The failure the cycle open now was closed with; null while it is open, or once it was set.</summary>
    internal Exception? Failure => Volatile.Read(ref _failure);

    /// <summary>Opens a new cycle: what the cycle before carried is gone.</summary>
    internal void Reset()
    {
        Volatile.Write(ref _failure, null);
        _core.Reset();
    }

    /// <summary>Closes the cycle with <paramref name="value"/>.</summary>
    internal void Set(T value) => _core.SetResult(value);

    /// <summary>Closes the cycle with <paramref name="error"/>, which its waiter throws.</summary>
    internal void Fail(Exception error)
    {
        Volatile.Write(ref _failure, error);
        _core.SetException(error);
    }

    /// <summary>The close of the cycle open now, to be awaited once.</summary>
    internal ValueTask WaitAsync() => new ValueTask(this, _core.Version);

    /// <summary>What the close of the cycle open now carries, to be awaited once.</summary>
    internal ValueTask<T> ResultAsync() => new ValueTask<T>(this, _core.Version);

    /// <summary>
    /// The close of the cycle open now, to be awaited once by a waiter that gave up what it carries: it never throws, and a
    /// failure is read from <see cref="Failure"/> after it.
    /// </summary>
    internal ValueTask EndedAsync() => new ValueTask(_ending ??= new Ending(this), _core.Version);

    T IValueTaskSource<T>.GetResult(short token) => _core.GetResult(token);

    ValueTaskSourceStatus IValueTaskSource<T>.GetStatus(short token) => _core.GetStatus(token);

    void IValueTaskSource<T>.OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
        OnCompleted(continuation, state, token, flags);

    void IValueTaskSource.GetResult(short token) => _core.GetResult(token);

    ValueTaskSourceStatus IValueTaskSource.GetStatus(short token) => _core.GetStatus(token);

    void IValueTaskSource.OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
        OnCompleted(continuation, state, token, flags);

    /// <summary>
    /// Registers the waiter of the cycle open now. A frame the process keeps is resumed by the close, which queues it on the
    /// pool and goes on; any other waiter is run on the pool by the core, the runtime's frames queued as they are.
    /// </summary>
    /// <remarks>
    /// An awaiter of a value task hands a frame's <see cref="KeptFrame.Resume"/> as the state its continuation invokes; that
    /// frame queued is that frame resumed, under the context the frame took at its wait. A waiter whose awaiter asks for its
    /// synchronization context, or its scheduler, where one is set goes to the core, which resumes it there.
    /// </remarks>
    private void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
    {
        if (state is Action { Target: KeptFrame frame } resume
            && ReferenceEquals(resume, frame.Resume)
            && ((flags & ValueTaskSourceOnCompletedFlags.UseSchedulingContext) == 0 || !SchedulingContextIsSet()))
        {
            if (_core.GetStatus(token) != ValueTaskSourceStatus.Pending)
            {
                // Closed since the awaiter looked: the frame goes on the pool now, as the core would queue it.
                frame.ResumeOnPool();
                return;
            }

            // In line, the core calls the queuing of the frame from inside the close, which returns at once.
            _core.RunContinuationsAsynchronously = false;
            _core.OnCompleted(ResumeFrame, frame, token, ValueTaskSourceOnCompletedFlags.None);
            return;
        }

        _core.RunContinuationsAsynchronously = true;
        _core.OnCompleted(continuation, state, token, flags);
    }

    /// <summary>Whether the core would resume a waiter that asks for its scheduling context on that context rather than on the pool.</summary>
    private static bool SchedulingContextIsSet()
    {
        SynchronizationContext? context = SynchronizationContext.Current;
        return (context is not null && context.GetType() != typeof(SynchronizationContext)) || TaskScheduler.Current != TaskScheduler.Default;
    }

    /// <summary>The close of a cycle as a waiter that gave up its value sees it: closed, whatever it carries.</summary>
    private sealed class Ending(LaneSignal<T> signal) : IValueTaskSource
    {
        public void GetResult(short token) => _ = signal._core.GetStatus(token);

        public ValueTaskSourceStatus GetStatus(short token) =>
            signal._core.GetStatus(token) == ValueTaskSourceStatus.Pending ? ValueTaskSourceStatus.Pending : ValueTaskSourceStatus.Succeeded;

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
            signal.OnCompleted(continuation, state, token, flags);
    }
}
