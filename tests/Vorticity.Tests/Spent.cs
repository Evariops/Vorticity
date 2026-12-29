using System;
using System.Diagnostics;
using System.Globalization;
using System.Threading;

namespace Vorticity.Tests;

/// <summary>
/// What the process spent since a test began, told by one that took long: a time alone does not say whether the processor,
/// the collector, the hand-overs between threads or a wait took it, and the machine it was slow on is gone by the time it is read.
/// </summary>
/// <remarks>The process's, whatever else ran in it meanwhile: the tests beside this one count too.</remarks>
internal readonly struct Spent
{
    private readonly long _started = Stopwatch.GetTimestamp();
    private readonly TimeSpan _user = Environment.CpuUsage.UserTime;
    private readonly TimeSpan _system = Environment.CpuUsage.PrivilegedTime;
    private readonly TimeSpan _paused = GC.GetTotalPauseDuration();
    private readonly int _young = GC.CollectionCount(0);
    private readonly int _full = GC.CollectionCount(2);
    private readonly long _asked = QueryMemoryBudget.CollectionsAsked;
    private readonly long _items = ThreadPool.CompletedWorkItemCount;
    private readonly long _contended = Monitor.LockContentionCount;

    public Spent()
    {
    }

    /// <summary>The time since the test began.</summary>
    internal TimeSpan Elapsed => Stopwatch.GetElapsedTime(_started);

    public override string ToString()
    {
        Environment.ProcessCpuUsage cpu = Environment.CpuUsage;
        GCMemoryInfo heap = GC.GetGCMemoryInfo();
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{Elapsed.TotalSeconds:F1} s on {Environment.ProcessorCount} cores: {(cpu.UserTime - _user).TotalSeconds:F1} s of processor, {(cpu.PrivilegedTime - _system).TotalSeconds:F1} s in the system, {(GC.GetTotalPauseDuration() - _paused).TotalSeconds:F1} s paused by {GC.CollectionCount(0) - _young} collections, {GC.CollectionCount(2) - _full} full, {QueryMemoryBudget.CollectionsAsked - _asked} asked for; {ThreadPool.CompletedWorkItemCount - _items} work items on {ThreadPool.ThreadCount} threads, {ThreadPool.PendingWorkItemCount} pending, {Monitor.LockContentionCount - _contended} locks contended; {heap.TotalCommittedBytes >> 20} MiB committed of {QueryMemoryBudget.ProcessLimit() >> 20}, {QueryMemoryBudget.Process.ReservedBytes >> 20} reserved, the rest {QueryMemoryBudget.Process.RestText()}");
    }
}
