using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Paging;

namespace Vorticity.Execution;

/// <summary>
/// The lane the calls made on an object compute on, a writer's, one call after the other: taken as a call begins, once one is
/// free, given back while the call waits and as it ends, and none held between two calls.
/// </summary>
/// <remarks>
/// A call runs under its caller's context with that lane current (<see cref="HeldLane.Current"/>), made once and made again
/// only where the caller's is another than at the call before: a call allocates nothing.
/// </remarks>
/// <param name="lanes">The lanes of the object's session.</param>
/// <param name="memory">The object's memory, which is its caller's to hold up between two calls; null for an object that holds none.</param>
internal sealed class HeldCalls(LaneBudget lanes, WriterMemory? memory = null)
{
    private readonly HeldLane _lane = new HeldLane(lanes);
    private ExecutionContext? _caller;
    private ExecutionContext? _within;

    /// <summary>
    /// Runs <paramref name="call"/> on <paramref name="state"/> on the object's lane, waited for when none is free; on the
    /// caller's own when the flow that calls holds one already, a compaction's or a question's.
    /// </summary>
    internal ValueTask RunAsync<TState>(Func<TState, ValueTask> call, TState state, CancellationToken cancellationToken)
    {
        if (memory is null)
        {
            return OnLaneAsync(call, state, cancellationToken);
        }

        memory.GoesOn();
        ValueTask running = default;
        try
        {
            running = OnLaneAsync(call, state, cancellationToken);
            if (!running.IsCompleted)
            {
                ValueTask returning = ReturnsAsync(running, memory);
                running = default;
                return returning;
            }
        }
        catch
        {
            memory.IsAtCaller();
            throw;
        }

        memory.IsAtCaller();
        return running;
    }

    [AsyncMethodBuilder(typeof(KeptAsyncMethodBuilder))]
    private static async ValueTask ReturnsAsync(ValueTask running, WriterMemory memory)
    {
        try
        {
            await running.ConfigureAwait(false);
        }
        finally
        {
            memory.IsAtCaller();
        }
    }

    private ValueTask OnLaneAsync<TState>(Func<TState, ValueTask> call, TState state, CancellationToken cancellationToken)
    {
        if (HeldLane.Has(lanes))
        {
            return call(state);
        }

        if (!_lane.TryEnter())
        {
            return OnceFreeAsync(call, state, cancellationToken);
        }

        ValueTask running = BeginAsync(call, state);
        if (!running.IsCompleted)
        {
            return EndAsync(running);
        }

        _lane.Exit();
        return running;
    }

    [AsyncMethodBuilder(typeof(KeptAsyncMethodBuilder))]
    private async ValueTask OnceFreeAsync<TState>(Func<TState, ValueTask> call, TState state, CancellationToken cancellationToken)
    {
        await _lane.EnterAsync(cancellationToken).ConfigureAwait(false);
        await EndAsync(BeginAsync(call, state)).ConfigureAwait(false);
    }

    [AsyncMethodBuilder(typeof(KeptAsyncMethodBuilder))]
    private async ValueTask EndAsync(ValueTask running)
    {
        try
        {
            await running.ConfigureAwait(false);
        }
        finally
        {
            _lane.Exit();
        }
    }

    /// <summary>The call begun on the lane held, which goes back when it throws at once.</summary>
    private ValueTask BeginAsync<TState>(Func<TState, ValueTask> call, TState state)
    {
        try
        {
            using ContextScope scope = ContextScope.Enter(null);
            ExecutionContext caller = ExecutionContext.Capture()!;
            if (!ReferenceEquals(caller, _caller))
            {
                _caller = caller;
                _within = HeldLane.Within(null, _lane);
            }

            ExecutionContext.Restore(_within!);
            return call(state);
        }
        catch
        {
            _lane.Exit();
            throw;
        }
    }
}
