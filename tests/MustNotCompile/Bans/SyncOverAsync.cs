using System;
using System.Threading;
using System.Threading.Tasks;

namespace MustNotCompile;

/// <summary>The ways of blocking on a task that the library bans, each overload used once.</summary>
internal static class SyncOverAsync
{
    internal static void Waits(Task task, Task<int> result, ValueTask<int> value)
    {
        task.Wait(); // expect: RS0030 "await the task"
        _ = task.Wait(0); // expect: RS0030 "await the task"
        _ = task.Wait(TimeSpan.Zero); // expect: RS0030 "await the task"
        task.Wait(CancellationToken.None); // expect: RS0030 "await the task"
        _ = task.Wait(0, CancellationToken.None); // expect: RS0030 "await the task"
        _ = task.Wait(TimeSpan.Zero, CancellationToken.None); // expect: RS0030 "await the task"
        _ = result.Result; // expect: RS0030 "await the task"
        _ = value.Result; // expect: RS0030 "await the value task"
        task.RunSynchronously(); // expect: RS0030 "no synchronous path"
        task.RunSynchronously(TaskScheduler.Default); // expect: RS0030 "no synchronous path"
        task.GetAwaiter().GetResult(); // expect: RS0030 "ALREADY-completed"
        _ = result.GetAwaiter().GetResult(); // expect: RS0030 "ALREADY-completed"
        new ValueTask(task).GetAwaiter().GetResult(); // expect: RS0030 "IsCompletedSuccessfully"
        _ = value.GetAwaiter().GetResult(); // expect: RS0030 "IsCompletedSuccessfully"
        Thread.Sleep(0); // expect: RS0030 "Task.Delay"
    }

    internal static void All(Task[] tasks)
    {
        Task.WaitAll(tasks); // expect: RS0030 "Task.WhenAll"
        _ = Task.WaitAll(tasks, 0); // expect: RS0030 "Task.WhenAll"
        _ = Task.WaitAll(tasks, TimeSpan.Zero); // expect: RS0030 "Task.WhenAll"
        Task.WaitAll(tasks, CancellationToken.None); // expect: RS0030 "Task.WhenAll"
        _ = Task.WaitAll(tasks, 0, CancellationToken.None); // expect: RS0030 "Task.WhenAll"
        Task.WaitAll(new ReadOnlySpan<Task>(tasks)); // expect: RS0030 "Task.WhenAll"
        Task.WaitAll((System.Collections.Generic.IEnumerable<Task>)tasks, CancellationToken.None); // expect: RS0030 "Task.WhenAll"
    }

    internal static void Any(Task[] tasks)
    {
        _ = Task.WaitAny(tasks); // expect: RS0030 "Task.WhenAny"
        _ = Task.WaitAny(tasks, 0); // expect: RS0030 "Task.WhenAny"
        _ = Task.WaitAny(tasks, TimeSpan.Zero); // expect: RS0030 "Task.WhenAny"
        _ = Task.WaitAny(tasks, CancellationToken.None); // expect: RS0030 "Task.WhenAny"
        _ = Task.WaitAny(tasks, 0, CancellationToken.None); // expect: RS0030 "Task.WhenAny"
    }
}
