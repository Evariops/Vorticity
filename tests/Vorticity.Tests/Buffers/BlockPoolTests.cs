using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Buffers;
using Xunit;

namespace Vorticity.Tests.Buffers;

public sealed class BlockPoolTests
{
    /// <summary>
    /// The block's base address. Pointer identity is the only honest proof that the pool reused a
    /// block rather than quietly allocating a fresh one that happens to look the same.
    /// </summary>
    internal static unsafe nint AddressOf(BlockOwner owner)
    {
        fixed (byte* pointer = owner.Buffer.Span)
        {
            return (nint)pointer;
        }
    }

    [Fact]
    public void Rent_return_rent_hands_back_the_very_same_block()
    {
        BlockPool pool = new BlockPool(maxPerBucket: 4);
        try
        {
            BlockOwner first = pool.Rent(TestAccount.Shared, 1000, 64);
            nint address = AddressOf(first);
            Assert.NotEqual(0, address);

            pool.Return(first);
            Assert.Equal(1, pool.ParkedCount(1000));

            BlockOwner second = pool.Rent(TestAccount.Shared, 1000, 64);

            Assert.Same(first, second);
            Assert.Equal(address, AddressOf(second));
            Assert.Equal(1000, second.Length);
            Assert.Equal(0, pool.ParkedCount(1000));

            pool.Return(second);
        }
        finally
        {
            pool.Trim();
        }
    }

    [Fact]
    public void A_recycled_block_comes_back_with_a_live_reference_count()
    {
        BlockPool pool = new BlockPool();
        try
        {
            BlockOwner first = pool.Rent(TestAccount.Shared, 64, 64);
            pool.Return(first);

            BlockOwner second = pool.Rent(TestAccount.Shared, 64, 64);
            Assert.Same(first, second);
            Assert.Equal(1, second.RefCount);

            // A recycled owner must accept a fresh Retain/Release cycle: its counter was reset,
            // not left at the zero that parked it.
            second.Retain();
            second.Release();
            Assert.Equal(1, second.RefCount);

            pool.Return(second);
        }
        finally
        {
            pool.Trim();
        }
    }

    [Fact]
    public void A_recycled_block_still_carries_the_previous_tenants_bytes()
    {
        // The other side of "rented memory is not zeroed": here it is observable rather than
        // merely unpromised. A caller that reads a block before filling it reads the last scan's
        // segment, and no assertion anywhere may come to depend on finding a zero.
        BlockPool pool = new BlockPool();
        try
        {
            BlockOwner first = pool.Rent(TestAccount.Shared, 64, 64);
            first.WritableSpan.Fill(0xA7);
            pool.Return(first);

            BlockOwner second = pool.Rent(TestAccount.Shared, 64, 64);
            Assert.Same(first, second);
            Assert.Equal(0xA7, second.Buffer.Span[0]);
            Assert.Equal(0xA7, second.Buffer.Span[63]);

            pool.Return(second);
        }
        finally
        {
            pool.Trim();
        }
    }

    [Fact]
    public void Sizes_in_the_same_class_share_a_block()
    {
        BlockPool pool = new BlockPool();
        try
        {
            // Everything at or below 4 KiB is one size class, so a 4096-byte read and a 1-byte
            // read are interchangeable.
            BlockOwner big = pool.Rent(TestAccount.Shared, 4096, 64);
            nint address = AddressOf(big);
            pool.Return(big);

            BlockOwner small = pool.Rent(TestAccount.Shared, 1, 8);

            Assert.Equal(address, AddressOf(small));
            Assert.Equal(1, small.Length);
            Assert.Equal(4096, small.Capacity);

            pool.Return(small);
        }
        finally
        {
            pool.Trim();
        }
    }

    [Fact]
    public void Different_size_classes_do_not_share()
    {
        BlockPool pool = new BlockPool();
        try
        {
            BlockOwner small = pool.Rent(TestAccount.Shared, 4096, 64);
            pool.Return(small);

            // 4097 rounds to 8192: a different bucket, so the parked 4 KiB block is not eligible
            // and must not be handed out with a length beyond its capacity.
            BlockOwner large = pool.Rent(TestAccount.Shared, 4097, 64);

            Assert.NotSame(small, large);
            Assert.Equal(8192, large.Capacity);
            Assert.Equal(4097, large.Length);
            Assert.Equal(1, pool.ParkedCount(4096));

            pool.Return(large);
        }
        finally
        {
            pool.Trim();
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(8)]
    [InlineData(16)]
    [InlineData(32)]
    [InlineData(64)]
    public unsafe void Every_pooled_block_is_64_byte_aligned(int alignment)
    {
        // The pool allocates at the 64-byte cap whatever the caller
        // asked for, which is what makes blocks interchangeable across size classes and what
        // makes coalesced reads preserve each segment's own alignment.
        BlockPool pool = new BlockPool();
        try
        {
            BlockOwner owner = pool.Rent(TestAccount.Shared, 500, alignment);

            Assert.Equal(VortexLimits.MaxAlignment, owner.Buffer.Alignment);
            Assert.True(owner.Buffer.IsAligned);
            Assert.True(Alignment.IsAligned((void*)AddressOf(owner), VortexLimits.MaxAlignment));

            pool.Return(owner);
        }
        finally
        {
            pool.Trim();
        }
    }

    [Fact]
    public void Requests_above_the_ceiling_bypass_the_pool()
    {
        BlockPool pool = new BlockPool(maxPooledLength: 4096, maxPerBucket: 4);
        try
        {
            BlockOwner huge = pool.Rent(TestAccount.Shared, 1_000_000, 64);

            Assert.Equal(-1, huge.BucketIndex);
            Assert.Equal(1_000_000, huge.Length);
            Assert.Equal(1_000_000, huge.Capacity);
            Assert.True(huge.Buffer.IsAligned);

            pool.Return(huge);

            // Freed outright, not retained: one outsized read must not evict the working set.
            Assert.Equal(0, pool.ParkedCount(4096));
        }
        finally
        {
            pool.Trim();
        }
    }

    [Fact]
    public void A_full_bucket_frees_the_surplus_instead_of_growing()
    {
        BlockPool pool = new BlockPool(maxPerBucket: 2);
        try
        {
            BlockOwner a = pool.Rent(TestAccount.Shared, 1000, 64);
            BlockOwner b = pool.Rent(TestAccount.Shared, 1000, 64);
            BlockOwner c = pool.Rent(TestAccount.Shared, 1000, 64);

            nint addressA = AddressOf(a);
            nint addressB = AddressOf(b);
            Assert.NotEqual(addressA, addressB);
            Assert.NotEqual(addressA, AddressOf(c));

            pool.Return(a);
            pool.Return(b);
            pool.Return(c);

            Assert.Equal(2, pool.ParkedCount(1000));

            // Exactly the two parked blocks come back; c's memory was released.
            BlockOwner first = pool.Rent(TestAccount.Shared, 1000, 64);
            BlockOwner second = pool.Rent(TestAccount.Shared, 1000, 64);
            HashSet<nint> recycled = [AddressOf(first), AddressOf(second)];

            Assert.Equal(2, recycled.Count);
            Assert.Contains(addressA, recycled);
            Assert.Contains(addressB, recycled);

            pool.Return(first);
            pool.Return(second);
        }
        finally
        {
            pool.Trim();
        }
    }

    [Fact]
    public void A_retained_block_is_not_recycled_until_the_last_reference_goes()
    {
        BlockPool pool = new BlockPool();
        try
        {
            BlockOwner owner = pool.Rent(TestAccount.Shared, 2048, 64);
            nint address = AddressOf(owner);

            owner.Retain();
            pool.Return(owner);

            // A second holder still has it: recycling here would hand live memory to another
            // batch.
            Assert.Equal(0, pool.ParkedCount(2048));
            Assert.Equal(1, owner.RefCount);

            owner.Release();
            Assert.Equal(1, pool.ParkedCount(2048));

            BlockOwner recycled = pool.Rent(TestAccount.Shared, 2048, 64);
            Assert.Equal(address, AddressOf(recycled));
            pool.Return(recycled);
        }
        finally
        {
            pool.Trim();
        }
    }

    [Fact]
    public void Releasing_to_zero_recycles_without_an_explicit_Return()
    {
        BlockPool pool = new BlockPool();
        try
        {
            BlockOwner owner = pool.Rent(TestAccount.Shared, 1024, 64);
            nint address = AddressOf(owner);

            // This is the RecordBatch path: the batch releases every buffer it borrowed on
            // Dispose and never talks to the pool directly.
            owner.Dispose();

            Assert.Equal(1, pool.ParkedCount(1024));

            BlockOwner recycled = pool.Rent(TestAccount.Shared, 1024, 64);
            Assert.Equal(address, AddressOf(recycled));
            pool.Return(recycled);
        }
        finally
        {
            pool.Trim();
        }
    }

    [Fact]
    public void Returning_the_same_block_twice_throws()
    {
        BlockPool pool = new BlockPool();
        try
        {
            BlockOwner owner = pool.Rent(TestAccount.Shared, 1024, 64);
            pool.Return(owner);

            Assert.Throws<ObjectDisposedException>(() => pool.Return(owner));
        }
        finally
        {
            pool.Trim();
        }
    }

    [Fact]
    public void Return_rejects_null() =>
        Assert.Throws<ArgumentNullException>(() => MemoryAccount.Pool.Return(null!));

    [Fact]
    public void Return_rejects_a_block_this_pool_does_not_own()
    {
        BlockPool mine = new BlockPool();
        BlockPool theirs = new BlockPool();
        try
        {
            BlockOwner foreign = theirs.Rent(TestAccount.Shared, 1024, 64);
            using BlockOwner unpooled = BlockOwner.Allocate(1024, 64);

            Assert.Throws<ArgumentException>(() => mine.Return(foreign));
            Assert.Throws<ArgumentException>(() => mine.Return(unpooled));

            theirs.Return(foreign);
        }
        finally
        {
            mine.Trim();
            theirs.Trim();
        }
    }

    [Theory]
    [InlineData(-1, 64)]
    [InlineData(int.MinValue, 64)]
    [InlineData(1024, 0)]
    [InlineData(1024, 3)]
    [InlineData(1024, 128)]
    [InlineData(1024, -64)]
    public void Rent_validates_its_arguments(int length, int alignment)
    {
        BlockPool pool = new BlockPool();
        try
        {
            Assert.Throws<VortexFormatException>(() => pool.Rent(TestAccount.Shared, length, alignment));
        }
        finally
        {
            pool.Trim();
        }
    }

    [Fact]
    public void A_zero_length_rent_is_legal()
    {
        BlockPool pool = new BlockPool();
        try
        {
            BlockOwner owner = pool.Rent(TestAccount.Shared, 0, 64);

            Assert.True(owner.Buffer.IsEmpty);
            Assert.Equal(4096, owner.Capacity);

            pool.Return(owner);
            Assert.Equal(1, pool.ParkedCount(0));
        }
        finally
        {
            pool.Trim();
        }
    }

    [Theory]
    [InlineData(4095)]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    [InlineData((1 << 30) + 1)]
    [InlineData(int.MaxValue)]
    public void The_constructor_rejects_an_impossible_ceiling(int maxPooledLength) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new BlockPool(maxPooledLength));

    [Fact]
    public void The_constructor_rejects_a_negative_bucket_size() =>
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new BlockPool(maxPerBucket: -1));

    [Fact]
    public void The_ceiling_rounds_up_to_a_power_of_two()
    {
        BlockPool pool = new BlockPool(maxPooledLength: 5000);

        Assert.Equal(8192, pool.MaxPooledLength);
        Assert.Equal(8, pool.MaxPerBucket);
    }

    [Fact]
    public void A_zero_sized_bucket_disables_retention()
    {
        BlockPool pool = new BlockPool(maxPerBucket: 0);

        BlockOwner owner = pool.Rent(TestAccount.Shared, 1024, 64);
        pool.Return(owner);

        Assert.Equal(0, pool.ParkedCount(1024));
        Assert.Throws<ObjectDisposedException>(() => owner.Retain());
    }

    [Fact]
    public void Trim_releases_every_parked_block()
    {
        BlockPool pool = new BlockPool(maxPerBucket: 4);

        // Rent both before returning either: returning one and immediately renting again would
        // simply pop the block back out and park a single block twice.
        BlockOwner a = pool.Rent(TestAccount.Shared, 1000, 64);
        BlockOwner b = pool.Rent(TestAccount.Shared, 1000, 64);
        pool.Return(a);
        pool.Return(b);
        pool.Return(pool.Rent(TestAccount.Shared, 100_000, 64));
        Assert.Equal(2, pool.ParkedCount(1000));
        Assert.Equal(1, pool.ParkedCount(100_000));

        pool.Trim();

        Assert.Equal(0, pool.ParkedCount(1000));
        Assert.Equal(0, pool.ParkedCount(100_000));

        // Still usable afterwards.
        BlockOwner owner = pool.Rent(TestAccount.Shared, 1000, 64);
        Assert.Equal(1000, owner.Length);
        pool.Return(owner);
        pool.Trim();
    }

    [Fact]
    public void Trim_leaves_rented_blocks_alone()
    {
        BlockPool pool = new BlockPool();
        try
        {
            BlockOwner live = pool.Rent(TestAccount.Shared, 1024, 64);
            live.WritableSpan.Fill(0x7E);

            pool.Trim();

            Assert.Equal(0x7E, live.Buffer.Span[1023]);
            pool.Return(live);
        }
        finally
        {
            pool.Trim();
        }
    }

    /// <summary>
    /// Asked what it did not use, a pool that keeps all lets go, in each class, of the blocks that sat parked since it was
    /// last asked, the fewest it held in between: a block taken and given back between two askings stays. A class keeps
    /// its floor, 256 KiB of blocks, however long they sat.
    /// </summary>
    /// <summary>
    /// What a sweep lets go leaves the heap, and the sweep says how many bytes, for the process's budget to stop reading
    /// them as live: the outsized block a pool that keeps all parks, once no rent asked for it. Larger than a slab, it is
    /// an array of its own, whose bytes all leave, where a piece of a slab leaves nothing until its slab empties.
    /// </summary>
    [Fact]
    public void Letting_go_of_what_was_unused_says_the_bytes_that_leave_the_heap()
    {
        const int megabyte = 1024 * 1024;
        BlockPool pool = BlockPool.KeepingAll(megabyte);
        HeldMemory.Unregister(pool);
        try
        {
            pool.Return(pool.Rent(TestAccount.Shared, 40 * megabyte, 64));
            Assert.True(pool.KeepsOutsized);

            // Asked for since the sweep before: kept; then sat unasked through one: let go, its bytes said.
            Assert.Equal(0, pool.LetGoUnused(collection: true));
            long let = pool.LetGoUnused(collection: true);
            Assert.False(pool.KeepsOutsized);
            Assert.True(let >= 40L * megabyte, $"A sweep that let go of the outsized block of 40 MiB said {let} bytes.");
        }
        finally
        {
            pool.Trim();
        }
    }

    [Fact]
    public void Letting_go_of_what_was_unused_frees_the_blocks_parked_since_the_time_before_above_the_floor()
    {
        const int megabyte = 1024 * 1024;
        BlockPool pool = BlockPool.KeepingAll(8 * megabyte);

        // Out of the registry, which asks every pool what it did not use after each collection of the oldest generation:
        // its asking between two of the test's own counted as one of them. The test's first rent makes a slab when the
        // process has none, 32 MiB, and so a collection, whose asking then came once its three blocks were parked.
        HeldMemory.Unregister(pool);
        try
        {
            ReturnAll(pool, RentAll(pool, megabyte, 3));
            ReturnAll(pool, RentAll(pool, 4096, 100));
            Assert.Equal(3, pool.ParkedCount(megabyte));

            // Parked since the start, which counts from here: nothing goes.
            pool.LetGoUnused(collection: true);
            Assert.Equal(3, pool.ParkedCount(megabyte));

            // One taken and given back: the two others sat parked through.
            pool.Return(pool.Rent(TestAccount.Shared, megabyte, 64));
            pool.LetGoUnused(collection: true);
            Assert.Equal(1, pool.ParkedCount(megabyte));
            Assert.Equal(BlockPool.FloorBytesPerClass / 4096, pool.ParkedCount(4096));

            pool.LetGoUnused(collection: false);
            Assert.Equal(0, pool.ParkedCount(megabyte));
            Assert.Equal(BlockPool.FloorBytesPerClass / 4096, pool.ParkedCount(4096));
        }
        finally
        {
            pool.Trim();
        }
    }

    /// <summary>
    /// Asked by the registry, a pool that keeps all gives back what it parks above its floors, the block of an array of its
    /// own first, whose bytes reach the collector at once, up to the bytes asked; of another kind, nothing. It says given
    /// what leaves the heap: a piece of a slab that stays, only free in it, is no byte given. A pool made with a count per
    /// class keeps it.
    /// </summary>
    [Fact]
    public void Giving_back_frees_the_blocks_of_an_array_of_their_own_first_above_the_floors()
    {
        const int megabyte = 1024 * 1024;
        BlockPool pool = BlockPool.KeepingAll(32 * megabyte);
        BlockPool counted = new BlockPool(maxPerBucket: 4);
        try
        {
            // Past the pool's classes, 32 MiB: an array of its own, as long as its region, kept in the outsized slot.
            pool.Return(pool.Rent(TestAccount.Shared, 40 * megabyte, 64));
            ReturnAll(pool, RentAll(pool, 4096, 100));
            ReturnAll(counted, RentAll(counted, megabyte, 4));

            Assert.Equal(0, pool.GiveBack(KeptKind.Segments, long.MaxValue));
            long first = pool.GiveBack(KeptKind.Blocks, 1);
            Assert.True(first >= 40L * megabyte, $"The outsized block gave back {first:N0} bytes.");
            Assert.False(pool.KeepsOutsized);
            Assert.Equal(100, pool.ParkedCount(4096));

            // The pages go back into their slabs, which other blocks of the process may keep: nothing or whole slabs given.
            int floor = BlockPool.FloorBytesPerClass / 4096;
            long pages = pool.GiveBack(KeptKind.Blocks, long.MaxValue);
            Assert.True(pages == 0 || pages >= Regions.ArrayBytes(Slabs.SpanBytes), $"The pages gave back {pages:N0} bytes, less than a slab.");
            Assert.Equal(floor, pool.ParkedCount(4096));

            Assert.Equal(0, counted.GiveBack(KeptKind.Blocks, long.MaxValue));
            counted.LetGoUnused(collection: true);
            counted.LetGoUnused(collection: true);
            Assert.Equal(4, counted.ParkedCount(megabyte));
        }
        finally
        {
            pool.Trim();
            counted.Trim();
        }
    }

    /// <summary>The registry holds its holders weakly: a pool nothing else references goes with its blocks.</summary>
    [Fact]
    public void A_pool_nothing_else_holds_is_collected()
    {
        WeakReference pool = UnheldPool();
        for (int i = 0; i < 3 && pool.IsAlive; i++)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);
            GC.WaitForPendingFinalizers();
        }

        Assert.False(pool.IsAlive);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static WeakReference UnheldPool() => new WeakReference(BlockPool.KeepingAll(1 << 20));

    [Fact]
    public void Concurrent_renters_never_receive_the_same_block()
    {
        BlockPool pool = new BlockPool(maxPerBucket: 4);
        try
        {
            // If two threads were ever handed the same block, the fill/verify below would see a
            // neighbour's byte. 64 workers x 32 rentals across four size classes.
            Parallel.For(0, 64, worker =>
            {
                for (int i = 0; i < 32; i++)
                {
                    int length = 512 << (i & 3);
                    BlockOwner owner = pool.Rent(TestAccount.Shared, length, 64);
                    byte stamp = (byte)(worker + 1);

                    Span<byte> writable = owner.WritableSpan;
                    writable.Fill(stamp);
                    Assert.Equal(length, writable.Length);
                    Assert.False(writable.ContainsAnyExcept(stamp));

                    pool.Return(owner);
                }
            });
        }
        finally
        {
            pool.Trim();
        }
    }

    [Fact]
    public void A_pool_that_keeps_all_keeps_as_many_blocks_as_were_rented_at_once()
    {
        BlockPool pool = BlockPool.KeepingAll(8 * 1024 * 1024);
        const int block = 128 * 1024;
        try
        {
            BlockOwner[] held = RentAll(pool, block, 40);
            ReturnAll(pool, held);
            Assert.Equal(40, pool.ParkedCount(block));

            // The next batch of the same width finds every block parked: no owner is allocated.
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < held.Length; i++)
            {
                held[i] = pool.Rent(TestAccount.Shared, block, 64);
            }

            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            ReturnAll(pool, held);
            Assert.Equal(0, allocated);
        }
        finally
        {
            pool.Trim();
        }
    }

    [Fact]
    public void A_pool_that_keeps_all_keeps_one_outsized_block_for_the_next_read_it_fits()
    {
        BlockPool pool = BlockPool.KeepingAll(64 * 1024);

        // Out of the registry, which asks every pool what it did not use after each collection of the oldest generation,
        // and has it give back what it keeps when memory is short: either between two steps of the test empties the slot.
        HeldMemory.Unregister(pool);
        try
        {
            // Past the classes, the block a read gets parks in the pool's one slot once given back.
            BlockOwner first = pool.Rent(TestAccount.Shared, 1_000_000, 64);
            Assert.Equal(1_000_000, first.Capacity);
            pool.Return(first);
            Assert.True(pool.KeepsOutsized);

            // A shorter outsized read takes it, as long as it asked; a second block given back while
            // the slot holds one is freed.
            BlockOwner again = pool.Rent(TestAccount.Shared, 900_000, 64);
            Assert.Equal(900_000, again.Length);
            Assert.Equal(1_000_000, again.Capacity);
            Assert.False(pool.KeepsOutsized);
            BlockOwner other = pool.Rent(TestAccount.Shared, 500_000, 64);
            Assert.Equal(500_000, other.Capacity);
            pool.Return(again);
            pool.Return(other);
            Assert.True(pool.KeepsOutsized);

            // A longer read frees the block kept and gets one of its own length.
            BlockOwner longer = pool.Rent(TestAccount.Shared, 2_000_000, 64);
            Assert.Equal(2_000_000, longer.Capacity);
            Assert.False(pool.KeepsOutsized);
            pool.Return(longer);
            Assert.True(pool.KeepsOutsized);

            // Letting go of what was unused frees it once no outsized read asked since the time before, and the
            // registry's asking first of all.
            pool.LetGoUnused(collection: true);
            Assert.True(pool.KeepsOutsized);
            pool.LetGoUnused(collection: true);
            Assert.False(pool.KeepsOutsized);
            pool.Return(pool.Rent(TestAccount.Shared, 1_000_000, 64));
            Assert.Equal(1_000_000, pool.GiveBack(KeptKind.Blocks, 1));
            Assert.False(pool.KeepsOutsized);
        }
        finally
        {
            pool.Trim();
        }
    }

    [Fact]
    public void A_pool_that_keeps_all_parks_no_more_than_was_rented_at_once()
    {
        BlockPool pool = BlockPool.KeepingAll(8 * 1024 * 1024);
        const int block = 128 * 1024;
        try
        {
            ReturnAll(pool, RentAll(pool, block, 40));
            pool.Trim();
            Assert.Equal(0, pool.ParkedCount(block));

            // Rented one at a time, the class never has more than one out, and one is all it holds.
            for (int i = 0; i < 20; i++)
            {
                pool.Return(pool.Rent(TestAccount.Shared, block, 64));
            }

            Assert.Equal(1, pool.ParkedCount(block));
            ReturnAll(pool, RentAll(pool, block, 12));
            Assert.Equal(12, pool.ParkedCount(block));
        }
        finally
        {
            pool.Trim();
        }
    }

    /// <summary>
    /// A block the pool keeps is memory the heap holds already: its account takes it though the process's budget has no
    /// room left for new memory, and the budget counts it among the blocks taken past its room, and past the sixteenth a
    /// block may count past, which it refused when it was asked for them as new memory.
    /// </summary>
    [Fact]
    public void A_block_the_pool_keeps_is_rented_when_the_process_budget_has_no_room()
    {
        const int megabyte = 1024 * 1024;
        const long held = 1L << 40;
        BlockPool pool = new BlockPool();
        pool.Return(pool.Rent(TestAccount.Shared, megabyte, 64));
        Assert.Equal(1, pool.ParkedCount(megabyte));

        // A process's budget of its own, which holds far more than its limit leaves: no new memory fits.
        QueryMemoryBudget process = new QueryMemoryBudget(megabyte, process: null);
        Assert.True(process.TryReserve(held, kept: true));
        Assert.False(process.CanReserve(megabyte));
        long pastRoom = process.KeptPastRoom;
        long pastMargin = process.KeptPastMargin;

        using WorkAccount work = new WorkAccount(process, "test");
        BlockOwner block = pool.Rent(work, megabyte, 64);

        Assert.Equal(0, pool.ParkedCount(megabyte));
        Assert.Equal(megabyte, work.Held);
        Assert.Equal(held + megabyte, process.ReservedBytes);
        Assert.Equal(pastRoom + 1, process.KeptPastRoom);
        Assert.Equal(pastMargin + 1, process.KeptPastMargin);

        pool.Return(block);
        Assert.Equal(1, pool.ParkedCount(megabyte));
        Assert.Equal(0, work.Held);
        Assert.Equal(held, process.ReservedBytes);
    }

    /// <summary>
    /// A block the pool keeps is counted by the budgets of its work as any other: one of them that is never passed and has
    /// no room for it refuses it, and the block goes back to the pool, counted nowhere.
    /// </summary>
    [Fact]
    public void A_block_the_pool_keeps_goes_back_to_it_when_a_budget_of_its_work_refuses_it()
    {
        const int megabyte = 1024 * 1024;
        BlockPool pool = new BlockPool();
        pool.Return(pool.Rent(TestAccount.Shared, megabyte, 64));
        QueryMemoryBudget process = new QueryMemoryBudget(megabyte, process: null);
        QueryMemoryBudget hard = process.HardChild(megabyte / 2);
        using WorkAccount work = new WorkAccount(hard, "test");

        Assert.Throws<VortexMemoryException>(() => pool.Rent(work, megabyte, 64));

        Assert.Equal(1, pool.ParkedCount(megabyte));
        Assert.Equal(0, work.Held);
        Assert.Equal(0, hard.ReservedBytes);
        Assert.Equal(0, process.ReservedBytes);
    }

    private static BlockOwner[] RentAll(BlockPool pool, int length, int count)
    {
        BlockOwner[] owners = new BlockOwner[count];
        for (int i = 0; i < count; i++)
        {
            owners[i] = pool.Rent(TestAccount.Shared, length, 64);
        }

        return owners;
    }

    private static void ReturnAll(BlockPool pool, BlockOwner[] owners)
    {
        foreach (BlockOwner owner in owners)
        {
            pool.Return(owner);
        }
    }
}

/// <summary>
/// The tests that rent from <see cref="MemoryAccount.Pool"/> and read back what it parks.
/// </summary>
/// <remarks>
/// The pool is the process's, and every test runs beside the others: a neighbour that rents or gives
/// back a block of the same class between a return and the rent after it hands this test another
/// block, and a parked count read around it moves by the neighbour's blocks. The tests hold only
/// while nothing else rents from the pool, so they run alone.
/// </remarks>
[CollectionDefinition(nameof(SharedPoolCollection), DisableParallelization = true)]
public sealed class SharedPoolCollection
{
}

[Collection(nameof(SharedPoolCollection))]
[Trait("Category", "RunsAlone")]
public sealed class SharedPoolTests
{
    /// <summary>
    /// Empties the pool before each test. A class already past its floor, in a pool parked past its
    /// budget, frees a block given back rather than parking it, and the next rent then takes another
    /// of the blocks the class holds: what the tests run earlier left parked would decide what these
    /// read, and xunit orders the collections differently from one run to the next.
    /// </summary>
    public SharedPoolTests() => MemoryAccount.Pool.Trim();

    [Fact]
    public void The_shared_pool_rents_and_recycles()
    {
        BlockOwner first = MemoryAccount.Pool.Rent(TestAccount.Shared, 64 * 1024, 64);
        nint address = BlockPoolTests.AddressOf(first);
        MemoryAccount.Pool.Return(first);

        BlockOwner second = MemoryAccount.Pool.Rent(TestAccount.Shared, 64 * 1024, 64);
        Assert.Equal(address, BlockPoolTests.AddressOf(second));
        MemoryAccount.Pool.Return(second);
    }

    /// <summary>
    /// The process's pool parks every block given back, however large its class, with no count or budget of its own: it
    /// never holds more than was rented at once, and the registry takes back what it keeps above its floors. A block of the
    /// largest class is a piece of a slab too, the first half of a slab twice its size: no block of a class is a pinned
    /// array of its own.
    /// </summary>
    [Fact]
    public void The_shared_pool_parks_every_chunk_sized_block_given_back()
    {
        const int large = 32 * 1024 * 1024;
        Assert.True(MemoryAccount.Pool.MaxPooledLength >= large);
        Assert.Equal(long.MaxValue, MemoryAccount.Pool.ClassCeilingBytes(large));
        BlockOwner[] rented = [MemoryAccount.Pool.Rent(TestAccount.Shared, large, 64), MemoryAccount.Pool.Rent(TestAccount.Shared, large, 64)];
        Assert.All(rented, owner => Assert.NotNull(owner.Slab));
        foreach (BlockOwner owner in rented)
        {
            MemoryAccount.Pool.Return(owner);
        }

        Assert.Equal(2, MemoryAccount.Pool.ParkedCount(large));
        MemoryAccount.Pool.GiveBack(KeptKind.Blocks, 2L * large);
        Assert.Equal(0, MemoryAccount.Pool.ParkedCount(large));
    }

    /// <summary>
    /// Asked for a byte, the pool gives back a whole slab, every block it keeps there, rather than one block wherever it lies:
    /// a slab's blocks let go while another of its pieces stays give nothing to the collector. Pieces of 8 MiB, three a slab:
    /// rented until one is cut from a slab made for it, no older slab holding one, then two more, which fill it.
    /// </summary>
    [Fact]
    public void The_shared_pool_gives_a_slab_back_whole()
    {
        const int piece = 8 * 1024 * 1024;
        long made = Slabs.Slab.Made;
        List<BlockOwner> taken = [];
        while (taken.Count < 256 && (taken.Count == 0 || taken[^1].Slab!.Id <= made))
        {
            taken.Add(MemoryAccount.Pool.Rent(TestAccount.Shared, piece, 64));
        }

        taken.Add(MemoryAccount.Pool.Rent(TestAccount.Shared, piece, 64));
        taken.Add(MemoryAccount.Pool.Rent(TestAccount.Shared, piece, 64));
        BlockOwner[] rented = [.. taken];
        Slabs.Slab[] alone = [.. rented.Select(owner => owner.Slab!).Distinct().Where(slab => slab.TakenPages == OnSlab(rented, slab) * (piece >> Slabs.PageShift))];
        foreach (BlockOwner owner in rented)
        {
            MemoryAccount.Pool.Return(owner);
        }

        Assert.NotEmpty(alone);
        long given = MemoryAccount.Pool.GiveBack(KeptKind.Blocks, 1);

        Slabs.Slab gone = Assert.Single(alone, slab => !Slabs.IsAlive(slab));
        Assert.Equal(gone.Bytes, given);
        Assert.Equal(rented.Length - OnSlab(rented, gone), MemoryAccount.Pool.ParkedCount(piece));
        MemoryAccount.Pool.Trim();
    }

    /// <summary>
    /// What a slab holds free beside a piece in use is no room for a table, and counts with the rest of the process's memory: the
    /// pool lets go of a slab whose pieces are all its own, whole, and of nothing of one that a piece in use holds.
    /// </summary>
    [Fact]
    public void What_a_slab_in_use_holds_free_is_the_rests()
    {
        const int piece = 8 * 1024 * 1024;
        long made = Slabs.Slab.Made;
        List<BlockOwner> taken = [];
        while (taken.Count < 256 && (taken.Count == 0 || taken[^1].Slab!.Id <= made))
        {
            taken.Add(MemoryAccount.Pool.Rent(TestAccount.Shared, piece, 64));
        }

        BlockOwner held = taken[^1];
        Slabs.Slab slab = held.Slab!;
        foreach (BlockOwner owner in taken.Where(owner => owner != held))
        {
            MemoryAccount.Pool.Return(owner);
        }

        MemoryAccount.Pool.Trim();
        QueryMemoryBudget process = new QueryMemoryBudget(1 << 20, process: null);
        ProcessHeap.Parts rest = process.RestParts.Heap;
        Assert.InRange(rest.SlabsFree, slab.Bytes - piece - Slabs.LeastBytes, long.MaxValue);
        Assert.True(rest.Rest >= rest.SlabsFree);

        MemoryAccount.Pool.LetSlabsGo(long.MaxValue);
        Assert.True(Slabs.IsAlive(slab));
        MemoryAccount.Pool.Return(held);
        Assert.InRange(MemoryAccount.Pool.LetSlabsGo(long.MaxValue), slab.Bytes, long.MaxValue);
        Assert.False(Slabs.IsAlive(slab));
        MemoryAccount.Pool.Trim();
    }

    private static int OnSlab(BlockOwner[] owners, Slabs.Slab slab) => owners.Count(owner => owner.Slab == slab);

    /// <summary>
    /// What the pool parks is room for the reservations as it is: one the process's budget refuses all the same would not
    /// fit without it, and takes nothing from the pool. New blocks have it let go of as much as would pass the limit.
    /// </summary>
    [Fact]
    public void The_shared_pool_keeps_what_it_parks_when_a_process_budget_refuses()
    {
        const int megabyte = 1024 * 1024;
        BlockOwner block = MemoryAccount.Pool.Rent(TestAccount.Shared, megabyte, 64);
        MemoryAccount.Pool.Return(block);
        Assert.Equal(1, MemoryAccount.Pool.ParkedCount(megabyte));

        QueryMemoryBudget process = new QueryMemoryBudget(1 << 20, process: null);
        Assert.False(process.TryReserve(1L << 40));
        Assert.Equal(1, MemoryAccount.Pool.ParkedCount(megabyte));
        MemoryAccount.Pool.Trim();
    }

    /// <summary>
    /// The registry asks the memory kept back kind after kind, the blocks before the objects a dataset keeps open; once a
    /// kind past the blocks gave something, the blocks are asked again, since a cache's blocks go back to the pool.
    /// </summary>
    [Fact]
    public void The_registry_gives_back_in_the_order_of_the_kinds()
    {
        Blocks.Trim();
        List<string> asked = [];
        Kept objects = new Kept(KeptKind.Objects, 100, "objects", asked);
        Kept blocks = new Kept(KeptKind.Blocks, 100, "blocks", asked);
        HeldMemory.Register(objects);
        HeldMemory.Register(blocks);
        try
        {
            long given = HeldMemory.GiveBack(150);

            // What the process's own holders gave back, nothing after the trims, would only leave less to ask.
            Assert.True(given >= 150, $"{given} bytes given back");
            Assert.Equal(0, blocks.Held);
            Assert.True(objects.Held >= 50, $"{objects.Held} bytes of objects kept");
            Assert.Equal(["blocks", "objects", "blocks"], asked);
        }
        finally
        {
            HeldMemory.Unregister(objects);
            HeldMemory.Unregister(blocks);
        }
    }

    /// <summary>
    /// The blocks a holder gives the pool when it is asked for them leave with the pool's own, whichever of the two is asked
    /// first.
    /// </summary>
    [Fact]
    public void The_blocks_a_holder_gives_the_pool_leave_with_the_pools_own()
    {
        const int megabyte = 1024 * 1024;
        MemoryAccount.Pool.Trim();
        Blocks.Trim();
        Lending[] holders = [new Lending(megabyte), new Lending(megabyte), new Lending(megabyte)];
        foreach (Lending holder in holders)
        {
            HeldMemory.Register(holder);
        }

        try
        {
            _ = HeldMemory.GiveBack(1L << 40);
            Assert.All(holders, holder => Assert.Null(holder.Block));
            Assert.Equal(0, MemoryAccount.Pool.ParkedCount(megabyte));
        }
        finally
        {
            Array.ForEach(holders, HeldMemory.Unregister);
        }
    }

    /// <summary>A holder of a block of the pool, which goes back there when it is asked for blocks, uncounted.</summary>
    private sealed class Lending(int length) : IHeldMemory
    {
        internal BlockOwner? Block { get; private set; } = MemoryAccount.Pool.Rent(TestAccount.Shared, length, 64);

        public string Holder => "lending-test";

        public long HeldBytes => Block is null ? 0 : length;

        public long GiveBack(KeptKind kind, long bytes)
        {
            if (kind == KeptKind.Blocks && Block is { } block)
            {
                Block = null;
                MemoryAccount.Pool.Return(block);
            }

            return 0;
        }

        public long LetGoUnused(bool collection) => 0;
    }

    /// <summary>
    /// A holder whose letting go fails, asked from the slow timer or after a collection where no caller hears of it and the
    /// process would end, is said on the library's event source, and the holders after it are asked still.
    /// </summary>
    [Fact]
    public void A_holder_that_fails_to_let_go_is_said_and_the_others_are_asked()
    {
        Letting failing = new Letting(fails: true);
        Letting other = new Letting(fails: false);
        using UpkeepListener listener = new UpkeepListener();
        HeldMemory.Register(failing);
        HeldMemory.Register(other);
        try
        {
            HeldMemory.LetGoUnused(collection: false);

            Assert.True(failing.Asked >= 1);
            Assert.True(other.Asked >= 1);
            Assert.Contains(Letting.Name, listener.Holders);
        }
        finally
        {
            HeldMemory.Unregister(failing);
            HeldMemory.Unregister(other);
        }
    }

    /// <summary>A holder that keeps nothing, notes each time it is asked to let go of what it did not use, and fails then when told to.</summary>
    private sealed class Letting(bool fails) : IHeldMemory
    {
        internal const string Name = "upkeep-test";

        private int _asked;

        internal int Asked => Volatile.Read(ref _asked);

        public string Holder => Name;

        public long HeldBytes => 0;

        public long GiveBack(KeptKind kind, long bytes) => 0;

        public long LetGoUnused(bool collection)
        {
            Interlocked.Increment(ref _asked);
            return fails ? throw new InvalidOperationException("A holder's upkeep failed.") : 0;
        }
    }

    /// <summary>What the library's event source says of a failed upkeep: the holders named.</summary>
    private sealed class UpkeepListener : System.Diagnostics.Tracing.EventListener
    {
        internal System.Collections.Concurrent.ConcurrentQueue<string> Holders { get; } = new System.Collections.Concurrent.ConcurrentQueue<string>();

        protected override void OnEventSourceCreated(System.Diagnostics.Tracing.EventSource source)
        {
            if (source.Name == "Vorticity")
            {
                EnableEvents(source, System.Diagnostics.Tracing.EventLevel.Error);
            }
        }

        protected override void OnEventWritten(System.Diagnostics.Tracing.EventWrittenEventArgs data)
        {
            if (data.EventName == "UpkeepFailed" && data.Payload is [string holder, ..])
            {
                Holders.Enqueue(holder);
            }
        }
    }

    /// <summary>A holder of one kind, which gives back what it is asked of it, and notes each asking.</summary>
    private sealed class Kept(KeptKind kind, long held, string name, List<string> asked) : IHeldMemory
    {
        internal long Held { get; private set; } = held;

        public string Holder => "test";

        public long HeldBytes => Held;

        public long GiveBack(KeptKind of, long bytes)
        {
            if (of != kind)
            {
                return 0;
            }

            asked.Add(name);
            long given = Math.Min(bytes, Held);
            Held -= given;
            return given;
        }

        public long LetGoUnused(bool collection) => 0;
    }
}
