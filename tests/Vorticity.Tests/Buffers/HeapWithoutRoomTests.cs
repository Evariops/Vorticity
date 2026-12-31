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

public sealed partial class HeapWithoutRoomTests
{
    /// <summary>The variable that tells the process it is the child.</summary>
    private const string Child = "VORTICITY_HEAP_WITHOUT_ROOM_CHILD";

    private const int Mib = 1 << 20;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(nameof(WhatThePoolKeepsGoesFirst))]
    [InlineData(nameof(ABlockWithNoRoomIsRefused))]
    [InlineData(nameof(AQuestionGoesToDiskWhereTheHeapHasNoRoom))]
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
        using TestMemory memory = new TestMemory(Budgets.Of(4L << 30, process: null));
        long before = memory.Held;

        // A table that its budget has room for, and the heap has not.
        TableArrays account = new TableArrays(memory.Space);
        VortexMemoryException refused = Assert.Throws<VortexMemoryException>(() => account.Rent<byte>(filled * Mib, zeroed: false));
        Assert.IsType<OutOfMemoryException>(refused.InnerException);
        account.LetGo();
        Assert.Equal(before, memory.Held);
        Assert.False(Blocks.TryRent(memory.Account, filled * Mib, out Block<byte> none));
        Assert.True(none.IsEmpty);
        Assert.Equal(before, memory.Held);
        Assert.True(Blocks.TryRent(memory.Account, 8 * Mib, out Block<byte> some));
        Blocks.Return(memory.Account, some);
        GC.KeepAlive(blocks);
        Console.WriteLine($"ENDED {filled} MiB");
    }

    /// <summary>
    /// A sort and a group by whose budget has room for all of them, in a heap that has not: their states go to disk, as they would
    /// for want of a budget, and both answer.
    /// </summary>
    [Fact]
    public async Task AQuestionGoesToDiskWhereTheHeapHasNoRoom()
    {
        SkipUnlessChild();
        const int Count = 6_000_000;
        const long Odd = unchecked((long)0x9E37_79B9_7F4A_7C15UL);
        string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"vorticity-heap-{Guid.NewGuid():N}.vortex");
        try
        {
            await using VortexSession session = VortexSession.Create(options =>
            {
                options.MemoryBudget = Budgets.Of(16L << 30, process: null);
                options.MaxDegreeOfParallelism = 2;
            });
            await using (VortexFileWriter writer = session.CreateWriter<Pair>(path))
            {
                Pair[] rows = new Pair[100_000];
                for (int from = 0; from < Count; from += rows.Length)
                {
                    for (int i = 0; i < rows.Length; i++)
                    {
                        rows[i] = new Pair(unchecked((from + i) * Odd), from + i);
                    }

                    await writer.WriteAsync<Pair>(rows, Ct);
                }

                await writer.CompleteAsync(Ct);
            }

            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            (long met, long last, long sum) = (0, long.MinValue, 0);
            await foreach (Pair row in file.Scan<Pair>().Select(r => (r.Key, r.Value)).As<Pair>().OrderBy(r => r.Key).ToRecordsAsync(Ct))
            {
                Assert.True(row.Key > last);
                last = row.Key;
                sum += row.Value;
                met++;
            }

            Assert.Equal((Count, (long)Count * (Count - 1) / 2), (met, sum));
            Assert.Equal(Count, await file.Scan<Pair>().GroupBy(r => r.Key).Select(g => (g.Key, g.Sum(r => r.Value))).As<Pair>().CountAsync(Ct));
            Console.WriteLine($"ENDED {met} rows");
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    [VortexRecord]
    public partial record struct Pair(long Key, long Value);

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
