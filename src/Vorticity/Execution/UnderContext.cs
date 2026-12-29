using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Vorticity.Execution;

/// <summary>
/// An enumeration whose every step runs under a context of its own, and the caller's between the steps: what a scan's work
/// runs under, its activity current, while the code that consumes it keeps its own.
/// </summary>
/// <remarks>
/// A step is a synchronous call that starts the step's work and hands back its task: the context is set around the call,
/// and the work captures it as it awaits, so that what goes on after the call returns goes on under it too. The caller's
/// context is put back before the call returns.
/// </remarks>
/// <typeparam name="T">The items.</typeparam>
internal sealed class UnderContext<T>(IAsyncEnumerable<T> items, ExecutionContext context) : IAsyncEnumerable<T>
{
    public IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken cancellationToken = default)
    {
        using ContextScope scope = ContextScope.Enter(context);
        return new Enumerator(items.GetAsyncEnumerator(cancellationToken), context);
    }

    private sealed class Enumerator(IAsyncEnumerator<T> inner, ExecutionContext context) : IAsyncEnumerator<T>
    {
        public T Current => inner.Current;

        public ValueTask<bool> MoveNextAsync()
        {
            using ContextScope scope = ContextScope.Enter(context);
            return inner.MoveNextAsync();
        }

        public ValueTask DisposeAsync()
        {
            using ContextScope scope = ContextScope.Enter(context);
            return inner.DisposeAsync();
        }
    }
}
