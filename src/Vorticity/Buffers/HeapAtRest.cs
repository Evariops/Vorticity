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
/// timer, of a process whose pause nobody waits on: that allocated little since the turn before, and holds more for nothing
/// than what lives, which is what the pause is made of.
/// <para>
/// What lives is known once a full collection has run since the process came to rest: until then what died since the one
/// before counts as living, 384 MB of the 476 a server held after its last question, and the process was left at 503 MB
/// (2026-12-27). A process that comes to rest is asked for a background one first, which pauses it next to nothing.
/// </para>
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

    // Whether a full collection has run since the process came to rest.
    private static bool s_known;

    /// <summary>A turn of the slow timer, after the registry's: asks for the collection when the process is at rest and holds enough for nothing.</summary>
    internal static void Turn()
    {
        long allocated = GC.GetTotalAllocatedBytes();
        int collections = GC.CollectionCount(GC.MaxGeneration);
        bool collected = collections != s_collections;
        long since = allocated - s_allocated;
        s_allocated = allocated;
        s_collections = collections;
        s_known = since <= RestingBytes && (s_known || collected);

        // A host that asked the collector to stay out of its way keeps it so.
        GCLatencyMode mode = GCSettings.LatencyMode;
        if (since > RestingBytes || mode is not (GCLatencyMode.Interactive or GCLatencyMode.Batch))
        {
            return;
        }

        (long live, long spare) = QueryMemoryBudget.Process.HeapNow();

        // A collector that runs none in the background would pause the process for as long as it takes to learn: what it
        // holds is taken as it tells it.
        if (!s_known && mode == GCLatencyMode.Interactive)
        {
            if (live + spare >= LeastSpareBytes)
            {
                // The sweep that follows a collection has the pool let go of what nothing took, while a background one still
                // runs: too late for it to tell those blocks from what lives.
                HeldMemory.LetGoUnused(collection: true);
                QueryMemoryBudget.Process.CollectToKnow();
            }

            return;
        }

        if (!Asks(live, spare, s_left))
        {
            return;
        }

        QueryMemoryBudget.Process.CollectAtRest();
        s_collections = GC.CollectionCount(GC.MaxGeneration);
        s_left = QueryMemoryBudget.Process.HeapNow().Spare;
    }

    /// <summary>Whether the collection is asked for of a process at rest.</summary>
    /// <param name="live">The bytes that live, as far as the process knows.</param>
    /// <param name="spare">The bytes committed past them, but for the holes of the pinned heap, which no collection gives back.</param>
    /// <param name="left">What the collection asked last left of them.</param>
    internal static bool Asks(long live, long spare, long left) =>
        live <= MostLiveBytes && spare >= live && spare - left >= LeastSpareBytes;
}
