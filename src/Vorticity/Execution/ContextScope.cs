using System.Threading;

namespace Vorticity.Execution;

/// <summary>
/// A context set on the thread for the length of a call that starts work and hands back its task: the work captures it as it
/// awaits, and the caller's is put back once disposed.
/// </summary>
/// <remarks>
/// Where the caller suppressed the flow of its context, it flows within the call, and is suppressed again after: the work would
/// go on under no context past its first await otherwise, and lose the lane it holds.
/// </remarks>
internal readonly ref struct ContextScope
{
    private readonly ExecutionContext _caller;
    private readonly bool _suppressed;

    private ContextScope(ExecutionContext caller, bool suppressed)
    {
        _caller = caller;
        _suppressed = suppressed;
    }

    /// <summary>Sets <paramref name="context"/>, or keeps the caller's without one, until the scope is disposed.</summary>
    internal static ContextScope Enter(ExecutionContext? context)
    {
        bool suppressed = ExecutionContext.IsFlowSuppressed();
        if (suppressed)
        {
            ExecutionContext.RestoreFlow();
        }

        ContextScope scope = new ContextScope(ExecutionContext.Capture()!, suppressed);
        if (context is not null)
        {
            ExecutionContext.Restore(context);
        }

        return scope;
    }

    public void Dispose()
    {
        ExecutionContext.Restore(_caller);
        if (_suppressed)
        {
            _ = ExecutionContext.SuppressFlow();
        }
    }
}
