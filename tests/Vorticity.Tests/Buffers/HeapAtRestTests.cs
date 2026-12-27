// The full collection asked for of a process at rest: when it allocates next to nothing, holds more for nothing than what
// lives, and what lives bounds the pause; how what lives is known; and what it gives back.
using System;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Threading;
using Vorticity.Buffers;
using Xunit;

namespace Vorticity.Tests.Buffers;

[Collection(nameof(SharedPoolCollection))]
[Trait("Category", "RunsAlone")]
public sealed class HeapAtRestTests
{
    private const long Mebibyte = 1L << 20;

    [Theory]
    [InlineData(40, 400, 0, true)]

    // Too little to give back, less than what lives, or a pause of too much that lives.
    [InlineData(10, 63, 0, false)]
    [InlineData(401, 400, 0, false)]
    [InlineData(513, 4_000, 0, false)]

    // What the collection before left, another would leave too.
    [InlineData(40, 400, 390, false)]
    [InlineData(40, 400, 330, true)]
    public void ItIsAskedForOfAProcessThatHoldsMuchForNothing(long live, long spare, long left, bool asked) =>
        Assert.Equal(asked, HeapAtRest.Asks(live * Mebibyte, spare * Mebibyte, left * Mebibyte));

    /// <summary>
    /// What died since the last full collection counts as living until another tells: a process that came to rest over it
    /// is asked for one in the background, then for the one that hands the heap back. One still at work is asked for none.
    /// </summary>
    [Fact]
    public void AProcessThatComesToRestIsMeasuredThenCollected()
    {
        if (GCSettings.LatencyMode != GCLatencyMode.Interactive)
        {
            return;
        }

        Live();
        long held = QueryMemoryBudget.Process.HeapNow().Live;
        Assert.True(held >= 256 * Mebibyte, $"{held} bytes known to live");
        long asked = QueryMemoryBudget.CollectionsAsked;
        HeapAtRest.Turn();
        Assert.Equal(asked, QueryMemoryBudget.CollectionsAsked);

        long before = GC.GetGCMemoryInfo(GCKind.Background).Index;
        HeapAtRest.Turn();
        Assert.Equal(asked + 1, QueryMemoryBudget.CollectionsAsked);
        using ManualResetEventSlim never = new ManualResetEventSlim();
        for (int wait = 0; wait < 1_000 && GC.GetGCMemoryInfo(GCKind.Background).Index == before; wait++)
        {
            never.Wait(10, TestContext.Current.CancellationToken);
        }

        HeapAtRest.Turn();
        Assert.Equal(asked + 2, QueryMemoryBudget.CollectionsAsked);
        long committed = GC.GetGCMemoryInfo(GCKind.FullBlocking).TotalCommittedBytes;
        Assert.True(committed < held / 2, $"{committed} bytes committed after the collection, {held} before");
    }

    /// <summary>Leaves behind 256 MiB that lived at the last full collection and died since.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Live()
    {
        byte[][] arrays = new byte[256][];
        for (int i = 0; i < arrays.Length; i++)
        {
            arrays[i] = new byte[Mebibyte];
        }

        GC.Collect();
        GC.KeepAlive(arrays);
    }

    /// <summary>
    /// Blocks of the pool let go are in the heap still; the collection hands them back, and is counted with those the library
    /// asked for.
    /// </summary>
    [Fact]
    public void TheCollectionHandsBackWhatThePoolLetGo()
    {
        const int Each = 32 << 20;
        BlockOwner[] blocks = new BlockOwner[8];
        for (int i = 0; i < blocks.Length; i++)
        {
            blocks[i] = MemoryAccount.Pool.Rent(TestAccount.Shared, Each, 64);
            blocks[i].WritableSpan.Fill(1);
        }

        foreach (BlockOwner block in blocks)
        {
            block.Release();
        }

        // As the registry's timer does, which tells the budget what it has the pool let go of.
        QueryMemoryBudget.Process.LetGoKept(HeldMemory.GiveBack(long.MaxValue));
        long before = QueryMemoryBudget.Process.HeapNow().Spare;
        long asked = QueryMemoryBudget.CollectionsAsked;
        Assert.True(before >= HeapAtRest.LeastSpareBytes, $"{before} bytes held for nothing");
        QueryMemoryBudget.Process.CollectAtRest();
        long after = QueryMemoryBudget.Process.HeapNow().Spare;
        Assert.Equal(asked + 1, QueryMemoryBudget.CollectionsAsked);
        Assert.True(after < HeapAtRest.LeastSpareBytes, $"{after} bytes held for nothing after a collection, {before} before");
    }

    /// <summary>A host that set a latency mode of its own is asked for no collection.</summary>
    [Fact]
    public void AHostThatKeepsTheCollectorAwayIsLeftAlone()
    {
        GCLatencyMode mode = GCSettings.LatencyMode;
        try
        {
            GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency;
            if (GCSettings.LatencyMode != GCLatencyMode.SustainedLowLatency)
            {
                return;
            }

            long asked = QueryMemoryBudget.CollectionsAsked;
            HeapAtRest.Turn();
            HeapAtRest.Turn();
            Assert.Equal(asked, QueryMemoryBudget.CollectionsAsked);
        }
        finally
        {
            GCSettings.LatencyMode = mode;
        }
    }
}
