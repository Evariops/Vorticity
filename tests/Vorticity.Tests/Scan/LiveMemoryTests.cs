// Whether repeated scans accumulate anything, which is a different question from what they allocate.
//
// ScanAllocationTests pins the ALLOCATION per batch at exactly one RecordBatch, and PathAllocationTests
// pins the total for six whole paths. Both count bytes handed out. Neither can see a byte that is
// handed out and never given back: an allocation ratchet is satisfied by a scan that allocates the
// same amount every time and keeps all of it.
//
// The allocation benchmarks count bytes allocated, not bytes live, so none of them measures what a
// scan keeps. This is that axis, as a test rather than a benchmark, because "does it grow" is a
// yes-or-no question and a benchmark would answer it with a mean.
//
// TWO THINGS ARE WATCHED. A scan's buffers come from BlockPool, whose parked blocks are pinned
// arrays the live heap's reading includes, but a reading in bytes has a margin a retained block or
// two would pass under. The parked count is checked alongside the live heap for that reason: it
// counts blocks, not bytes.
using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Buffers;
using Vorticity.Scanning;
using Xunit;

namespace Vorticity.Tests.Scan;

/// <summary>Repeated scans settle instead of growing.</summary>
/// <remarks>
/// Shares <see cref="AllocationCollection"/>: <see cref="MemoryAccount.Pool"/> is
/// process-global, so a neighbouring class renting from it would move the parked counts under this
/// one's feet.
/// </remarks>
[Collection(nameof(AllocationCollection))]
[Trait("Category", "RunsAlone")]
public sealed class LiveMemoryTests
{
    private const string Entry = "containers/zoned_many_zones_nulls";

    /// <summary>Scans before the first reading, to let statics and the JIT settle.</summary>
    private const int Settle = 20;

    /// <summary>Scans between the two readings.</summary>
    private const int Between = 60;

    /// <summary>
    /// Live managed bytes the second reading may exceed the first by.
    /// </summary>
    /// <remarks>
    /// Not zero, and not a ratchet on a measured value: <see cref="GC.GetTotalMemory"/> after a
    /// forced collection still includes whatever the runtime itself has settled into, and tiered
    /// recompilation continues well past twenty scans. What the number has to be small enough to
    /// catch is ACCUMULATION - anything retained per scan would add megabytes over sixty passes.
    ///
    /// The ceiling keeps a wide margin over the growth a settled run shows, because CI runs
    /// several operating systems where tiering settles differently, and no wider: a looser one
    /// would let a small per-scan leak through.
    /// </remarks>
    private const long ManagedGrowthCeiling = 64 * 1024;

    /// <summary>Parked pool blocks the second reading may exceed the first by.</summary>
    /// <remarks>
    /// A settled scan parks the same blocks pass after pass. The ceiling leaves room for a later
    /// scan to touch size classes it had never seen, which is what the assertion below is worded
    /// to allow, and no room for a leak.
    /// </remarks>
    private const int ParkedGrowthCeiling = 16;

    [Fact]
    public async Task SixtyMoreScansRetainNothing()
    {
        Decoders.EnsureRegistered();
        string path = Corpus.Path(Entry);

        for (int i = 0; i < Settle; i++)
        {
            await Scan(path);
        }

        // What is kept for each scan grows in every series of them; what the runtime or a timer of the process keeps once, in
        // one: the series that grows the least tells which.
        long grown = long.MaxValue;
        int firstParked = 0;
        int secondParked = 0;
        string report = string.Empty;
        for (int series = 0; series < 3 && grown > ManagedGrowthCeiling; series++)
        {
            long firstManaged = Live();
            firstParked = Parked();
            for (int i = 0; i < Between; i++)
            {
                await Scan(path);
            }

            long secondManaged = Live();
            secondParked = Parked();
            grown = secondManaged - firstManaged;
            report = string.Create(
                CultureInfo.InvariantCulture,
                $"LIVE MEMORY before {Between} scans: {firstManaged} B managed, {firstParked} parked blocks; after them: {secondManaged} B, {secondParked} blocks");
            Console.Out.WriteLine(report);
        }

        Assert.True(grown <= ManagedGrowthCeiling, $"live managed memory grew by {grown} B at the least over {Between} scans.\n{report}");

        // The pool's retention is bounded by its own maxPerBucket, so this cannot drift upward
        // without the pool being asked for a size class it had never seen. Equality would be too
        // strict - a later scan may touch one more class - but growth proportional to the scan count
        // is what a leak looks like, and sixty scans adding at most a handful of blocks is not that.
        Assert.True(
            secondParked - firstParked <= ParkedGrowthCeiling,
            $"the shared pool retained {secondParked - firstParked} more blocks over {Between} scans.\n{report}");
    }

    private static long Live()
    {
        GC.Collect(2, GCCollectionMode.Forced, blocking: true);
        GC.WaitForPendingFinalizers();
        return GC.GetTotalMemory(forceFullCollection: true);
    }

    /// <summary>Blocks the shared pool is holding across the size classes a scan touches.</summary>
    private static int Parked()
    {
        int total = 0;
        for (int size = 4096; size <= 1 << 22; size <<= 1)
        {
            total += MemoryAccount.Pool.ParkedCount(size);
        }

        return total;
    }

    private static async Task<long> Scan(string path)
    {
        await using VortexFile file = await VortexFile.OpenAsync(path, CancellationToken.None);
        long rows = 0;
        // One lane: how many blocks several hold at once, and so what the pool keeps, follows how they overlap.
        await foreach (RecordBatch batch in file.ScanBuilder().WithDegreeOfParallelism(1).ExecuteAsync()
            .WithCancellation(CancellationToken.None))
        {
            rows += batch.RowCount;
        }

        return rows;
    }
}
