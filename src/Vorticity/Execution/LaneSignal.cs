using System;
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
/// By default the waiter's flow goes on on the pool, so that none of its code runs inside the close. A signal made
/// <c>inline</c> runs it inside the close, on the closer's thread: for a closer that gave back its lane first and has nothing
/// left to do, which spares the waiter a trip through the pool.
/// </para>
/// </remarks>
/// <typeparam name="T">What a close carries to the waiter.</typeparam>
internal sealed class LaneSignal<T> : IValueTaskSource<T>, IValueTaskSource
{
    private ManualResetValueTaskSourceCore<T> _core;

    /// <param name="inline">Whether the waiter's flow goes on inside the close, on the closer's thread.</param>
    internal LaneSignal(bool inline = false) => _core.RunContinuationsAsynchronously = !inline;

    /// <summary>Whether the cycle open now was closed: set, or failed.</summary>
    internal bool IsClosed => _core.GetStatus(_core.Version) != ValueTaskSourceStatus.Pending;

    /// <summary>Whether the cycle open now was set, not failed.</summary>
    internal bool IsSet => _core.GetStatus(_core.Version) == ValueTaskSourceStatus.Succeeded;

    /// <summary>Opens a new cycle: what the cycle before carried is gone.</summary>
    internal void Reset() => _core.Reset();

    /// <summary>Closes the cycle with <paramref name="value"/>.</summary>
    internal void Set(T value) => _core.SetResult(value);

    /// <summary>Closes the cycle with <paramref name="error"/>, which its waiter throws.</summary>
    internal void Fail(Exception error) => _core.SetException(error);

    /// <summary>The close of the cycle open now, to be awaited once.</summary>
    internal ValueTask WaitAsync() => new ValueTask(this, _core.Version);

    /// <summary>What the close of the cycle open now carries, to be awaited once.</summary>
    internal ValueTask<T> ResultAsync() => new ValueTask<T>(this, _core.Version);

    T IValueTaskSource<T>.GetResult(short token) => _core.GetResult(token);

    ValueTaskSourceStatus IValueTaskSource<T>.GetStatus(short token) => _core.GetStatus(token);

    void IValueTaskSource<T>.OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
        _core.OnCompleted(continuation, state, token, flags);

    void IValueTaskSource.GetResult(short token) => _core.GetResult(token);

    ValueTaskSourceStatus IValueTaskSource.GetStatus(short token) => _core.GetStatus(token);

    void IValueTaskSource.OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
        _core.OnCompleted(continuation, state, token, flags);
}
