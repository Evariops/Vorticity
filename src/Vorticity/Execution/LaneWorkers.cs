using System.Threading;

namespace Vorticity.Execution;

/// <summary>What the Parquet read still queues on the pool by hand, until its pages and fields run on a crew.</summary>
internal static class LaneWorkers
{
    /// <summary>
    /// Queues <paramref name="work"/> for the pool, a work item of its own that runs on a lane of the session's its owner
    /// took for it: <paramref name="here"/>, on the calling thread's own queue, which runs it next with its data in cache.
    /// </summary>
    internal static void Queue(IThreadPoolWorkItem work, bool here) => ThreadPool.UnsafeQueueUserWorkItem(work, preferLocal: here);
}
