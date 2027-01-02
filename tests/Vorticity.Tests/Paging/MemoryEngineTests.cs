// Who gets memory, who waits and what goes to disk: the ceiling holds whatever the works ask for, nothing leaves while
// there is room, and every request ends, served or told why not.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Paging;
using Xunit;

namespace Vorticity.Tests.Paging;

public sealed class MemoryEngineTests : IDisposable
{
    private const int Page = 4096;

    private readonly string _directory = TestScratch.Create("paging-");

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Theory]
    [InlineData(4L << 20, 64 << 10)]
    [InlineData(64L << 20, 256 << 10)]
    [InlineData(100L << 20, 256 << 10)]
    [InlineData(256L << 20, 1 << 20)]
    [InlineData(64L << 30, 1 << 20)]
    public void A_page_is_a_256th_of_the_memory_between_64_KiB_and_1_MiB(long ceiling, int page) =>
        Assert.Equal(page, new MemoryEngine(ceiling).PageBytes);

    [Fact]
    public async Task Nothing_is_laid_out_nor_written_while_there_is_room()
    {
        MemoryEngine engine = new MemoryEngine(256L << 20);
        int laidOut = 0;
        using (Work work = engine.Begin(new PageFileOptions(_directory)))
        {
            Spool[] packets = TotalsByKey.NewPackets(work);
            TotalsTable table = new TotalsTable(packets, level: 0) { OnToPages = () => laidOut++ };
            using Workspace space = work.Open(table);
            await TotalsByKey.OpenAsync(space, table, Token);
            await AddAsync(space, table, Enumerable.Range(0, 200_000));
        }

        Assert.Equal(0, laidOut);
        Assert.Equal(0, engine.State.LaidOut);
        Assert.Equal(0, engine.State.Written);
        Assert.Equal(0, engine.State.Taken);
    }

    /// <summary>
    /// Questions of one to three lanes at once, under a memory a fraction of what they hold together: every group whole, the
    /// ceiling never passed, everything given back, those cancelled in the middle included.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    public async Task Questions_that_share_too_little_memory_all_end_with_every_group(int seed)
    {
        Random random = new Random(seed);
        int questions = random.Next(1, 9);
        MemoryEngine engine = new MemoryEngine(80L * Page * questions, Page);
        await Task.WhenAll(Enumerable.Range(0, questions).Select(question =>
        {
            // The first is never cancelled, and does not hold in its part of the memory.
            int own = random.Next();
            return Task.Run(() => AskAsync(engine, own, stops: question > 0 && own % 4 == 0), Token);
        }));

        MemoryEngineState state = engine.State;
        Assert.True(state.Written > 0, "The draw held in memory: it tests nothing.");
        Assert.InRange(state.Peak, 1, engine.Ceiling);
        Assert.Equal((0, 0L, 0), (state.Works, state.Taken, state.Waiting));
    }

    [Fact]
    public async Task A_state_at_rest_goes_by_the_flow_of_who_needs_its_room()
    {
        MemoryEngine engine = new MemoryEngine(128 * Page, Page);
        using Work older = engine.Begin(new PageFileOptions(_directory));
        using Work younger = engine.Begin(new PageFileOptions(_directory));

        // The younger fills more than its part, and stops there, between two steps, for good.
        TotalsTable table = new TotalsTable(TotalsByKey.NewPackets(younger), level: 0);
        using Workspace space = younger.Open(table);
        await TotalsByKey.OpenAsync(space, table, Token);
        await AddAsync(space, table, Enumerable.Range(0, 2_000));
        Assert.True(space.Present > 20 * Page);
        Assert.False(table.WentToPages);

        using Workspace asks = older.Open(new TotalsByKey.Nothing());
        List<Block> pages = await RentAsync(asks, 110);

        Assert.True(table.WentToPages);
        Assert.Equal(110, pages.Count);
        Assert.InRange(engine.State.Peak, 1, engine.Ceiling);
    }

    [Fact]
    public async Task What_a_caller_reads_away_from_goes_before_a_work_that_goes_on()
    {
        MemoryEngine engine = new MemoryEngine(128 * Page, Page);
        using Work asker = engine.Begin(new PageFileOptions(_directory));
        using Work read = engine.Begin(new PageFileOptions(_directory));
        using Work goesOn = engine.Begin(new PageFileOptions(_directory));
        (TotalsTable readTable, Workspace readSpace) = await FillAsync(read, 2_000);
        (TotalsTable ownTable, Workspace ownSpace) = await FillAsync(goesOn, 2_000);
        using Work.Visit visit = read.AtCaller();

        using Workspace asks = asker.Open(new TotalsByKey.Nothing());
        _ = await RentAsync(asks, 90);

        Assert.True(readTable.WentToPages);
        Assert.False(ownTable.WentToPages);
        readSpace.Dispose();
        ownSpace.Dispose();
    }

    /// <summary>Four states too small to be worth laying out fill the memory, and nothing moves: one goes all the same.</summary>
    [Fact]
    public async Task When_nothing_else_can_go_a_small_state_does()
    {
        MemoryEngine engine = new MemoryEngine(17 * Page, Page);
        using Work work = engine.Begin(new PageFileOptions(_directory));
        Spool spool = work.NewSpool();
        List<KeptPages> states = [];
        for (int state = 0; state < 4; state++)
        {
            KeptPages kept = new KeptPages(work, spool);
            states.Add(kept);
            kept.Pages.AddRange(await RentAsync(kept.Space, 4));
            Assert.False(kept.Space.CanGive);
        }

        using Workspace asks = work.Open(new TotalsByKey.Nothing());
        _ = await RentAsync(asks, 1);

        Assert.Equal(1, states.Count(state => state.Pages.Count == 0));
        Assert.Equal((4, 1), (spool.Count, engine.State.Written));
    }

    /// <summary>
    /// A state gave a page and waits for an empty one in its place, but a reader took the page first, and its room with it:
    /// another state makes room for it.
    /// </summary>
    [Fact]
    public async Task Who_gave_a_page_that_a_reader_took_gets_room_elsewhere()
    {
        MemoryEngine engine = new MemoryEngine(17 * Page, Page);
        using Work work = engine.Begin(new PageFileOptions(_directory));
        Spool given = work.NewSpool();
        KeptPages other = new KeptPages(work, work.NewSpool());
        other.Pages.AddRange(await RentAsync(other.Space, 8));
        using Workspace reader = work.Open(new TotalsByKey.Nothing());
        _ = await RentAsync(reader, 1);
        using Workspace gives = work.Open(new TotalsByKey.Nothing());
        List<Block> pages = await RentAsync(gives, 7);
        using (Step step = await gives.StepAsync(Token))
        {
            Block page = pages[0];
            given.Add(step, ref page, Page);
            Assert.False(step.TryRentPage(out _));
        }

        Assert.False((await given.TakeAsync(reader, Token)).IsNone);
        Assert.Equal(0, engine.State.Written);

        Assert.Single(await RentAsync(gives, 1));
        Assert.Empty(other.Pages);
        Assert.Equal(16 * Page, engine.State.Peak);
    }

    /// <summary>The first in line asks for more than anything can give back: whoever comes after gets on with what is free.</summary>
    [Fact]
    public async Task What_nobody_can_make_room_for_holds_up_nobody_else()
    {
        MemoryEngine engine = new MemoryEngine(17 * Page, Page);
        using Work older = engine.Begin(new PageFileOptions(_directory));
        using Work younger = engine.Begin(new PageFileOptions(_directory));
        using Workspace holds = older.Open(new TotalsByKey.Nothing());
        List<Block> held = await new OtherLane().RunAsync(() => RentAsync(holds, 6));

        // Past what the younger is sure of, so that it comes after the older.
        using Workspace after = younger.Open(new TotalsByKey.Nothing());
        _ = await RentAsync(after, 5);
        using Workspace asks = older.Open(new TotalsByKey.Nothing());
        Task wait = RentWholeAsync(asks, 16);
        Assert.False(wait.IsCompleted, wait.Exception?.ToString());

        Assert.Single(await RentAsync(after, 1));

        Assert.False(wait.IsCompleted);
        after.Dispose();
        await ReturnAsync(holds, held);
        await wait;
    }

    /// <summary>
    /// A lane that keeps a state from going, and lacks more than is left beside it, is told at once: nobody's state is laid out for
    /// what the memory could only have if that lane let go of its own.
    /// </summary>
    [Fact]
    public async Task What_a_lane_itself_keeps_counts_in_what_the_memory_will_never_have()
    {
        MemoryEngine engine = new MemoryEngine(64 * Page, Page);
        using Work work = engine.Begin();
        using Work other = engine.Begin();
        KeptPages others = new KeptPages(other, other.NewSpool());
        others.Pages.AddRange(await RentAsync(others.Space, 5));
        bool fits = await new OtherLane().RunAsync(async () =>
        {
            using Workspace keeps = work.Open(new TotalsByKey.Nothing());
            _ = await RentAsync(keeps, 30);
            using (Step step = await keeps.StepAsync(Token))
            {
                keeps.IsPinned = true;
            }

            using Room room = work.OpenRoom();
            Assert.False(room.Account.TryTake(40 * Page));
            return await room.FitAsync(Token);
        });

        Assert.False(fits);
        Assert.Equal(5, others.Pages.Count);
        Assert.Equal(0, engine.State.LaidOut);
        others.Space.Dispose();
    }

    /// <summary>
    /// What the process holds beside the questions fills all it has, for a moment or for good: a question goes on all the same, as
    /// far as the least budget would let it, and no further, its own budget never passed.
    /// </summary>
    [Fact]
    public async Task A_question_goes_on_under_a_ceiling_that_fell_as_far_as_the_least_budget_goes()
    {
        const long Least = QueryMemoryBudget.LeastBytes;
        MovingCeiling process = new MovingCeiling(8 * Least);
        MemoryEngine engine = new MemoryEngine(process);
        MemoryCeiling budget = new MemoryCeiling(2 * Least, process);
        using Work host = engine.Begin();
        using Room fills = host.OpenRoom();
        Assert.True(fills.Owing.TryTake(4 * Least));
        using Work.Visit away = host.AtCaller();
        using Work asks = engine.Begin(budget, new PageFileOptions(_directory));
        process.Set(4 * Least);

        using Workspace grows = asks.Open(new TotalsByKey.Nothing());
        int pages = (int)(Least / asks.PageBytes);
        _ = await RentAsync(grows, pages).WaitAsync(TimeSpan.FromSeconds(30), Token);
        Assert.Equal(Least, budget.Taken);
    }

    /// <summary>
    /// Nobody can go on, and pages set aside lie in memory still: they go to the disk before anyone is told that there will never be
    /// room for what it asks.
    /// </summary>
    [Fact]
    public async Task What_was_set_aside_is_written_before_anyone_does_with_less()
    {
        MemoryEngine engine = new MemoryEngine(new MovingCeiling(QueryMemoryBudget.LeastBytes));
        int page = engine.PageBytes;
        using Work other = engine.Begin();
        using Room fills = other.OpenRoom();
        Assert.True(fills.Owing.TryTake(50 * page));
        using Work.Visit away = other.AtCaller();
        using Work work = engine.Begin(new PageFileOptions(_directory));
        KeptPages state = new KeptPages(work, work.NewSpool());
        state.Pages.AddRange(await RentAsync(state.Space, 8));
        await state.Space.EmptyAsync(Token);
        Assert.Equal(0, engine.State.Written);

        // Ten pages more that cannot go leave the states fewer than they begin with.
        bool fits = await new OtherLane().RunAsync(async () =>
        {
            using Room room = work.OpenRoom();
            return room.Account.TryTake(10 * page) || await room.FitAsync(Token);
        });

        Assert.True(fits, "A batch was cut, or its question failed, beside pages that could be written.");
        Assert.True(engine.State.Written > 0, "No page was written.");
        Assert.True(engine.State.Peak <= engine.Ceiling, $"{engine.State.Peak:N0} bytes held.");
        state.Space.Dispose();
    }

    /// <summary>
    /// Past half of the memory, a younger work's state waits for an older one's lanes to end; not when none of them computes: the
    /// older work may be waiting for the younger, whose question is a part of its own.
    /// </summary>
    [Fact]
    public async Task A_younger_work_is_held_back_by_no_work_that_only_waits()
    {
        MemoryEngine engine = new MemoryEngine(65 * Page, Page);
        using Work older = engine.Begin(new PageFileOptions(_directory));
        using Work younger = engine.Begin(new PageFileOptions(_directory));
        using Workspace holds = older.Open(new TotalsByKey.Nothing());
        _ = await RentAsync(holds, 26);

        using Workspace grows = younger.Open(new TotalsByKey.Nothing());
        List<Block> pages = await RentAsync(grows, 30).WaitAsync(TimeSpan.FromSeconds(30), Token);

        Assert.Equal(30, pages.Count);
        Assert.Equal(0, engine.State.LaidOut);
    }

    /// <summary>
    /// A state that waited for room was laid out for another work's need: it needs nothing any more, and goes on, although a
    /// work that came before it in the line meanwhile still waits there. The room goes to the work that had it laid out, not to
    /// the older one that asked meanwhile.
    /// </summary>
    [Fact]
    public async Task A_state_laid_out_while_it_waited_goes_on_at_once()
    {
        MemoryEngine engine = new MemoryEngine(32 * Page, Page);
        using Work oldest = engine.Begin(new PageFileOptions(_directory));
        using Work older = engine.Begin(new PageFileOptions(_directory));
        using Work younger = engine.Begin(new PageFileOptions(_directory));
        using Work youngest = engine.Begin(new PageFileOptions(_directory));
        using Workspace fills = oldest.Open(new TotalsByKey.Nothing());
        _ = await RentAsync(fills, 7);

        // The younger stays past what it is sure of once the state is gone, so that it comes after the older ones.
        using Workspace beside = younger.Open(new TotalsByKey.Nothing());
        _ = await RentAsync(beside, 5);
        Workspace first = oldest.Open(new TotalsByKey.Nothing());
        Task? firstWaits = null;
        KeptPages state = new KeptPages(younger, to: null) { OnToPages = () => firstWaits = RentWholeAsync(first, 16) };
        state.Pages.AddRange(await RentAsync(state.Space, 8));
        Workspace works = youngest.Open(new TotalsByKey.Nothing());
        _ = await RentAsync(works, 8);

        // The youngest is in the middle of a step, whose end the state waits for.
        Assert.True(works.TryHold());
        using (Step step = await state.Space.StepAsync(Token))
        {
            Assert.False(step.TryRent(6 * Page, out _));
        }

        Task goesOn = StepOnceAsync(state.Space, Token);
        Assert.False(goesOn.IsCompleted);

        Workspace asks = older.Open(new TotalsByKey.Nothing());
        Task alsoWaits = RentWholeAsync(asks, 6);
        await goesOn;

        Assert.Empty(state.Pages);
        Assert.NotNull(firstWaits);
        await alsoWaits;
        Assert.False(firstWaits.IsCompleted);

        // Disposed in the middle of its step, the youngest gives everything back as the step ends.
        works.Dispose();
        works.EndStep();
        asks.Dispose();
        await firstWaits;
        first.Dispose();
        state.Space.Dispose();
    }

    /// <summary>
    /// What a merge reads of its runs, laid out twice already, waits for its next page, and a younger lane that holds its batch waits
    /// for the pages to add it in: nothing else moves. The merge's goes, whose question is older, and nobody is told that it asks
    /// for too much: the lane adds its batch, gives it back, and the merge reads its pages again.
    /// </summary>
    [Fact]
    public async Task What_a_merge_reads_goes_for_a_lane_that_adds_its_batch()
    {
        MemoryEngine engine = new MemoryEngine(16 * Page, Page);
        using Work older = engine.Begin(new PageFileOptions(_directory));
        using Work younger = engine.Begin(new PageFileOptions(_directory));
        KeptPages merge = new KeptPages(older, to: null, isReader: true);
        for (int laid = 0; laid < 2; laid++)
        {
            merge.Pages.AddRange(await RentAsync(merge.Space, 1));
            await merge.Space.EmptyAsync(Token);
        }

        merge.Pages.AddRange(await RentAsync(merge.Space, 6));
        Assert.True(merge.Space.GaveNothing);
        Room batch = younger.OpenRoom();
        Assert.True(batch.TryStock(8 * Page));
        using (Step step = await merge.Space.StepAsync(Token))
        {
            Assert.False(step.TryRent(3 * Page, out _));
        }

        using Workspace table = younger.Open(new TotalsByKey.Nothing());
        Task reads = StepOnceAsync(merge.Space, Token);
        Task adds = RentWholeAsync(table, 2);
        await adds;

        Assert.Empty(merge.Pages);
        batch.Dispose();
        await reads;
        merge.Space.Dispose();
    }

    /// <summary>
    /// Under one budget nothing goes on but by the last resort; under another, of the same process, something always moves: its end
    /// would bring nothing back here, and nobody waits for it.
    /// </summary>
    [Fact]
    public async Task What_moves_under_another_budget_is_waited_for_by_nobody_here()
    {
        MemoryEngine engine = new MemoryEngine(64L << 20, 64 << 10);
        MemoryCeiling here = new MemoryCeiling(1L << 20, engine.Top);
        MemoryCeiling elsewhere = new MemoryCeiling(1L << 20, engine.Top);
        using Work other = engine.Begin(elsewhere);
        using Work small = engine.Begin(here, new PageFileOptions(_directory));
        using Work large = engine.Begin(here, new PageFileOptions(_directory));
        KeptPages state = new KeptPages(small, small.NewSpool());
        state.Pages.AddRange(await RentAsync(state.Space, 2));
        using Workspace asks = large.Open(new TotalsByKey.Nothing());
        engine.GoesOn(other, begins: true);
        try
        {
            await RentWholeAsync(asks, (14 * asks.Work.PageBytes) / Page).WaitAsync(TimeSpan.FromSeconds(10), Token);
        }
        finally
        {
            engine.GoesOn(other, begins: false);
        }

        Assert.Empty(state.Pages);
        Assert.False(here.IsMoving);
        Assert.False(engine.Top.IsMoving);
        state.Space.Dispose();
    }

    /// <summary>
    /// A state past half of the memory waits for an older work's end, as long as some lane computes. Not once it had another state go
    /// for the room it lacks: held back then, it would leave it to the merge it had go, which reads its pages again, and have them go
    /// again for good.
    /// </summary>
    [Fact]
    public async Task Who_had_a_state_go_takes_its_room()
    {
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        stop.CancelAfter(TimeSpan.FromSeconds(20));
        MemoryEngine engine = new MemoryEngine(64 * Page, Page);
        using Work oldest = engine.Begin(new PageFileOptions(_directory));
        using Work older = engine.Begin(new PageFileOptions(_directory));
        using Work younger = engine.Begin(new PageFileOptions(_directory));
        using Workspace holds = oldest.Open(new TotalsByKey.Nothing());
        _ = await RentAsync(holds, 8);
        using Workspace stays = older.Open(new TotalsByKey.Nothing());
        _ = await RentAsync(stays, 14);
        KeptPages grows = new KeptPages(older, older.NewSpool());
        grows.Pages.AddRange(await RentAsync(grows.Space, 24));
        KeptPages merge = new KeptPages(younger, to: null, isReader: true);
        for (int laid = 0; laid < 2; laid++)
        {
            // Of what it reads, its own layout would get it nowhere from here on.
            merge.Pages.AddRange(await RentAsync(merge.Space, 1));
            await merge.Space.EmptyAsync(Token);
        }

        TaskCompletionSource isRead = new TaskCompletionSource();
        Task<int> merging = new OtherLane().RunAsync(async () =>
        {
            // The batch it builds: what it holds of it comes back as it goes on.
            using Room batch = younger.OpenRoom();
            Assert.True(batch.Account.TryTake(2 * Page));
            for (int turn = 1; ; turn++)
            {
                while (merge.Pages.Count < 12)
                {
                    using Step step = await merge.Space.StepAsync(stop.Token);
                    while (merge.Pages.Count < 12 && step.TryRentPage(out Block page))
                    {
                        merge.Pages.Add(page);
                    }
                }

                isRead.TrySetResult();
                while (turn == 1 && engine.State.Waiting == 0)
                {
                    // It asks for more once the other waits: first, it would have the other's state go, and rightly.
                    stop.Token.ThrowIfCancellationRequested();
                    await Task.Yield();
                }

                using (Step step = await merge.Space.StepAsync(stop.Token))
                {
                    if (merge.Pages.Count == 12 && step.TryRent(8 * Page, out _))
                    {
                        return turn;
                    }
                }
            }
        });
        await isRead.Task.WaitAsync(stop.Token);
        int kept = 0;
        await new OtherLane().RunAsync(async () =>
        {
            for (bool rented = false; !rented;)
            {
                using Step step = await grows.Space.StepAsync(stop.Token);
                rented = step.TryRent(8 * Page, out _);
            }

            kept = grows.Pages.Count;
            grows.Space.Dispose();
            stays.Dispose();
            return true;
        });

        Assert.Equal(24, kept);
        Assert.InRange(await merging, 1, 20);
        merge.Space.Dispose();
    }

    /// <summary>
    /// Two lanes each read a table that stays, and wait for a batch the rest of the memory never holds; nor does it hold the pages
    /// and the batch of any of three merges. What they read goes for a lane once, not each time it comes back: the lane is then
    /// told to cut its batch, and everyone ends.
    /// </summary>
    [Fact]
    public async Task A_batch_the_others_never_make_room_for_is_cut()
    {
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        stop.CancelAfter(TimeSpan.FromSeconds(30));
        MemoryEngine engine = new MemoryEngine(64 * Page, Page);
        using Work oldest = engine.Begin(new PageFileOptions(_directory));
        using Work older = engine.Begin(new PageFileOptions(_directory));
        Work[] younger = [.. Enumerable.Range(0, 3).Select(_ => engine.Begin(new PageFileOptions(_directory)))];
        TaskCompletionSource isRead = new TaskCompletionSource();
        Workspace[] tables = [oldest.Open(new TotalsByKey.Nothing()), older.Open(new TotalsByKey.Nothing())];
        foreach (Workspace table in tables)
        {
            _ = await RentAsync(table, 25);
        }

        Task<int>[] reads = [ReadAsync(oldest, tables[0]), ReadAsync(older, tables[1])];
        int turns = (await Task.WhenAll(younger.Select(MergeAsync))).Max();
        int[] cuts = await Task.WhenAll(reads);
        Array.ForEach(younger, static work => work.Dispose());

        Assert.InRange(cuts.Max(), 1, 5);
        Assert.InRange(turns, 1, 100);

        // Thousands where a lane has them all go again and again.
        Assert.InRange(engine.State.LaidOut, 1, 2_000);

        // How many times its batch was cut.
        Task<int> ReadAsync(Work work, Workspace table) => new OtherLane().RunAsync(async () =>
        {
            using (Step step = await table.StepAsync(stop.Token))
            {
                table.IsPinned = true;
            }

            await isRead.Task.WaitAsync(stop.Token);
            using Room batch = work.OpenRoom();
            for (int cut = 0, pages = 24; ; cut++, pages /= 2)
            {
                if (batch.Account.TryTake(pages * Page) || (await batch.FitAsync(stop.Token) && batch.Account.TryTake(pages * Page)))
                {
                    batch.Account.Give(pages * Page);
                    table.Dispose();
                    return cut;
                }

                batch.Smaller();
            }
        });

        // How many times it read its pages before it held them and its batch at once.
        Task<int> MergeAsync(Work work) => new OtherLane().RunAsync(async () =>
        {
            KeptPages runs = new KeptPages(work, to: null, isReader: true);
            using Workspace space = runs.Space;
            using Room batch = work.OpenRoom();
            for (int turn = 1; ; turn++)
            {
                while (runs.Pages.Count < 8)
                {
                    using Step step = await space.StepAsync(stop.Token);
                    while (runs.Pages.Count < 8 && step.TryRentPage(out Block page))
                    {
                        runs.Pages.Add(page);
                    }
                }

                isRead.TrySetResult();
                Assert.True(batch.Account.TryTake(7 * Page) || (await batch.FitAsync(stop.Token) && batch.Account.TryTake(7 * Page)));
                using (Step step = await space.StepAsync(stop.Token))
                {
                    if (runs.Pages.Count == 8)
                    {
                        batch.Account.Give(7 * Page);
                        return turn;
                    }
                }

                batch.Account.Give(7 * Page);
                batch.Settle();
            }
        });
    }

    [Fact]
    public async Task A_step_that_asks_for_more_than_there_is_says_so()
    {
        MemoryEngine engine = new MemoryEngine(16 * Page, Page);
        using Work work = engine.Begin(new PageFileOptions(_directory));
        using Workspace space = work.Open(new TotalsByKey.Nothing());
        using (Step step = await space.StepAsync(Token))
        {
            Assert.False(step.TryRent(17 * Page, out _));
        }

        await Assert.ThrowsAsync<VortexMemoryException>(() => StepOnceAsync(space, Token));
    }

    [Fact]
    public async Task A_wait_ends_when_it_is_cancelled_and_leaves_nothing_behind()
    {
        MemoryEngine engine = new MemoryEngine(17 * Page, Page);
        using Work work = engine.Begin(new PageFileOptions(_directory));
        OtherLane other = new OtherLane();
        using Workspace holds = work.Open(new TotalsByKey.Nothing());
        _ = await other.RunAsync(() => RentAsync(holds, 8));
        using Workspace also = work.Open(new TotalsByKey.Nothing());
        _ = await other.RunAsync(() => RentAsync(also, 8));
        using Workspace waits = work.Open(new TotalsByKey.Nothing());
        using (Step step = await waits.StepAsync(Token))
        {
            Assert.False(step.TryRentPage(out _));
        }

        using CancellationTokenSource stop = new CancellationTokenSource();
        Task wait = StepOnceAsync(waits, stop.Token);
        Assert.False(wait.IsCompleted, wait.Exception?.ToString());
        await stop.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);
        Assert.Equal(0, engine.State.Waiting);
        Assert.Equal(16 * Page, engine.State.Taken);
    }

    [Fact]
    public async Task A_wait_ends_when_its_work_does()
    {
        MemoryEngine engine = new MemoryEngine(17 * Page, Page);
        using Work other = engine.Begin(new PageFileOptions(_directory));
        OtherLane lane = new OtherLane();
        using Workspace holds = other.Open(new TotalsByKey.Nothing());
        _ = await lane.RunAsync(() => RentAsync(holds, 8));
        using Workspace also = other.Open(new TotalsByKey.Nothing());
        _ = await lane.RunAsync(() => RentAsync(also, 8));
        Work work = engine.Begin(new PageFileOptions(_directory));
        Workspace waits = work.Open(new TotalsByKey.Nothing());
        using (Step step = await waits.StepAsync(Token))
        {
            Assert.False(step.TryRentPage(out _));
        }

        Task wait = StepOnceAsync(waits, Token);
        work.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => wait);
        Assert.Equal(0, engine.State.Waiting);
        Assert.Throws<ObjectDisposedException>(() => work.NewSpool());
    }

    [Fact]
    public async Task A_state_a_step_holds_is_given_back_as_the_step_ends()
    {
        MemoryEngine engine = new MemoryEngine(16 * Page, Page);
        Work work = engine.Begin(new PageFileOptions(_directory));
        Workspace space = work.Open(new TotalsByKey.Nothing());
        _ = await RentAsync(space, 4);
        using (Step step = await space.StepAsync(Token))
        {
            work.Dispose();
            Assert.Equal(4 * Page, engine.State.Taken);
        }

        Assert.Equal(0, engine.State.Taken);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => StepOnceAsync(space, Token));
    }

    /// <summary>
    /// The disk is full: whoever needed the room is told, the state that was being laid out keeps every group, and goes on
    /// with it once there is room there again.
    /// </summary>
    [Fact]
    public async Task A_full_disk_fails_who_asked_and_loses_nothing_of_what_was_leaving()
    {
        MemoryEngine engine = new MemoryEngine(128 * Page, Page);
        ScratchBudget disk = new ScratchBudget(6 * Page);
        using Work older = engine.Begin(new PageFileOptions(_directory, Budget: disk));
        using Work younger = engine.Begin(new PageFileOptions(_directory, Budget: disk));
        Spool[] packets = TotalsByKey.NewPackets(younger);
        TotalsTable table = new TotalsTable(packets, level: 0);
        using Workspace space = younger.Open(table);
        await TotalsByKey.OpenAsync(space, table, Token);
        await AddAsync(space, table, Enumerable.Range(0, 2_500));
        Assert.True(disk.TryReserve(4 * Page));

        using (Workspace asks = older.Open(new TotalsByKey.Nothing()))
        {
            await Assert.ThrowsAsync<VortexMemoryException>(() => RentAsync(asks, 110));
        }

        Assert.True(table.WentToPages);
        disk.Release(4 * Page);
        await AddAsync(space, table, Enumerable.Range(0, 2_500));
        await TotalsByKey.CloseAsync(space, table, Token);
        Dictionary<long, long> counts = [];
        foreach (Spool packet in packets)
        {
            using Workspace reader = younger.Open(new TotalsByKey.Nothing());
            while (await packet.TakeAsync(reader, Token) is { IsNone: false } page)
            {
                using Step step = await reader.StepAsync(Token);
                foreach (KeyTotal group in System.Runtime.InteropServices.MemoryMarshal.Cast<byte, KeyTotal>(step.Span(page.Page)[..page.Used]))
                {
                    counts[group.Key] = counts.GetValueOrDefault(group.Key) + group.Count;
                }

                Block done = page.Page;
                step.Return(ref done);
            }
        }

        Assert.Equal(2_500, counts.Count);
        Assert.All(counts, count => Assert.Equal(2, count.Value));
    }

    /// <summary>
    /// Its lane is done with a state, and lays it out, while the flow of who lacks its room is doing so and was refused a page:
    /// that one waits for it, and goes on.
    /// </summary>
    [Fact]
    public async Task A_state_its_lane_empties_while_it_is_laid_out_goes_whole()
    {
        MemoryEngine engine = new MemoryEngine(64 * Page, Page);
        using Work older = engine.Begin(new PageFileOptions(_directory));
        using Work younger = engine.Begin(new PageFileOptions(_directory));
        EmptiedMeanwhile state = new EmptiedMeanwhile();
        using Workspace space = younger.Open(state);
        state.Space = space;
        state.Pages.AddRange(await RentAsync(space, 20));

        using Workspace asks = older.Open(new TotalsByKey.Nothing());
        List<Block> pages = await RentAsync(asks, 60).WaitAsync(TimeSpan.FromSeconds(30), Token);

        Assert.Equal(60, pages.Count);
        Assert.NotNull(state.Emptying);
        await state.Emptying.WaitAsync(TimeSpan.FromSeconds(30), Token);
        Assert.Empty(state.Pages);
    }

    [Fact]
    public async Task A_state_that_fails_to_lay_itself_out_fails_its_owner_and_nobody_else()
    {
        MemoryEngine engine = new MemoryEngine(128 * Page, Page);
        using Work older = engine.Begin(new PageFileOptions(_directory));
        using Work younger = engine.Begin(new PageFileOptions(_directory));
        TotalsTable table = new TotalsTable(TotalsByKey.NewPackets(younger), level: 0) { OnToPages = () => throw new InvalidDataException("no page for this one") };
        Workspace space = younger.Open(table);
        await TotalsByKey.OpenAsync(space, table, Token);
        await AddAsync(space, table, Enumerable.Range(0, 2_000));

        using Workspace asks = older.Open(new TotalsByKey.Nothing());
        Task<List<Block>> asked = RentAsync(asks, 110);
        await Assert.ThrowsAsync<InvalidDataException>(() => StepOnceAsync(space, Token));
        space.Dispose();

        Assert.Equal(110, (await asked).Count);
    }

    [Fact]
    public async Task A_block_returned_cannot_be_opened_nor_returned_again()
    {
        MemoryEngine engine = new MemoryEngine(16 * Page, Page);
        using Work work = engine.Begin();
        using Workspace space = work.Open(new TotalsByKey.Nothing(), scratchBytes: 100);
        using Step step = await space.StepAsync(Token);
        Assert.True(step.TryRent(100, out Block block));
        Assert.Equal(-1, step.Span(block).IndexOfAnyExcept((byte)0));
        Block copy = block;
        step.Return(ref block);
        Assert.True(block.IsEmpty);
        Assert.True(step.TryRent(100, out Block other));
        Assert.Equal(copy.Place, other.Place);

        Assert.True(Throws(step, static (in Step step, Block block) => _ = step.Span(block), copy));
        Assert.True(Throws(step, static (in Step step, Block block) => step.Return(ref block), copy));
        Assert.True(Throws(step, static (in Step step, Block block) => _ = step.Span(default), copy));
        Assert.Equal(100, step.Scratch(100).Length);
        Assert.True(Throws(step, static (in Step step, Block block) => _ = step.Scratch(100), copy));
    }

    [Fact]
    public async Task A_step_that_finds_its_memory_allocates_nothing()
    {
        MemoryEngine engine = new MemoryEngine(16 * Page, Page);
        using Work work = engine.Begin();
        using Workspace space = work.Open(new TotalsByKey.Nothing());
        await StepOnceAsync(space, Token);

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int turn = 0; turn < 10_000; turn++)
        {
            using Step step = await space.StepAsync(CancellationToken.None);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    /// <summary>The ceiling of a process, which what else fills its memory lowers.</summary>
    private sealed class MovingCeiling(long limit) : MemoryCeiling(0)
    {
        private long _limit = limit;

        internal override long Limit => _limit;

        internal override bool Falls => true;

        internal void Set(long limit) => _limit = limit;
    }

    /// <summary>A state that is a list of full pages, and gives them all to a spool, or back for good without one, as a cache would.</summary>
    private sealed class KeptPages : ISpillable
    {
        private readonly Spool? _to;

        internal KeptPages(Work work, Spool? to, bool isReader = false)
        {
            _to = to;
            Space = isReader ? work.OpenReader(this) : work.Open(this);
        }

        internal Workspace Space { get; }

        internal List<Block> Pages { get; } = [];

        internal Action? OnToPages { get; init; }

        public bool ToPages(in Step step)
        {
            OnToPages?.Invoke();
            foreach (Block page in Pages)
            {
                Block given = page;
                _to?.Add(step, ref given, Page);
                step.Return(ref given);
            }

            Pages.Clear();
            return true;
        }
    }

    /// <summary>A state whose lane empties it just as its layout was refused what it asked for.</summary>
    private sealed class EmptiedMeanwhile : ISpillable
    {
        internal Workspace? Space { get; set; }

        internal List<Block> Pages { get; } = [];

        internal Task? Emptying { get; private set; }

        public bool ToPages(in Step step)
        {
            if (Emptying is null)
            {
                Assert.False(step.TryRent(8 * Page, out _));
                Emptying = Space!.EmptyAsync(Token).AsTask();
                return false;
            }

            foreach (Block page in Pages)
            {
                Block given = page;
                step.Return(ref given);
            }

            Pages.Clear();
            return true;
        }
    }

    private delegate void OnBlock(in Step step, Block block);

    private static bool Throws(in Step step, OnBlock act, Block block)
    {
        try
        {
            act(step, block);
            return false;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    private async Task AskAsync(MemoryEngine engine, int seed, bool stops)
    {
        Random random = new Random(seed);
        int keys = random.Next(50_000, 60_000);
        KeyTotal[][] lanes = new KeyTotal[random.Next(1, 4)][];
        Dictionary<long, KeyTotal> expected = [];
        for (int lane = 0; lane < lanes.Length; lane++)
        {
            lanes[lane] = new KeyTotal[random.Next(40_000, 60_000)];
            foreach (ref KeyTotal row in lanes[lane].AsSpan())
            {
                row = new KeyTotal(random.Next(keys), random.Next(1_000), 1);
                KeyTotal known = expected.GetValueOrDefault(row.Key);
                expected[row.Key] = new KeyTotal(row.Key, known.Total + row.Total, known.Count + 1);
            }
        }

        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        if (stops)
        {
            stop.CancelAfter(random.Next(1, 20));
        }

        using Work work = engine.Begin(new PageFileOptions(_directory, Seals: random.Next(3) == 0));
        Spool result = work.NewSpool();
        try
        {
            await TotalsByKey.RunAsync(work, lanes, result, stop.Token);
            Assert.Equal(expected, await TotalsByKey.ReadAsync(work, result, stop.Token));
        }
        catch (OperationCanceledException) when (stops)
        {
            Assert.True(stop.IsCancellationRequested);
        }
    }

    private static async Task<(TotalsTable Table, Workspace Space)> FillAsync(Work work, int groups)
    {
        TotalsTable table = new TotalsTable(TotalsByKey.NewPackets(work), level: 0);
        Workspace space = work.Open(table);
        await TotalsByKey.OpenAsync(space, table, Token);
        await AddAsync(space, table, Enumerable.Range(0, groups));
        return (table, space);
    }

    private static async Task AddAsync(Workspace space, TotalsTable table, IEnumerable<int> keys)
    {
        KeyTotal[] rows = [.. keys.Select(key => new KeyTotal(key, key, 1))];
        for (int at = 0; at < rows.Length;)
        {
            using Step step = await space.StepAsync(Token);
            at = table.Add(step, rows, at);
        }
    }

    private static async Task<List<Block>> RentAsync(Workspace space, int pages)
    {
        List<Block> rented = [];
        while (rented.Count < pages)
        {
            using Step step = await space.StepAsync(Token);
            while (rented.Count < pages && step.TryRentPage(out Block page))
            {
                rented.Add(page);
            }
        }

        return rented;
    }

    /// <summary>One block of <paramref name="pages"/> pages, asked for until there is room.</summary>
    private static async Task RentWholeAsync(Workspace space, int pages)
    {
        for (bool rented = false; !rented;)
        {
            using Step step = await space.StepAsync(Token);
            rented = step.TryRent(pages * Page, out _);
        }
    }

    private static async Task ReturnAsync(Workspace space, List<Block> pages)
    {
        using Step step = await space.StepAsync(Token);
        foreach (Block page in pages)
        {
            Block done = page;
            step.Return(ref done);
        }
    }

    private static async Task StepOnceAsync(Workspace space, CancellationToken cancellationToken)
    {
        using Step step = await space.StepAsync(cancellationToken);
    }
}
