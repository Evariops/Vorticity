using System;

namespace Vorticity.Paging;

/// <summary>
/// The work the parts of a question take their memory in: the one it is given, or one of its own, which ends with it.
/// </summary>
internal readonly struct WorkLease : IDisposable
{
    private readonly bool _isOwn;

    /// <summary>The lease of <paramref name="given"/>; of a work that begins now under the budget of <paramref name="session"/> when it is null.</summary>
    internal WorkLease(Work? given, VortexSession session)
    {
        _isOwn = given is null;
        Work = given ?? QueryMemoryBudget.Start(session);
    }

    /// <summary>The work.</summary>
    internal Work Work { get; }

    /// <summary>Ends the work, if it is the lease's own.</summary>
    public void Dispose()
    {
        if (_isOwn)
        {
            Work.Dispose();
        }
    }
}
