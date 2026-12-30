// The shape of the execution, made executable where the compiler cannot hold it.
//
// What starts work beside its caller by hand, a work item of the pool, a task run, a parallel loop, a thread, is banned
// outright (BannedSymbols.txt, proven by tests/MustNotCompile/Bans). What the bans cannot say is held here, on the lines of
// code of `src`, never in comments, the way `PerRowDispatchTests` reads them: one source of waits written by hand
// (`LaneSignal`), one work item of the pool (the frames `KeptAsyncMethodBuilder` keeps, with the one member of the pool's
// the bans leave open), the ways of leaving the caller's thread and of entering a lane written in `src/Vorticity/Execution`
// alone, and the callers that take a lane to hand it over named one by one.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Xunit;

namespace Vorticity.Tests.Execution;

/// <summary>Holds what the execution writes in one place, where the compiler cannot.</summary>
public sealed partial class ExecutionShapeTests
{
    private const string Execution = "Vorticity/Execution/";

    /// <summary>A class or struct that implements a source of waits by hand.</summary>
    [GeneratedRegex(@"\b(class|struct)\b[^{;]*:[^{;]*\bIValueTaskSource\b")]
    private static partial Regex WaitSource();

    /// <summary>A way of leaving the caller's thread for the pool.</summary>
    [GeneratedRegex(@"ConfigureAwaitOptions\.ForceYielding|Task\.Yield\(")]
    private static partial Regex Leaving();

    /// <summary>A work item of the pool, or the one member of the pool's that queues one.</summary>
    [GeneratedRegex(@"\bIThreadPoolWorkItem\b|\bUnsafeQueueUserWorkItem\(")]
    private static partial Regex PoolWorkItem();

    /// <summary>A lane of the session's entered directly.</summary>
    [GeneratedRegex(@"\.TryEnter\(out ")]
    private static partial Regex LaneEntered();

    /// <summary>A lane taken by a caller to hand over to work beside it.</summary>
    [GeneratedRegex(@"\bLanes\.(TryTake|Take)\(|\.Lane\.TryEnter\(")]
    private static partial Regex LaneHandedOver();

    /// <summary>
    /// One class of the library writes a source of waits by hand: <c>LaneSignal</c>, which every other wait uses. The frames
    /// <c>KeptAsyncMethodBuilder</c> keeps implement the same interface and wait for nothing: a frame is what an async method
    /// suspended on any wait is, kept for the process because the runtime's pooled frames are lost when the wait ends on
    /// another thread, as a wait that resumes its waiter on the pool always does.
    /// </summary>
    [Fact]
    public void OneClassImplementsASourceOfWaits() =>
        Assert.Equal(["Vorticity/Execution/KeptAsyncMethodBuilder.cs", "Vorticity/Execution/LaneSignal.cs"], Files(WaitSource()));

    /// <summary>
    /// Only the execution leaves its caller's thread for the pool (<c>Lanes.Leave</c>, <c>Lanes.LeaveFromTask</c>,
    /// <c>Lanes.YieldBehind</c>).
    /// </summary>
    [Fact]
    public void OnlyTheExecutionLeavesItsCallersThread() =>
        Assert.All(Files(Leaving()), file => Assert.StartsWith(Execution, file, StringComparison.Ordinal));

    /// <summary>
    /// One file writes a work item of the pool and queues it: <c>KeptAsyncMethodBuilder</c>, whose frames resume on the pool
    /// as the runtime's own do, with nothing made around them. Every other wait that resumes such a frame on the pool wraps
    /// it in a work item of its own; <c>BannedSymbols.txt</c> leaves that one member of the pool's open, and this, not the
    /// bans, holds it to the frames.
    /// </summary>
    [Fact]
    public void OneFileQueuesAWorkItemOnThePool() =>
        Assert.Equal(["Vorticity/Execution/KeptAsyncMethodBuilder.cs"], Files(PoolWorkItem()));

    /// <summary>
    /// Only the execution enters a lane of the session's directly: a crew's loop as it wakes, a helper as it starts, and the
    /// calls that take one for a caller to hand over.
    /// </summary>
    [Fact]
    public void OnlyTheExecutionEntersALane() =>
        Assert.All(Files(LaneEntered()), file => Assert.StartsWith(Execution, file, StringComparison.Ordinal));

    /// <summary>
    /// The callers that take a lane to hand it over to the work they start beside them (<c>Lanes.RunOnAsync</c>), the one
    /// exception to a helper taking its own as it starts: these eight, so that a ninth is a decision a review sees.
    /// </summary>
    [Fact]
    public void TheCallersThatHandALaneOverAreThese() =>
        Assert.Equal(
            [
                "Vorticity.Dataset/SlicedMerge.cs",
                "Vorticity/Aggregation/AggregationEngine.cs",
                "Vorticity/Aggregation/GrowthReads.cs",
                "Vorticity/Scan/BatchAsyncEnumerable.cs",
                "Vorticity/Scan/KeyOrderedBatches.cs",
                "Vorticity/Scan/UnionScanSource.cs",
                "Vorticity/Vortex/Writing/KeyIndexBuilder.cs",
                "Vorticity/Vortex/Writing/VortexFileWriter.cs",
            ],
            Files(LaneHandedOver()).Where(file => !file.StartsWith(Execution, StringComparison.Ordinal)).ToArray());

    /// <summary>The files of <c>src</c> with a line of code <paramref name="pattern"/> matches, relative to <c>src</c>, in order.</summary>
    internal static string[] Files(Regex pattern)
    {
        string sources = Sources();
        List<string> found = [];
        foreach (string path in Directory.EnumerateFiles(sources, "*.cs", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(sources, path).Replace('\\', '/');
            if (relative.Contains("/bin/", StringComparison.Ordinal) || relative.Contains("/obj/", StringComparison.Ordinal))
            {
                continue;
            }

            foreach (string line in System.IO.File.ReadLines(path))
            {
                string text = line.TrimStart();
                if (text.StartsWith("//", StringComparison.Ordinal) || text.StartsWith('*') || text.StartsWith("/*", StringComparison.Ordinal))
                {
                    continue;
                }

                if (pattern.IsMatch(line))
                {
                    found.Add(relative);
                    break;
                }
            }
        }

        return [.. found.Order(StringComparer.Ordinal)];
    }

    // `src`, found by walking up from this source file rather than from the output directory.
    private static string Sources([CallerFilePath] string thisFile = "")
    {
        DirectoryInfo? dir = new FileInfo(thisFile).Directory;
        while (dir is not null)
        {
            string candidate = Path.Combine(dir.FullName, "src");
            if (Directory.Exists(Path.Combine(candidate, "Vorticity", "Execution")))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate src above '" + thisFile + "'.");
    }
}
