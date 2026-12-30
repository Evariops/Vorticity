// The blocks the pools keep are the room of the next questions: one that takes blocks of other sizes has the pools let go of
// theirs before the heap holds both. In a process of its own, under a heap the runtime caps.
using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Aggregating;
using Vorticity.Buffers;
using Vorticity.Paging;
using Xunit;

namespace Vorticity.Tests.Aggregation;

public sealed class KeptBlocksGiveWayTests
{
    /// <summary>The variable that tells the process it is the child.</summary>
    private const string Child = "VORTICITY_KEPT_BLOCKS_CHILD";

    private const int Mib = 1 << 20;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task KeptBlocksGiveWayToBlocksOfOtherSizes()
    {
        ProcessStartInfo start = HostProcess.Alone(typeof(KeptBlocksGiveWayTests), nameof(SizesInTurn));
        start.Environment["DOTNET_GCHeapHardLimit"] = "0x20000000";
        start.Environment["DOTNET_gcServer"] = "0";
        start.Environment.Remove(VortexMemory.LimitVariable);
        start.Environment[Child] = "1";
        using Process child = Process.Start(start)!;
        Task<string> output = child.StandardOutput.ReadToEndAsync(Ct);
        Task<string> errors = child.StandardError.ReadToEndAsync(Ct);
        await child.WaitForExitAsync(Ct).WaitAsync(TimeSpan.FromMinutes(2), Ct);
        string said = await output + await errors;
        Assert.True(child.ExitCode == 0, said);
        Assert.Contains("ENDED", said, StringComparison.Ordinal);
    }

    /// <summary>
    /// Under a heap of 512 MiB, whose budget is seven eighths of it, 280 MiB of blocks of one size after another: each lot is
    /// granted whole, the lots before it kept no longer than they leave it room, and the heap never runs out.
    /// </summary>
    [Fact]
    public void SizesInTurn()
    {
        Assert.SkipWhen(Environment.GetEnvironmentVariable(Child) is null, "The child of KeptBlocksGiveWayToBlocksOfOtherSizes, under a capped heap.");

        using Work question = QueryMemoryBudget.Process.Engine.Begin(QueryMemoryBudget.Process.Ceiling);
        MemoryAccount memory = question.OpenRoom().Owing;
        foreach (int size in (int[])[20, 28, 40, 56, 20])
        {
            Block<byte>[] blocks = new Block<byte>[280 / size];
            for (int i = 0; i < blocks.Length; i++)
            {
                Assert.True(Blocks.TryRent(memory, size * Mib, out blocks[i]), $"block {i} of {size} MiB: {QueryMemoryBudget.Process.RestText()}, {ProcessHeap.Kept:N0} kept");
                blocks[i].AsSpan().Fill(1);
            }

            GCMemoryInfo heap = GC.GetGCMemoryInfo();
            Assert.True(heap.TotalCommittedBytes <= 512L * Mib);
            foreach (Block<byte> block in blocks)
            {
                Blocks.Return(memory, block);
            }

            Console.WriteLine($"{size} MiB: {ProcessHeap.Kept:N0} kept, {QueryMemoryBudget.CollectionsAsked} collections asked for");
        }

        Console.WriteLine("ENDED");
    }
}
