// A heap that has no room for an array the budget granted: the blocks the pool keeps go first, then the rent is refused as the
// budget refuses, and counted nowhere. In a process of its own, whose collector has few addresses to lay its heap in: the
// library knows nothing of it, as it knows nothing of the addresses a 32-bit process has left in one piece.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Aggregating;
using Vorticity.Buffers;
using Xunit;

namespace Vorticity.Tests.Buffers;

public sealed class HeapWithoutRoomTests
{
    /// <summary>The variable that tells the process it is the child.</summary>
    private const string Child = "VORTICITY_HEAP_WITHOUT_ROOM_CHILD";

    private const int Mib = 1 << 20;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(nameof(WhatThePoolKeepsGoesFirst))]
    [InlineData(nameof(ABlockWithNoRoomIsRefused))]
    public async Task AHeapWithoutRoomGivesWay(string child)
    {
        ProcessStartInfo start = HostProcess.Alone(typeof(HeapWithoutRoomTests), child);
        start.Environment["DOTNET_gcServer"] = "0";
        start.Environment["DOTNET_GCRegionRange"] = "0x20000000";
        start.Environment.Remove(VortexMemory.LimitVariable);
        start.Environment[Child] = "1";
        using Process process = Process.Start(start)!;
        Task<string> output = process.StandardOutput.ReadToEndAsync(Ct);
        Task<string> errors = process.StandardError.ReadToEndAsync(Ct);
        await process.WaitForExitAsync(Ct).WaitAsync(TimeSpan.FromMinutes(2), Ct);
        string said = await output + await errors;
        Assert.True(process.ExitCode == 0, said);
        Assert.Contains("ENDED", said, StringComparison.Ordinal);
    }

    [Fact]
    public void WhatThePoolKeepsGoesFirst()
    {
        SkipUnlessChild();
        int filled = Fill(out List<Block<byte>> blocks);
        foreach (Block<byte> block in blocks)
        {
            Blocks.Return(block);
        }

        blocks.Clear();

        // The pool keeps all that fills the heap, and none of it serves a block of another size.
        Blocks.Return(Blocks.Rent<byte>(40 * Mib));
        Console.WriteLine($"ENDED {filled} MiB");
    }

    [Fact]
    public void ABlockWithNoRoomIsRefused()
    {
        SkipUnlessChild();
        int filled = Fill(out List<Block<byte>> blocks);

        // Room for all but the block: half of what filled the heap, the whole of it asked at once.
        for (int i = blocks.Count - 1; i >= 0; i -= 2)
        {
            Blocks.Return(blocks[i]);
            blocks.RemoveAt(i);
        }

        Blocks.Trim();
        using QueryMemory memory = new QueryMemory(new QueryMemoryBudget(4L << 30));
        long before = memory.Held;

        // A piece of work that may start again asks for the whole budget, which sends it to smaller parts or to wait for its
        // turn alone; one that goes past its budget already fails.
        foreach (bool past in new[] { false, true })
        {
            TableArrays account = new TableArrays(memory) { Overdraws = past };
            VortexMemoryException refused = Assert.Throws<VortexMemoryException>(() => account.Rent<byte>(filled * Mib, zeroed: false));
            Assert.IsType<OutOfMemoryException>(refused.InnerException);
            Assert.Equal(past ? 0 : memory.Ceiling, refused.Asked);
            Assert.Equal((long)filled * Mib, account.Refused);
            account.LetGo();
            Assert.Equal(before, memory.Held);
        }

        Assert.Equal(0, Assert.Throws<VortexMemoryException>(() => Blocks.Rent<byte>(memory, filled * Mib, "sort")).Asked);
        Assert.Equal(before, memory.Held);
        Assert.False(Blocks.TryRent(memory, filled * Mib, out Block<byte> none));
        Assert.True(none.IsEmpty);
        Assert.Equal(before, memory.Held);
        Blocks.Return(memory, Blocks.Rent<byte>(memory, 8 * Mib, "sort"));
        GC.KeepAlive(blocks);
        Console.WriteLine($"ENDED {filled} MiB");
    }

    /// <summary>Rents blocks until the heap has no room for one more: their MiB.</summary>
    private static int Fill(out List<Block<byte>> blocks)
    {
        const int each = 8;
        blocks = [];
        try
        {
            while (true)
            {
                blocks.Add(Blocks.Rent<byte>(each * Mib));
            }
        }
        catch (OutOfMemoryException)
        {
            return blocks.Count * each;
        }
    }

    private static void SkipUnlessChild() =>
        Assert.SkipWhen(Environment.GetEnvironmentVariable(Child) is null, "The child of AHeapWithoutRoomGivesWay, whose collector has few addresses.");
}
