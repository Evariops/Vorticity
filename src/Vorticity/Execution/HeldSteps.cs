using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace Vorticity.Execution;

/// <summary>
/// An enumeration whose every step computes on a lane of the session's, as the caller's part of a question: taken as the step
/// begins, once one is free, given back while it waits and as it ends, and none held while the caller has the batch. Each step
/// runs under a context of its own, the scan's activity and that lane current, and the caller's between the steps, as
/// <see cref="UnderContext{T}"/> does.
/// </summary>
/// <remarks>
/// A session of four cores asked sixteen questions at once computed on sixteen of the callers' threads beside its four lanes.
/// </remarks>
/// <typeparam name="T">The items.</typeparam>
internal sealed class HeldSteps<T> : IAsyncEnumerable<T>
{
    private readonly IAsyncEnumerable<T> _items;
    private readonly HeldLane _lane;
    private readonly ExecutionContext? _context;

    private HeldSteps(IAsyncEnumerable<T> items, HeldLane lane, ExecutionContext? context)
    {
        _items = items;
        _lane = lane;
        _context = context;
    }

    /// <summary>
    /// <paramref name="items"/>, its steps on a lane of <paramref name="lanes"/> and under <paramref name="context"/>, the caller's
    /// without one. The steps of a flow that holds a lane of them already, which enumerates inside a question, take no second.
    /// </summary>
    internal static IAsyncEnumerable<T> OverAsync(IAsyncEnumerable<T> items, LaneBudget lanes, ExecutionContext? context)
    {
        if (HeldLane.Has(lanes))
        {
            return context is null ? items : new UnderContext<T>(items, context);
        }

        HeldLane lane = new HeldLane(lanes);
        return new HeldSteps<T>(items, lane, HeldLane.Within(context, lane));
    }

    /// <summary><see cref="OverAsync(IAsyncEnumerable{T}, LaneBudget, ExecutionContext)"/> for items whose enumeration was made already, under the caller's context.</summary>
    internal static IAsyncEnumerator<T> OverAsync(IAsyncEnumerator<T> items, LaneBudget lanes, CancellationToken cancellationToken)
    {
        if (HeldLane.Has(lanes))
        {
            return items;
        }

        HeldLane lane = new HeldLane(lanes);
        return new Enumerator(items, lane, HeldLane.Within(null, lane), cancellationToken);
    }

    public IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken cancellationToken = default)
    {
        ExecutionContext? caller = UnderContext<T>.Enter(_context);
        try
        {
            return new Enumerator(_items.GetAsyncEnumerator(cancellationToken), _lane, _context, cancellationToken);
        }
        finally
        {
            UnderContext<T>.Leave(caller);
        }
    }

    private sealed class Enumerator(IAsyncEnumerator<T> inner, HeldLane lane, ExecutionContext? context, CancellationToken cancellationToken) : IAsyncEnumerator<T>
    {
        public T Current => inner.Current;

        public ValueTask<bool> MoveNextAsync()
        {
            if (!lane.TryEnter())
            {
                return MoveNextOnceFreeAsync();
            }

            ValueTask<bool> step = StepAsync();
            if (!step.IsCompleted)
            {
                return EndAsync(step);
            }

            lane.Exit();
            return step;
        }

        public ValueTask DisposeAsync()
        {
            // What the enumeration began ends now: it waits for no lane, which others may hold for long.
            lane.EnterNow();
            ValueTask disposed;
            ExecutionContext? caller = UnderContext<T>.Enter(context);
            try
            {
                disposed = inner.DisposeAsync();
            }
            catch
            {
                lane.Exit();
                throw;
            }
            finally
            {
                UnderContext<T>.Leave(caller);
            }

            if (!disposed.IsCompleted)
            {
                return EndAsync(disposed);
            }

            lane.Exit();
            return disposed;
        }

        /// <summary>The step begun on the lane held, given back when it throws at once.</summary>
        private ValueTask<bool> StepAsync()
        {
            ExecutionContext? caller = UnderContext<T>.Enter(context);
            try
            {
                return inner.MoveNextAsync();
            }
            catch
            {
                lane.Exit();
                throw;
            }
            finally
            {
                UnderContext<T>.Leave(caller);
            }
        }

        [AsyncMethodBuilder(typeof(KeptAsyncMethodBuilder<>))]
        private async ValueTask<bool> MoveNextOnceFreeAsync()
        {
            await lane.EnterAsync(cancellationToken).ConfigureAwait(false);
            return await EndAsync(StepAsync()).ConfigureAwait(false);
        }

        [AsyncMethodBuilder(typeof(KeptAsyncMethodBuilder<>))]
        private async ValueTask<bool> EndAsync(ValueTask<bool> step)
        {
            try
            {
                return await step.ConfigureAwait(false);
            }
            finally
            {
                lane.Exit();
            }
        }

        private async ValueTask EndAsync(ValueTask disposed)
        {
            try
            {
                await disposed.ConfigureAwait(false);
            }
            finally
            {
                lane.Exit();
            }
        }
    }
}
