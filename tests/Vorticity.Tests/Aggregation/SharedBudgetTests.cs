using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Aggregating;
using Vorticity.Buffers;
using Xunit;

namespace Vorticity.Tests.Aggregation;

/// <summary>
/// The budgets a host shares among sessions, and the process's beneath them. They reserve against the
/// process's own budget, which every query of the process shares: they run alone.
/// </summary>
[Collection(nameof(CorePressureCollection))]
[Trait("Category", "RunsAlone")]
public sealed partial class SharedBudgetTests
{
    [Fact]
    public void TwoBudgetsWhoseCeilingsPassTheProcesssHoldUnderIt()
    {
        // Each budget's ceiling is the whole of what the process leaves its queries: together they pass
        // it, and the process's own count refuses what would pass it, whichever budget asks. A parent of
        // a fixed ceiling stands for the process: the process's own moves with what the rest of it
        // holds, and under the full suite, read while the heap held other tests' garbage, the collection
        // the process's budget runs before it refuses gave back more than a quarter of it, and the
        // second budget's reservation passed (2026-10-09).
        long ceiling = 64L << 20;
        QueryMemoryBudget process = new QueryMemoryBudget(ceiling);
        QueryMemoryBudget first = new QueryMemoryBudget(ceiling, process);
        QueryMemoryBudget second = new QueryMemoryBudget(ceiling, process);
        QueryMemory one = new QueryMemory(first);
        QueryMemory other = new QueryMemory(second);
        try
        {
            Assert.True(one.TryGrow(ceiling / 2));
            Assert.False(other.TryGrow(ceiling / 2 + (ceiling / 4)));
            Assert.Equal(0, second.ReservedBytes);
            Assert.True(other.TryGrow(ceiling / 4));
        }
        finally
        {
            one.Dispose();
            other.Dispose();
        }

        Assert.Equal(0, first.ReservedBytes);
        Assert.Equal(0, second.ReservedBytes);
        Assert.Equal(0, process.ReservedBytes);
    }

    [Fact]
    public async Task ASessionDisposedLeavesTheBudgetToTheSessionsThatShareIt()
    {
        string path = await WriteAsync(100_000, 400_000);
        try
        {
            QueryMemoryBudget budget = new QueryMemoryBudget(256L << 20);
            await using VortexSession staying = VortexSession.Create(options =>
            {
                options.MaxDegreeOfParallelism = 4;
                options.MemoryBudget = budget;
            });

            VortexSession leaving = VortexSession.Create(options => options.MemoryBudget = budget);
            await using VortexFile kept = await staying.OpenAsync(path, cancellationToken: Ct);
            VortexFile gone = await leaving.OpenAsync(path, cancellationToken: Ct);
            Assert.Equal(100_000, (await gone.Scan<Row>().GroupBy(r => r.Key).Select(g => g.Count()).ToListAsync(Ct)).Count);

            // A query of the staying session in flight, its groups held, while the other is disposed:
            // delivered whole, its reservation stays as it is while its reader waits, where parts merged
            // and built in the background would change it.
            Aggregation<long> sums = kept.Scan<Row>().GroupBy(r => r.Key).Select(g => g.Sum(x => x.Value));
            sums.Plan.CoreParted = false;
            await using ValueEnumerator<long> reading = sums.GetAsyncEnumerator(Ct);
            Assert.True(await reading.MoveNextAsync());
            long held = budget.ReservedBytes;
            Assert.True(held > 0);
            await gone.DisposeAsync();
            await leaving.DisposeAsync();
            Assert.Equal(256L << 20, budget.CeilingBytes);
            Assert.Equal(held, budget.ReservedBytes);
            int read = 1;
            while (await reading.MoveNextAsync())
            {
                read++;
            }

            Assert.Equal(100_000, read);
            await reading.DisposeAsync();
            Assert.Equal(0, budget.ReservedBytes);
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    [Fact]
    public async Task ASmallQueryBesideABigOneUnderPressureEndsAndSoDoesTheBigOne()
    {
        // A big query whose lanes' tables its budget cannot hold, and a small one beside it under the
        // same budget: the small one keeps its share, the big one ends in the core.
        string big = await WriteAsync(100_000, 1_200_000);
        string small = await WriteAsync(1_000, 50_000);
        try
        {
            (List<long> expected, long peak) = await SumsAsync(big, new QueryMemoryBudget(1L << 30));
            (List<long> few, _) = await SumsAsync(small, new QueryMemoryBudget(1L << 30));
            QueryMemoryBudget shared = new QueryMemoryBudget(peak / 10 * 7);
            Task<(List<long> Sums, long Peak)> bigger = SumsAsync(big, shared);
            Task<(List<long> Sums, long Peak)> smaller = SumsAsync(small, shared);
            Assert.Equal(few, (await smaller).Sums);
            Assert.Equal(expected, (await bigger).Sums);
            Assert.Equal(0, shared.ReservedBytes);
            Assert.Equal(0, shared.ActiveQueries);
        }
        finally
        {
            System.IO.File.Delete(big);
            System.IO.File.Delete(small);
        }
    }

    private static async Task<(List<long> Sums, long Peak)> SumsAsync(string path, QueryMemoryBudget budget)
    {
        await using VortexSession session = VortexSession.Create(options =>
        {
            options.MaxDegreeOfParallelism = 14;
            options.MemoryBudget = budget;
        });

        await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
        Aggregation<long> sums = file.Scan<Row>().With(new ScanOptions { BatchRows = 1_024 }).GroupBy(r => r.Key).OrderBy(g => g.Key).Select(g => g.Sum(x => x.Value));
        return (await sums.ToListAsync(Ct), budget.PeakBytes);
    }

    private static async Task<string> WriteAsync(int keys, int rows)
    {
        Row[] data = new Row[rows];
        for (int row = 0; row < rows; row++)
        {
            data[row] = new Row((int)(((ulong)row * 0x9E37_79B9_7F4A_7C15UL >> 24) % (ulong)keys), row % 100);
        }

        string path = Path.Combine(AppContext.BaseDirectory, "shared-budget", $"shared-{Environment.ProcessId}-{Guid.NewGuid():N}.vortex");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using VortexFileWriter writer = VortexSession.Default.CreateWriter<Row>(path);
        await writer.WriteAsync<Row>(data, Ct);
        await writer.CompleteAsync(Ct);
        return path;
    }

    /// <summary>
    /// What was let go between two full collections counts with the rest of the process until the next one, never past what
    /// the heap holds: allocations told that the heap never held, 128 GiB of them whatever the machine and whatever the
    /// process holds, leave the budget what it granted before. The ceiling is judged against itself, read before, half of it
    /// at least, what the collector keeps committed between two readings moving it by some hundreds of megabytes.
    /// </summary>
    [Fact]
    public void WhatWasLetGoNeverCountsPastWhatTheHeapHolds()
    {
        QueryMemoryBudget process = new QueryMemoryBudget(64L << 30, process: null);
        GC.Collect(0, GCCollectionMode.Forced, blocking: true);
        Assert.True(process.CanReserve(1));
        long before = process.CeilingBytes;
        LetGo128();
        GC.Collect(0, GCCollectionMode.Forced, blocking: true);
        Assert.True(process.CanReserve(64 * 1024), $"{process.CeilingBytes:N0} bytes left to the queries, {before:N0} before");
        Assert.True(process.CeilingBytes >= before / 2, $"{process.CeilingBytes:N0} bytes left to the queries, {before:N0} before");
    }

    /// <summary>
    /// Nor with no collection since, nor while a background one runs, whose memory the collector tells once it ends: under
    /// way or over by the time the budget is asked, it grants what it granted before.
    /// </summary>
    [Fact]
    public void WhatWasLetGoIsBoundedBeforeACollectionTellsIt()
    {
        object[] held = new object[4_000_000];
        for (int i = 0; i < held.Length; i++)
        {
            held[i] = new object();
        }

        QueryMemoryBudget process = new QueryMemoryBudget(64L << 30, process: null);
        GC.Collect(0, GCCollectionMode.Forced, blocking: true);
        Assert.True(process.CanReserve(1));
        long before = process.CeilingBytes;
        for (int turn = 0; turn < 5; turn++)
        {
            LetGo128();
            GC.Collect(2, GCCollectionMode.Forced, blocking: false);
            Assert.True(process.CanReserve(64 * 1024), $"{process.CeilingBytes:N0} bytes left to the queries, {before:N0} before");
            Assert.True(process.CeilingBytes >= before / 2, $"{process.CeilingBytes:N0} bytes left to the queries, {before:N0} before");
        }

        GC.KeepAlive(held);
    }

    private static void LetGo128()
    {
        for (int i = 0; i < 128; i++)
        {
            ProcessHeap.Allocated(1L << 30);
            ProcessHeap.LetGo(1L << 30);
        }
    }

    /// <summary>
    /// Blocks a question gives back and takes again leave the budget the room it had, however many times they come and go, a
    /// collection between or none: the heap holds them all the while. Each return counted as let go, a question of 200 MB
    /// asked thirty times left the process's budget 6 GB less, and the next ones kept to the way they have for want of room.
    /// Judged on the process's heap alone: what the machine's other programs take meanwhile is none of it.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BlocksThatComeAndGoLeaveTheBudgetItsRoom(bool collects)
    {
        const int Bytes = 64 << 20;
        QueryMemoryBudget process = QueryMemoryBudget.Process;
        using QueryMemory memory = new QueryMemory(process);

        // What the tests before left in the pools goes first: let go of meanwhile, it is garbage the rest counts until a
        // collection takes it, and none of this test's blocks.
        MemoryAccount.Pool.Trim();
        Blocks.Trim();
        Assert.True(Blocks.TryRent(memory, Bytes, out Block<byte> block));
        Blocks.Return(memory, block);
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);
        Assert.True(process.CanReserve(1));
        long before = process.RestParts.Heap.Rest;
        for (int i = 0; i < 64; i++)
        {
            Assert.True(Blocks.TryRent(memory, Bytes, out block));
            if (collects && i % 16 == 0)
            {
                GC.Collect(i % 32 == 0 ? 0 : 1, GCCollectionMode.Forced, blocking: true);
            }

            Blocks.Return(memory, block);
        }

        Assert.True(process.CanReserve(1));
        long after = process.RestParts.Heap.Rest;
        Assert.True(after <= before + (2L * Bytes), $"{after:N0} bytes the rest's, {before:N0} before: {process.RestParts}");
    }

    /// <summary>What the pools keep is room for the next question, which takes it as it is: the budget grants as much with it as before it was allocated.</summary>
    [Fact]
    public void WhatThePoolsKeepIsRoom()
    {
        const int Bytes = 48 << 20;
        const int Count = 12;
        QueryMemoryBudget process = QueryMemoryBudget.Process;
        using QueryMemory memory = new QueryMemory(process);
        MemoryAccount.Pool.Trim();
        Blocks.Trim();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);
        Assert.True(process.CanReserve(1));
        long before = process.RestParts.Heap.Rest;
        Block<byte>[] blocks = new Block<byte>[Count];
        for (int i = 0; i < Count; i++)
        {
            Assert.True(Blocks.TryRent(memory, Bytes, out blocks[i]));
        }

        foreach (Block<byte> block in blocks)
        {
            Blocks.Return(memory, block);
        }

        Assert.True(ProcessHeap.Kept >= (long)Bytes * Count);
        Assert.True(process.CanReserve(1));
        long after = process.RestParts.Heap.Rest;
        Assert.True(after <= before + (4L * Bytes), $"{after:N0} bytes the rest's, {before:N0} before: {process.RestParts}");
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [VortexRecord]
    public partial record struct Row(int Key, long Value);
}
