using System.Threading;
using System.Threading.Tasks;

namespace MustNotCompile;

/// <summary>The ways of starting work beside the caller that the library bans, each overload used once.</summary>
internal static class WorkBeside
{
    /// <summary>
    /// Every member of the pool but the one the frames <c>KeptAsyncMethodBuilder</c> keeps queue themselves with,
    /// <c>UnsafeQueueUserWorkItem(IThreadPoolWorkItem, bool)</c>, which <c>ExecutionShapeTests</c> holds to their file.
    /// </summary>
    internal static void Pool()
    {
        ThreadPool.UnsafeQueueUserWorkItem(static _ => { }, null); // expect: RS0030 "Execution.Lanes"
        ThreadPool.UnsafeQueueUserWorkItem(static (int _) => { }, 0, preferLocal: true); // expect: RS0030 "Execution.Lanes"
        ThreadPool.QueueUserWorkItem(static _ => { }); // expect: RS0030 "Execution.Lanes"
        ThreadPool.QueueUserWorkItem(static _ => { }, null); // expect: RS0030 "Execution.Lanes"
        ThreadPool.QueueUserWorkItem(static (int _) => { }, 0, preferLocal: true); // expect: RS0030 "Execution.Lanes"
    }

    internal static void PoolWaits(WaitHandle handle)
    {
        _ = ThreadPool.RegisterWaitForSingleObject(handle, static (_, _) => { }, null, 0, true); // expect: RS0030 "Execution.Lanes"
        _ = ThreadPool.RegisterWaitForSingleObject(handle, static (_, _) => { }, null, 0L, true); // expect: RS0030 "Execution.Lanes"
        _ = ThreadPool.RegisterWaitForSingleObject(handle, static (_, _) => { }, null, System.TimeSpan.Zero, true); // expect: RS0030 "Execution.Lanes"
        _ = ThreadPool.RegisterWaitForSingleObject(handle, static (_, _) => { }, null, 0u, true); // expect: RS0030 "Execution.Lanes"
        _ = ThreadPool.UnsafeRegisterWaitForSingleObject(handle, static (_, _) => { }, null, 0, true); // expect: RS0030 "Execution.Lanes"
        _ = ThreadPool.UnsafeRegisterWaitForSingleObject(handle, static (_, _) => { }, null, 0L, true); // expect: RS0030 "Execution.Lanes"
        _ = ThreadPool.UnsafeRegisterWaitForSingleObject(handle, static (_, _) => { }, null, System.TimeSpan.Zero, true); // expect: RS0030 "Execution.Lanes"
        _ = ThreadPool.UnsafeRegisterWaitForSingleObject(handle, static (_, _) => { }, null, 0u, true); // expect: RS0030 "Execution.Lanes"
    }

    internal static unsafe void PoolHandles(System.Runtime.InteropServices.SafeHandle handle)
    {
        if (System.OperatingSystem.IsWindows())
        {
            _ = ThreadPool.UnsafeQueueNativeOverlapped(null); // expect: RS0030 "Execution.Lanes"
            _ = ThreadPool.BindHandle(handle); // expect: RS0030 "IO.OverlappedReads"
            _ = ThreadPool.BindHandle(System.IntPtr.Zero); // expect: RS0030 CS0618 "ThreadPool.BindHandle(nint)"
        }
    }

    internal static void PoolSize()
    {
        _ = ThreadPool.SetMinThreads(1, 1); // expect: RS0030 "VortexSessionOptions.MaxDegreeOfParallelism"
        _ = ThreadPool.SetMaxThreads(1, 1); // expect: RS0030 "VortexSessionOptions.MaxDegreeOfParallelism"
        ThreadPool.GetMinThreads(out _, out _); // expect: RS0030 "Execution.LaneBudget"
        ThreadPool.GetMaxThreads(out _, out _); // expect: RS0030 "Execution.LaneBudget"
        ThreadPool.GetAvailableThreads(out _, out _); // expect: RS0030 "Execution.LaneBudget"
        _ = ThreadPool.ThreadCount; // expect: RS0030 "Execution.LaneBudget"
        _ = ThreadPool.PendingWorkItemCount; // expect: RS0030 "Execution.LaneBudget"
        _ = ThreadPool.CompletedWorkItemCount; // expect: RS0030 "Execution.LaneBudget"
    }

    internal static void Runs()
    {
        _ = Task.Run(static () => { }); // expect: RS0030 "Execution.Lanes"
        _ = Task.Run(static () => { }, CancellationToken.None); // expect: RS0030 "Execution.Lanes"
        _ = Task.Run(static () => 1); // expect: RS0030 "Execution.Lanes"
        _ = Task.Run(static () => 1, CancellationToken.None); // expect: RS0030 "Execution.Lanes"
        _ = Task.Run(static () => Task.CompletedTask); // expect: RS0030 "Execution.Lanes"
        _ = Task.Run(static () => Task.CompletedTask, CancellationToken.None); // expect: RS0030 "Execution.Lanes"
        _ = Task.Run(static () => Task.FromResult(1)); // expect: RS0030 "Execution.Lanes"
        _ = Task.Run(static () => Task.FromResult(1), CancellationToken.None); // expect: RS0030 "Execution.Lanes"
    }

    internal static void Factories()
    {
        _ = Task.Factory; // expect: RS0030 "Execution.Lanes"
        _ = new TaskFactory(); // expect: RS0030 "Execution.Lanes"
        _ = new TaskFactory<int>(); // expect: RS0030 "Execution.Lanes"
    }

    internal static void Loops() => Parallel.For(0, 1, static _ => { }); // expect: RS0030 "Execution.Lanes.ForAsync"

    internal static void Threads()
    {
        _ = new Thread(static () => { }); // expect: RS0030 "creates no thread"
        _ = new Thread(static () => { }, 0); // expect: RS0030 "creates no thread"
        _ = new Thread(static _ => { }); // expect: RS0030 "creates no thread"
        _ = new Thread(static _ => { }, 0); // expect: RS0030 "creates no thread"
    }
}
