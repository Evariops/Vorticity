using System;
using System.Runtime;

namespace Vorticity.Buffers;

/// <summary>
/// The collection a process at rest never comes to: the memory kept that the registry lets go of (<see cref="HeldMemory"/>)
/// leaves the process with a full collection, and a process that allocates next to nothing runs none.
/// </summary>
/// <remarks>
/// A server of a day of traces, asked 160 questions by two users, held 598 MB resident a minute after the last one, of which
/// 37 MB lived; one collection paused it 19 ms and left it 140 MB (2026-12-27). A background collection left 526 MB: only one
/// that compacts aggressively hands the collector's free regions back. So one is asked for, at a turn of the registry's slow
/// timer, of a process whose pause nobody waits on: that allocated little since the turn before, ran no full collection in it,
/// and holds more for nothing than what lives, which is what the pause is made of.
/// </remarks>
internal static class HeapAtRest
{
    /// <summary>The least a collection is asked for.</summary>
    internal const long LeastSpareBytes = 64L << 20;

    /// <summary>What a process at rest allocates between two turns of the slow timer at most: past it, the collector comes by itself.</summary>
    internal const long RestingBytes = 64L << 20;

    /// <summary>The most that lives in a heap collected at rest: what bounds the pause, whatever else the process holds.</summary>
    internal const long MostLiveBytes = 512L << 20;

    // What the turn before read, by the slow timer alone: the bytes allocated and the full collections run since the process
    // started, and what the collection asked last left committed for nothing, which another would leave as well.
    private static long s_allocated;
    private static int s_collections = -1;
    private static long s_left;

    /// <summary>A turn of the slow timer, after the registry's: asks for the collection when the process is at rest and holds enough for nothing.</summary>
    internal static void Turn()
    {
        long allocated = GC.GetTotalAllocatedBytes();
        int collections = GC.CollectionCount(GC.MaxGeneration);
        bool collected = collections != s_collections;
        long since = allocated - s_allocated;
        s_allocated = allocated;
        s_collections = collections;

        // A host that asked the collector to stay out of its way keeps it so.
        if (GCSettings.LatencyMode is not (GCLatencyMode.Interactive or GCLatencyMode.Batch))
        {
            return;
        }

        (long live, long spare) = QueryMemoryBudget.Process.HeapNow();
        if (!Asks(since, collected, live, spare, s_left))
        {
            return;
        }

        QueryMemoryBudget.Process.CollectAtRest();
        s_collections = GC.CollectionCount(GC.MaxGeneration);
        s_left = QueryMemoryBudget.Process.HeapNow().Spare;
    }

    /// <summary>Whether a collection is asked for.</summary>
    /// <param name="allocated">The bytes allocated since the turn before.</param>
    /// <param name="collected">Whether a full collection ran since the turn before.</param>
    /// <param name="live">The bytes that live, as far as the process knows.</param>
    /// <param name="spare">The bytes committed past them, but for the holes of the pinned heap, which no collection gives back.</param>
    /// <param name="left">What the collection asked last left of them.</param>
    internal static bool Asks(long allocated, bool collected, long live, long spare, long left) =>
        !collected && allocated <= RestingBytes && live <= MostLiveBytes && spare >= live && spare - left >= LeastSpareBytes;
}
