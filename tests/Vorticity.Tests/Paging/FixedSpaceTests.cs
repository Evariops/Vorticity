// The place a lane decodes its batches in: a page at an address that stays, a value longer than a page alone in one of its
// own, and half of the memory for all the lanes together.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Buffers;
using Vorticity.Paging;
using Xunit;

namespace Vorticity.Tests.Paging;

public sealed class FixedSpaceTests
{
    private const int Page = 4096;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_batch_is_rented_from_one_place_and_the_next_takes_it_over()
    {
        MemoryEngine engine = new MemoryEngine(64 * Page, Page);
        using Work work = engine.Begin();
        using FixedSpace room = work.OpenFixed();
        await room.FitAsync(0, Token);
        Assert.Equal(Page, room.Capacity);
        Assert.Equal(Page, engine.State.Taken);

        VortexBuffer first = Fill(room, 100, 1);
        VortexBuffer second = Fill(room, Page - FixedSpace.Rounded(100), 2);
        Assert.Equal(-1, first.Span.IndexOfAnyExcept((byte)1));
        Assert.Equal(-1, second.Span.IndexOfAnyExcept((byte)2));
        Assert.Equal((64, 64), (first.Alignment, second.Alignment));
        Assert.Throws<InvalidOperationException>(() => Fill(room, 1, 3));

        room.Reset();
        await room.FitAsync(0, Token);
        Assert.True(first.SameAs(Fill(room, 100, 4)));
    }

    [Fact]
    public async Task A_value_longer_than_a_page_has_a_place_of_its_own_for_one_batch()
    {
        MemoryEngine engine = new MemoryEngine(64 * Page, Page);
        using Work work = engine.Begin();
        using FixedSpace room = work.OpenFixed();
        await room.FitAsync(0, Token);
        await room.FitAsync((5 * Page) + 1, Token);
        Assert.Equal(8 * Page, room.Capacity);
        Assert.Equal(8 * Page, engine.State.Taken);

        room.Reset();
        Assert.Equal(0, engine.State.Taken);
        await room.FitAsync(0, Token);
        Assert.Equal(Page, room.Capacity);

        await Assert.ThrowsAsync<VortexMemoryException>(async () => await room.FitAsync((32 * Page) + 1, Token));
        Assert.Equal(0, engine.State.Taken);
    }

    [Fact]
    public async Task A_value_past_the_classes_of_the_pool_is_counted_for_every_byte_it_takes()
    {
        MemoryEngine engine = new MemoryEngine(512L << 20);
        using Work work = engine.Begin();
        using FixedSpace room = work.OpenFixed();
        int least = (40 << 20) + 5;
        await room.FitAsync(least, Token);
        Assert.InRange(room.Capacity, least, int.MaxValue);
        Assert.InRange(engine.State.Taken, room.Capacity, room.Capacity + (64L << 20));
        room.Dispose();
        Assert.Equal(0, engine.State.Taken);
    }

    [Fact]
    public async Task A_batch_that_half_of_the_memory_has_no_room_for_waits_for_another_to_end()
    {
        MemoryEngine engine = new MemoryEngine(64 * Page, Page);
        using Work work = engine.Begin();
        using FixedSpace first = work.OpenFixed();
        using FixedSpace second = work.OpenFixed();
        await first.FitAsync(16 * Page, Token);
        Task wait = second.FitAsync(32 * Page, Token).AsTask();
        Assert.False(wait.IsCompleted);

        // It holds up nobody else: a state still gets its pages.
        using Workspace space = work.Open(new TotalsByKey.Nothing());
        using (Step step = await space.StepAsync(Token))
        {
            Assert.False(step.TryRentPage(out _));
        }

        using (Step step = await space.StepAsync(Token))
        {
            Assert.True(step.TryRentPage(out _));
        }

        Assert.False(wait.IsCompleted);
        first.Reset();
        await wait;
        Assert.Equal(32 * Page, second.Capacity);
    }

    [Fact]
    public async Task Lanes_share_half_of_the_memory_and_take_whole_pages_again_once_alone()
    {
        // Twenty lanes under a memory of sixteen pages: eight for their batches, less than a page each.
        const int Large = 16 * Page;
        MemoryEngine engine = new MemoryEngine(16 * Large, Large);
        using Work work = engine.Begin();
        List<FixedSpace> rooms = [.. Enumerable.Range(0, 20).Select(_ => work.OpenFixed())];
        await Task.WhenAll(rooms.Select(room => Task.Run(
            async () =>
            {
                for (int batch = 0; batch < 200; batch++)
                {
                    await room.FitAsync(0, Token);
                    VortexBuffer whole = Fill(room, room.Capacity, batch);
                    await Task.Yield();
                    Assert.Equal(-1, whole.Span.IndexOfAnyExcept((byte)batch));
                    room.Reset();
                }
            },
            Token)));
        Assert.InRange(engine.State.Peak, 1, engine.Ceiling / 2);
        Assert.Contains(rooms, room => room.Capacity < Large);

        foreach (FixedSpace room in rooms.Skip(1))
        {
            room.Dispose();
        }

        await rooms[0].FitAsync(0, Token);
        Assert.Equal(Large, rooms[0].Capacity);
        Assert.Equal(Large, engine.State.Taken);
    }

    private static VortexBuffer Fill(FixedSpace room, int bytes, int value)
    {
        VortexBuffer buffer = room.Rent(bytes, out Span<byte> writable);
        writable.Fill((byte)value);
        return buffer;
    }
}
