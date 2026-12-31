using System;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Buffers;
using Vorticity.Paging;

namespace Vorticity.Benchmarks.Queries;

/// <summary>
/// <c>--micro churn</c>: the process's budget near its ceiling, as a host whose questions fill it. <c>--threads</c> workers
/// (8) each rent blocks of the process's pool in a room of the process's budget, a question's worth at a time
/// (<c>--hold</c> MiB, 96), from 64 KiB to 32 MiB as a scan of variants rents them, hold them a few milliseconds, give them
/// back, and start again, for <c>--seconds</c> (10). Then: the slabs made, the full collections and those the budget asked
/// for, the questions refused a block, the questions done. Run under a heap limit (DOTNET_GCHeapHardLimit) that the workers'
/// questions fill: the budget's give-backs and collections are what it measures.
/// </summary>
internal static class ChurnMicro
{
    private static readonly int[] Sizes = [64 << 10, 256 << 10, 1 << 20, 4 << 20, 8 << 20, 16 << 20, 32 << 20];

    private static int s_outOfMemory;

    internal static int Run(int threads, int holdMiB, int seconds, int largestMiB = 32)
    {
        int[] sizes = [.. Sizes.Where(s => s <= largestMiB << 20)];
        long slabs0 = Slabs.Slab.Made, asked0 = QueryMemoryBudget.CollectionsAsked;
        int gen20 = GC.CollectionCount(2);
        long questions = 0, refused = 0;
        using CancellationTokenSource stop = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        Stopwatch clock = Stopwatch.StartNew();
        Task[] workers = new Task[threads];
        for (int t = 0; t < threads; t++)
        {
            int seed = t;
            workers[t] = Task.Run(() =>
            {
                Random random = new Random(seed);
                BlockOwner?[] held = new BlockOwner?[64];
                while (!stop.IsCancellationRequested)
                {
                    using Work question = QueryMemoryBudget.Process.Engine.Begin(QueryMemoryBudget.Process.Ceiling);
                    using Room room = question.OpenRoom();
                    long bytes = 0;
                    int n = 0;
                    try
                    {
                        while (bytes < (long)holdMiB << 20 && n < held.Length)
                        {
                            int size = sizes[random.Next(sizes.Length)];
                            held[n++] = MemoryAccount.Pool.Rent(room.Account, size, 64);
                            bytes += size;
                        }

                        Interlocked.Increment(ref questions);
                        Thread.Sleep(random.Next(1, 5));

                        // The host's own short-lived garbage, as a service answering requests makes.
                        GC.KeepAlive(new byte[random.Next(1, 64) << 10]);
                    }
                    catch (VortexMemoryException)
                    {
                        Interlocked.Increment(ref refused);
                    }
                    catch (OutOfMemoryException oom)
                    {
                        if (Volatile.Read(ref s_outOfMemory) == 0)
                        {
                            Console.WriteLine("OOM at: " + string.Join(" <- ", (oom.StackTrace ?? string.Empty).Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith("at ", StringComparison.Ordinal)).Take(4).Select(l => l.Split(" in ")[0])));
                        }

                        // What the budget believed when the collector ran out: once, then the run stops.
                        if (Interlocked.Exchange(ref s_outOfMemory, 1) == 0)
                        {
                            QueryMemoryBudget process = QueryMemoryBudget.Process;
                            GCMemoryInfo gc = GC.GetGCMemoryInfo();
                            ProcessHeap.Parts parts = process.RestParts.Heap;
                            Console.WriteLine(string.Create(
                                CultureInfo.InvariantCulture,
                                $"OOM: budget ceiling {process.CeilingBytes >> 20} MiB, reserved {process.ReservedBytes >> 20}, rest {process.RestBytes >> 20} (live {parts.Live >> 20}, uncertain {parts.Uncertain >> 20}, reclaimable {parts.Reclaimable >> 20}, pinned free {parts.PinnedFree >> 20}, pending {parts.Pending >> 20}); slabs held {Slabs.HeldBytes >> 20}, pieces {Slabs.PieceBytes >> 20}, pool parked {MemoryAccount.Pool.ParkedBytes >> 20}; collector: committed {gc.TotalCommittedBytes >> 20} MiB, heap {gc.HeapSizeBytes >> 20}, poh {GC.GetGCMemoryInfo().GenerationInfo[4].SizeAfterBytes >> 20}, limit {gc.TotalAvailableMemoryBytes >> 20}; this thread held {bytes >> 20} MiB in {n} blocks"));
                        }

                        stop.Cancel();
                    }
                    finally
                    {
                        for (int i = 0; i < n; i++)
                        {
                            held[i]?.Release();
                            held[i] = null;
                        }
                    }
                }
            });
        }

        Task.WaitAll(workers);
        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"churn: {threads} threads x {holdMiB} MiB, {clock.Elapsed.TotalSeconds:F1} s, heap limit {GC.GetGCMemoryInfo().TotalAvailableMemoryBytes >> 20} MiB: {Slabs.Slab.Made - slabs0} slabs made, {GC.CollectionCount(2) - gen20} full collections, {QueryMemoryBudget.CollectionsAsked - asked0} asked, {refused} refused, {questions} questions"));
        return 0;
    }
}
