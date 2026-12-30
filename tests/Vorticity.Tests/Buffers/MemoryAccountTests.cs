using Vorticity.Buffers;
using Vorticity.Paging;
using Xunit;

namespace Vorticity.Tests.Buffers;

/// <summary>
/// A rent of the pool names its account: the block's capacity is counted there from the rent until its last holder gives it
/// back, a refusal throws, and a room that ends gives back what its blocks hold whatever comes back after.
/// </summary>
public sealed class MemoryAccountTests
{
    [Fact]
    public void ARentCountsItsCapacityUntilItsLastHolderGivesItBack()
    {
        BlockPool pool = new BlockPool(maxPerBucket: 4);
        TestAccount account = new TestAccount();

        // A block is 4 KiB at least: its capacity is what counts, not the length asked for.
        BlockOwner block = pool.Rent(account, 1000, 64);
        Assert.Equal(block.Capacity, account.Held);
        Assert.Equal(4096, account.Held);

        SegmentOwner held = block.Retain();
        block.Release();
        Assert.Equal(4096, account.Held);

        held.Release();
        Assert.Equal(0, account.Held);
        Assert.Equal(1, pool.ParkedCount(1000));
    }

    [Fact]
    public void ARefusedRentThrowsAndTakesNothingFromThePool()
    {
        BlockPool pool = new BlockPool(maxPerBucket: 4);
        pool.Rent(MemoryAccount.Kept, 4096, 64).Release();
        Refusing account = new Refusing();

        // The account is asked before the pool gives out a block: the block parked stays parked, and none is made.
        VortexMemoryException refused = Assert.Throws<VortexMemoryException>(() => pool.Rent(account, 4096, 64));
        Assert.Contains("4,096", refused.Message, System.StringComparison.Ordinal);
        Assert.Equal(1, pool.ParkedCount(4096));
    }

    [Fact]
    public void ARoomClosedGivesBackWhatItsBlocksHoldAndIgnoresThemAfter()
    {
        QueryMemoryBudget budget = Budgets.Of(64 << 10);
        using Work work = budget.Engine.Begin(budget.Ceiling);
        Room room = work.OpenRoom();
        BlockPool pool = new BlockPool(maxPerBucket: 4);

        // In whole pages, of a kibibyte here.
        BlockOwner first = pool.Rent(room.Account, 4096, 64);
        BlockOwner second = pool.Rent(room.Account, 8192, 64);
        Assert.Equal(4096 + 8192, room.Out);
        Assert.Equal(4096 + 8192, budget.ReservedBytes);

        // All but a page, kept for the next block.
        first.Release();
        Assert.Equal(8192, room.Out);
        Assert.Equal(8192 + 1024, budget.ReservedBytes);

        // The room ends while a caller still holds a block: everything goes back, and the block's return later is ignored.
        room.Dispose();
        Assert.Equal(0, budget.ReservedBytes);
        second.Release();
        Assert.Equal(0, budget.ReservedBytes);

        // A block rented after the end is the caller's alone, counted nowhere.
        BlockOwner late = pool.Rent(room.Account, 4096, 64);
        Assert.Equal(0, budget.ReservedBytes);
        late.Release();
        Assert.Equal(0, budget.ReservedBytes);
    }

    /// <summary>
    /// The pool a pipe rents from lends every byte of the block its account counts, refuses a size below -1 or past its
    /// longest block as a memory pool does, and gives the account back the whole block.
    /// </summary>
    [Fact]
    public void APipesPoolLendsTheWholeBlockItsAccountCounts()
    {
        TestAccount account = new TestAccount();
        AccountMemoryPool pool = new AccountMemoryPool(account);
        using (System.Buffers.IMemoryOwner<byte> lease = pool.Rent(5000))
        {
            Assert.Equal(8192, lease.Memory.Length);
            Assert.Equal(8192, account.Held);
            Assert.Equal(8192, pool.Rented);
        }

        Assert.Equal(0, account.Held);
        Assert.Throws<System.ArgumentOutOfRangeException>(() => pool.Rent(-2));
        Assert.Throws<System.ArgumentOutOfRangeException>(() => pool.Rent(pool.MaxBufferSize + 1));
        Assert.Equal(0, account.Held);
    }

    /// <summary>An account that refuses every rent.</summary>
    private sealed class Refusing : MemoryAccount
    {
        internal override bool TryTake(long bytes) => false;

        internal override void Give(long bytes) => Assert.Fail("Nothing was taken.");

        internal override VortexMemoryException Refused(long bytes) =>
            new VortexMemoryException(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"Refused {bytes:N0} bytes."));
    }
}
