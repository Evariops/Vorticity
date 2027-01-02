// What a lane reads and decodes in: counted a page at a time as it is taken, half of the memory for all the lanes together, an
// attempt that is refused made again once there is room for all of it, and nobody waiting for a lane that waits itself.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Buffers;
using Vorticity.Execution;
using Vorticity.Paging;
using Xunit;

namespace Vorticity.Tests.Paging;

public sealed class RoomTests
{
    private const int Page = 4096;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void What_a_lane_takes_is_counted_in_whole_pages_and_goes_back_but_for_one()
    {
        MemoryEngine engine = new MemoryEngine(64 * Page, Page);
        using Work work = engine.Begin();
        using Room room = work.OpenRoom();
        Assert.True(room.Account.TryTake(100));
        Assert.Equal((100, Page), (room.Out, engine.State.Taken));
        Assert.True(room.Account.TryTake(Page - 100));
        Assert.Equal(Page, engine.State.Taken);
        Assert.True(room.Account.TryTake(5 * Page));
        Assert.Equal(6 * Page, engine.State.Taken);

        room.Account.Give(6 * Page);
        Assert.Equal((0, Page), (room.Out, engine.State.Taken));
        room.Dispose();
        Assert.Equal(0, engine.State.Taken);
    }

    [Fact]
    public async Task An_attempt_refused_waits_for_all_it_needs_and_holds_up_nobody_else()
    {
        MemoryEngine engine = new MemoryEngine(64 * Page, Page);
        using Work work = engine.Begin();
        using Room first = await new OtherLane().DoAsync(() => work.OpenRoom());
        using Room second = work.OpenRoom();
        Assert.True(first.Account.TryTake(16 * Page));

        // Half of the memory for both: the second has sixteen pages, and lacks four of the twenty it attempts.
        Assert.True(second.Account.TryTake(10 * Page));
        Assert.False(second.Account.TryTake(10 * Page));
        Assert.True(second.IsRefused);
        Assert.Equal(20 * Page, second.Need);
        second.Account.Give(10 * Page);
        Task<bool> wait = second.FitAsync(Token).AsTask();
        Assert.False(wait.IsCompleted);

        // It waits holding nothing, and a state still gets its pages.
        Assert.Equal(16 * Page, engine.State.Taken);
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
        first.Account.Give(16 * Page);
        Assert.True(await wait);
        Assert.True(second.Account.TryTake(10 * Page));
        Assert.True(second.Account.TryTake(10 * Page));
    }

    [Fact]
    public async Task What_the_memory_will_never_have_is_told_so()
    {
        MemoryEngine engine = new MemoryEngine(64 * Page, Page);
        using Work work = engine.Begin();
        using Room room = work.OpenRoom();
        Assert.False(room.Account.TryTake(65 * Page));
        Assert.False(await room.FitAsync(Token));
        Assert.Contains((65 * Page).ToString("N0", System.Globalization.CultureInfo.InvariantCulture), room.TooMuch().Message, StringComparison.Ordinal);
        room.Smaller();
        Assert.True(await room.FitAsync(Token));
        Assert.Equal(0, engine.State.Taken);
    }

    [Fact]
    public async Task When_nobody_has_any_to_give_back_a_lane_takes_more_than_half_but_leaves_the_states_a_few_pages()
    {
        MemoryEngine engine = new MemoryEngine(64 * Page, Page);
        using Work work = engine.Begin();
        using Room room = work.OpenRoom();
        Assert.False(room.Account.TryTake(40 * Page));
        Assert.True(await room.FitAsync(Token));
        Assert.True(room.Account.TryTake(40 * Page));
        room.Account.Give(40 * Page);

        // All but four pages for the states, and the one kept for who lays a state out.
        Assert.False(room.Account.TryTake(60 * Page));
        Assert.False(await room.FitAsync(Token));
        room.Smaller();
        Assert.False(room.Account.TryTake(59 * Page));
        Assert.True(await room.FitAsync(Token));
    }

    [Fact]
    public async Task Nobody_waits_for_a_lane_that_waits_itself_nor_for_one_that_ended()
    {
        MemoryEngine engine = new MemoryEngine(64 * Page, Page);
        using Work work = engine.Begin();
        OtherLane other = new OtherLane();
        using Room given = await other.DoAsync(() => work.OpenRoom());
        using Room reader = work.OpenRoom();
        Assert.True(given.Account.TryTake(10 * Page));
        Assert.False(reader.Account.TryTake(30 * Page));
        Task<bool> wait = reader.FitAsync(Token).AsTask();
        Assert.False(wait.IsCompleted);

        // It ends, its batch left to who reads it: the reader has the rest of the memory.
        other.Held.Exit();
        engine.Moved();
        Assert.True(await wait);
        Assert.True(reader.Account.TryTake(30 * Page));
        Assert.Equal(40 * Page, reader.Out + given.Out);
    }

    /// <summary>
    /// A lane that computes has a batch, which it gives back soon; but the one that asks lacks room for what it has itself, and
    /// has it at once rather than wait for a batch that would not do.
    /// </summary>
    [Fact]
    public async Task Nobody_waits_for_a_batch_that_would_not_do()
    {
        MemoryEngine engine = new MemoryEngine(64 * Page, Page);
        using Work work = engine.Begin();
        OtherLane other = new OtherLane();
        using Room given = await other.DoAsync(() => work.OpenRoom());
        using Room outer = work.OpenRoom();
        using Room nested = work.OpenRoom();
        Assert.True(given.Account.TryTake(2 * Page));
        Assert.True(outer.Account.TryTake(28 * Page));
        Assert.False(nested.Account.TryTake(8 * Page));
        Assert.True(await nested.FitAsync(Token).AsTask().WaitAsync(TimeSpan.FromSeconds(20), Token));
        Assert.True(nested.Account.TryTake(8 * Page));
        other.Held.Exit();
    }

    /// <summary>What a page has left once a small block is cut from it is nobody's when another lacks room: nothing is laid out for it.</summary>
    [Fact]
    public async Task What_is_left_of_the_pages_at_rest_goes_to_who_lacks_room()
    {
        MemoryEngine engine = new MemoryEngine(16 * Page, Page);
        using Work work = engine.Begin();
        List<Workspace> small = [.. Enumerable.Range(0, 8).Select(_ => work.Open(new TotalsByKey.Nothing()))];
        foreach (Workspace space in small)
        {
            using Step step = await space.StepAsync(Token);
            Assert.True(step.TryRent(Page / 4, out _));
        }

        Assert.Equal(8 * Page, engine.State.Taken);
        using Room room = work.OpenRoom();
        Assert.False(room.Account.TryTake(8 * Page));
        Assert.True(await room.FitAsync(Token));
        Assert.True(room.Account.TryTake(8 * Page));
        Assert.Equal(10 * Page, engine.State.Taken);
        Assert.Equal(0, engine.State.LaidOut);
        small.ForEach(static space => space.Dispose());
    }

    [Fact]
    public async Task What_cannot_stop_halfway_goes_past_the_memory_and_is_waited_for()
    {
        MemoryEngine engine = new MemoryEngine(64 * Page, Page);
        using Work work = engine.Begin();
        using Work other = engine.Begin();
        using Room writer = work.OpenRoom();
        using Room lane = other.OpenRoom();
        Assert.True(writer.Owing.TryTake(70 * Page));
        Assert.Equal(70 * Page, engine.State.Taken);
        Assert.False(lane.Account.TryTake(Page));
        Task<bool> wait = lane.FitAsync(Token).AsTask();
        Assert.False(wait.IsCompleted);
        writer.Owing.Give(70 * Page);
        Assert.True(await wait);
    }

    [Fact]
    public async Task Bytes_lent_for_blocks_of_a_known_size_are_theirs_until_they_are_done()
    {
        MemoryEngine engine = new MemoryEngine(64 * Page, Page);
        using Work work = engine.Begin();
        using Room writer = work.OpenRoom();
        Assert.True(writer.TryStock(10 * Page));
        Assert.Equal((0, 10 * Page), (writer.Out, engine.State.Taken));

        // Taken from what was lent, counted once.
        Assert.True(writer.Owing.TryTake(8 * Page));
        Assert.Equal(10 * Page, engine.State.Taken);
        writer.Unstock(10 * Page);
        Assert.InRange(engine.State.Taken, 8 * Page, 9 * Page);

        // Past what there is, lent nothing now, and later once it is given back.
        Assert.False(writer.TryStock(30 * Page));
        Assert.InRange(engine.State.Taken, 8 * Page, 9 * Page);
        using Room lane = await new OtherLane().DoAsync(() => work.OpenRoom());
        Assert.True(lane.Account.TryTake(20 * Page));
        Task<bool> wait = writer.StockAsync(20 * Page, Token).AsTask();
        Assert.False(wait.IsCompleted);
        lane.Account.Give(20 * Page);
        Assert.True(await wait);
        writer.Unstock(20 * Page);
    }

    [Fact]
    public async Task What_was_made_ahead_goes_when_someone_lacks_its_room()
    {
        MemoryEngine engine = new MemoryEngine(64 * Page, Page);
        using Work work = engine.Begin();
        using Work other = engine.Begin();
        using Room reader = work.OpenRoom();
        using Room lane = other.OpenRoom();
        int dropped = 0;
        reader.LetAheadGo = () =>
        {
            dropped++;
            reader.Ahead.Give(30 * Page);
        };
        using Work.Visit away = work.AtCaller();
        Assert.True(reader.Ahead.TryTake(30 * Page));

        // Refused, what is made ahead leaves no trace: its reader makes it in its turn.
        Assert.False(reader.Ahead.TryTake(30 * Page));
        Assert.False(reader.IsRefused);

        Assert.False(lane.Account.TryTake(40 * Page));
        Assert.True(await lane.FitAsync(Token));
        Assert.Equal(1, dropped);
        Assert.True(lane.Account.TryTake(40 * Page));
    }

    [Fact]
    public async Task The_last_page_is_kept_for_who_lays_a_state_out()
    {
        MemoryEngine engine = new MemoryEngine(64 * Page, Page);
        using Work work = engine.Begin();
        using Room others = work.OpenRoom();
        Assert.True(others.Owing.TryTake(62 * Page));
        using Workspace space = work.Open(new TotalsByKey.Nothing());
        using Step step = await space.StepAsync(Token);
        Assert.True(step.TryRentPage(out _));
        Assert.False(step.TryRentPage(out _));
        Assert.Equal(63 * Page, engine.State.Taken);
    }

    [Fact]
    public async Task Lanes_share_half_of_the_memory()
    {
        MemoryEngine engine = new MemoryEngine(64 * Page, Page);
        using Work work = engine.Begin();
        LaneBudget lanes = new LaneBudget(20);
        List<Room> rooms = [.. Enumerable.Range(0, 20).Select(_ => work.OpenRoom())];
        await Task.WhenAll(rooms.Select(room => Task.Run(
            async () =>
            {
                HeldLane lane = new HeldLane(lanes);
                Assert.True(lane.TryEnter());
                HeldLane.MakeCurrent(lane);
                for (int batch = 1; batch < 200; batch++)
                {
                    long bytes = (1 + (batch % 5)) * Page;
                    Assert.True(await room.DoAsync(() => room.Account.TryTake(bytes) ? true : throw room.Account.Refused(bytes), Token));
                    await Task.Yield();
                    room.Account.Give(bytes);
                }
            },
            Token)));
        Assert.InRange(engine.State.Peak, 1, engine.Ceiling / 2);
        rooms.ForEach(static room => room.Dispose());
        Assert.Equal(0, engine.State.Taken);
    }
}
