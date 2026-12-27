// The full collection asked for of a process at rest: when it allocates next to nothing, holds more for nothing than what
// lives, and what lives bounds the pause; and what it gives back.
using System;
using System.Runtime;
using Vorticity.Buffers;
using Xunit;

namespace Vorticity.Tests.Buffers;

[Collection(nameof(SharedPoolCollection))]
[Trait("Category", "RunsAlone")]
public sealed class HeapAtRestTests
{
    private const long Mebibyte = 1L << 20;

    [Theory]
    [InlineData(1, false, 40, 400, 0, true)]
    [InlineData(64, false, 40, 400, 0, true)]

    // Work under way: the collector comes by itself.
    [InlineData(65, false, 40, 400, 0, false)]
    [InlineData(1, true, 40, 400, 0, false)]

    // Too little to give back, less than what lives, or a pause of too much that lives.
    [InlineData(1, false, 10, 63, 0, false)]
    [InlineData(1, false, 401, 400, 0, false)]
    [InlineData(1, false, 513, 4_000, 0, false)]

    // What the collection before left, another would leave too.
    [InlineData(1, false, 40, 400, 390, false)]
    [InlineData(1, false, 40, 400, 330, true)]
    public void ItIsAskedForOfAProcessAtRestThatHoldsMuchForNothing(long allocated, bool collected, long live, long spare, long left, bool asked) =>
        Assert.Equal(asked, HeapAtRest.Asks(allocated * Mebibyte, collected, live * Mebibyte, spare * Mebibyte, left * Mebibyte));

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

        MemoryAccount.Pool.Trim();
        GC.Collect(0);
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
