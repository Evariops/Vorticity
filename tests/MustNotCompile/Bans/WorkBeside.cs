using System.Threading;
using System.Threading.Tasks;

namespace MustNotCompile;

/// <summary>The ways of starting work beside the caller that the library bans, each overload used once.</summary>
internal static class WorkBeside
{
    internal static void Pool()
    {
        ThreadPool.UnsafeQueueUserWorkItem(static _ => { }, null); // expect: RS0030 "Execution.Lanes"
        ThreadPool.QueueUserWorkItem(static _ => { }); // expect: RS0030 "Execution.Lanes"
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

    private sealed class Item : IThreadPoolWorkItem // expect: RS0030 "LaneCrew"
    {
        public void Execute()
        {
        }
    }
}
