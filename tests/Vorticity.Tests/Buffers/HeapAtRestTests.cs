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

    private BlockOwner[] _rented = [];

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
    /// is asked for one in the background, then for the one that hands the heap back, with the blocks its last work gave back
    /// to the pool. One still at work is asked for none.
    /// </summary>
    [Fact]
    public void AProcessThatComesToRestIsMeasuredThenCollected()
    {
        if (GCSettings.LatencyMode != GCLatencyMode.Interactive)
        {
            return;
        }

        // A process where more lives than the test leaves behind is asked for none, whoever holds it. The pool gives back first
        // what the tests before left it, which it keeps past a collection or two.
        _ = HeldMemory.GiveBack(long.MaxValue);
        long others = GC.GetTotalMemory(forceFullCollection: true);
        Assert.True(others <= 256 * Mebibyte, $"{others} bytes live before the test, which the tests before hold");
        Work();
        long held = QueryMemoryBudget.Process.HeapNow().Live;
        Assert.True(held >= 384 * Mebibyte, $"{held} bytes known to live");
        long asked = QueryMemoryBudget.CollectionsAsked;
        Turn();
        Assert.Equal(asked, QueryMemoryBudget.CollectionsAsked);

        End();
        long before = GC.GetGCMemoryInfo(GCKind.Background).Index;
        Turn();
        Assert.Equal(asked + 1, QueryMemoryBudget.CollectionsAsked);
        using ManualResetEventSlim never = new ManualResetEventSlim();
        for (int wait = 0; wait < 1_000 && GC.GetGCMemoryInfo(GCKind.Background).Index == before; wait++)
        {
            never.Wait(10, TestContext.Current.CancellationToken);
        }

        Turn();
        Assert.Equal(asked + 2, QueryMemoryBudget.CollectionsAsked);
        long committed = GC.GetGCMemoryInfo(GCKind.FullBlocking).TotalCommittedBytes;
        Assert.True(held - committed >= 256 * Mebibyte, $"{committed} bytes committed after the collection, {held} known to live before");
    }

    /// <summary>A turn of the registry's slow timer.</summary>
    private static void Turn()
    {
        HeldMemory.LetGoUnused(collection: false);
        HeapAtRest.Turn();
    }

    /// <summary>Blocks of 32 MiB rented from the process's pool.</summary>
    private static BlockOwner[] Rent(int count)
    {
        BlockOwner[] blocks = new BlockOwner[count];
        for (int i = 0; i < blocks.Length; i++)
        {
            blocks[i] = MemoryAccount.Pool.Rent(TestAccount.Shared, 32 << 20, 64);
            blocks[i].WritableSpan.Fill(1);
        }

        return blocks;
    }

    /// <summary>
    /// Rents 256 MiB of blocks, which it holds, and leaves behind 128 MiB that lived at the last full collection and died
    /// since. Its locals are gone once it returns, as those of the test itself are not in code that is not optimised.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Work()
    {
        _rented = Rent(8);
        byte[][] arrays = new byte[128][];
        for (int i = 0; i < arrays.Length; i++)
        {
            arrays[i] = new byte[Mebibyte];
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.KeepAlive(arrays);
    }

    /// <summary>Gives the blocks back to the pool, which keeps them.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void End()
    {
        foreach (BlockOwner block in _rented)
        {
            block.Release();
        }

        _rented = [];
    }

    /// <summary>
    /// Blocks of the pool let go are in the heap still; the collection hands them back, and is counted with those the library
    /// asked for.
    /// </summary>
    [Fact]
    public void TheCollectionHandsBackWhatThePoolLetGo()
    {
        // A collection sees the blocks live, and nothing reads it before they are let go: they count as let go since it.
        BlockOwner[] blocks = Rent(8);
        GC.Collect();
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
