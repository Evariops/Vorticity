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

    /// <param name="context">The context to set; null for the caller's.</param>
    internal ContextScope(ExecutionContext? context)
    {
        _suppressed = ExecutionContext.IsFlowSuppressed();
        if (_suppressed)
        {
            ExecutionContext.RestoreFlow();
        }

        _caller = ExecutionContext.Capture()!;
        if (context is not null)
        {
            ExecutionContext.Restore(context);
        }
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
