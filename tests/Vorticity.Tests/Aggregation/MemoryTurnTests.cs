// The line a question's work waits in for memory (QueryMemoryBudget.TurnAsync, MemoryStep): served in its order as memory is
// given back, under whichever budget it was; never left waiting once nothing goes on that would give any back, the first of
// the line then going past the ceiling, one at a time; and left at once by a wait that is cancelled.
using System;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Aggregating;
using Xunit;

namespace Vorticity.Tests.Aggregation;

public sealed class MemoryTurnTests
{
    private const long Mib = 1L << 20;

    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(10);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A budget of its own ceiling under the process's, as a host's is.</summary>
    private static QueryMemoryBudget Budget(long ceiling) => new QueryMemoryBudget(ceiling, QueryMemoryBudget.Process);

    [Fact]
    public async Task TheLineIsServedInItsOrderAsMemoryIsGivenBack()
    {
        QueryMemoryBudget budget = Budget(Mib);
        using QueryMemory holder = new QueryMemory(budget);
        using QueryMemory.Doing running = holder.Runs();
        Assert.True(holder.TryGrow(Mib));
        using QueryMemory first = new QueryMemory(budget);
        using QueryMemory second = new QueryMemory(budget);
        using MemoryStep large = first.Step();
        using MemoryStep small = second.Step();
        Task<bool> one = large.HoldAsync(Mib / 2, Ct).AsTask();
        Task<bool> two = small.HoldAsync(Mib / 8, Ct).AsTask();

        // Room for the second, which does not pass the first.
        holder.Shrink(Mib / 4);
        Assert.False(one.IsCompleted);
        Assert.False(two.IsCompleted);
        holder.Shrink(Mib / 4);
        Assert.True(await one.WaitAsync(Soon, Ct));
        Assert.False(two.IsCompleted);
        holder.Shrink(Mib / 8);
        Assert.True(await two.WaitAsync(Soon, Ct));
        Assert.Equal(Mib, budget.ReservedBytes);
        Assert.Equal(Mib, budget.PeakBytes);
    }

    /// <summary>
    /// The room a piece of work goes on by, holding nothing of it, is no one else's until it is done: reserved by the lanes that
    /// waited while four others folded a batch by it, it took a budget past its ceiling by a quarter.
    /// </summary>
    [Fact]
    public async Task TheRoomAPieceGoesOnByIsLeftToIt()
    {
        QueryMemoryBudget budget = Budget(Mib);
        using QueryMemory question = new QueryMemory(budget);
        using MemoryStep folds = question.Step();
        using MemoryStep waits = question.Step();
        Assert.True(folds.Sees(Mib * 3 / 4));
        Assert.False(waits.Sees(Mib / 2));
        Assert.False(waits.Holds(Mib / 2));
        Task<bool> held = waits.HoldAsync(Mib / 2, Ct).AsTask();
        Assert.False(held.IsCompleted);
        Assert.Equal(0, budget.ReservedBytes);

        // It took some of the room it saw, and leaves the rest to the line.
        Assert.True(folds.TryGrow(Mib / 4));
        folds.GiveBackAhead();
        Assert.True(await held.WaitAsync(Soon, Ct));
        Assert.Equal(Mib * 3 / 4, budget.ReservedBytes);
        Assert.Equal(Mib * 3 / 4, budget.PeakBytes);
        question.Shrink(Mib / 4);
    }

    /// <summary>
    /// Work under way goes on by the room there is while the first of the line waits for more than that; once the first would
    /// fit but for the room gone on by, it is left to it.
    /// </summary>
    [Fact]
    public async Task WorkUnderWayGoesOnByTheRoomTheFirstDoesNotFitIn()
    {
        QueryMemoryBudget budget = Budget(Mib);
        using QueryMemory holder = new QueryMemory(budget);
        using QueryMemory.Doing running = holder.Runs();
        Assert.True(holder.TryGrow(Mib / 2));
        using QueryMemory question = new QueryMemory(budget);
        using MemoryStep waits = question.Step();
        using MemoryStep folds = question.Step();
        using MemoryStep other = question.Step();
        Task<bool> held = waits.HoldAsync(Mib * 3 / 4, Ct).AsTask();
        Assert.False(folds.Holds(Mib / 4));
        Assert.True(folds.Sees(Mib / 4));
        Assert.False(other.Sees(Mib / 2));

        // What is given back would hold the first, once the room gone on by is left: none goes on by it any more.
        holder.Shrink(Mib / 4);
        Assert.False(held.IsCompleted);
        Assert.False(other.Sees(Mib / 8));
        folds.GiveBackAhead();
        Assert.True(await held.WaitAsync(Soon, Ct));
        Assert.Equal(Mib, budget.ReservedBytes);
        Assert.Equal(Mib, budget.PeakBytes);
    }

    /// <summary>
    /// The question that began first is served first, whenever it was refused: served in the order they were refused, the
    /// questions took turns a block at a time, each keeping what it held, and none ended.
    /// </summary>
    [Fact]
    public void ALaneMoreHasAPartOfTheShareWorthItsTable()
    {
        using QueryMemory alone = new QueryMemory(Budget(8 * Mib));
        Assert.True(alone.HasRoomForOneMore(7));
        Assert.False(alone.HasRoomForOneMore(8));

        QueryMemoryBudget shared = Budget(8 * Mib);
        using QueryMemory first = new QueryMemory(shared);
        using QueryMemory second = new QueryMemory(shared);
        Assert.True(first.TryGrow(Mib));
        Assert.True(second.TryGrow(Mib));
        Assert.True(first.HasRoomForOneMore(3));
        Assert.False(first.HasRoomForOneMore(4));

        // Nor is there one once the budget has no room, however large the share.
        Assert.True(first.TryGrow(6 * Mib));
        Assert.False(first.HasRoomForOneMore(1));
    }

    [Fact]
    public async Task AnOlderQuestionPassesAYoungerOneThatWaitsAlready()
    {
        QueryMemoryBudget budget = Budget(Mib);
        using QueryMemory holder = new QueryMemory(budget);
        using QueryMemory.Doing running = holder.Runs();
        Assert.True(holder.TryGrow(Mib));
        using QueryMemory older = new QueryMemory(budget);
        using QueryMemory younger = new QueryMemory(budget);
        using QueryMemory youngest = new QueryMemory(budget);
        using MemoryStep first = older.Step();
        using MemoryStep second = younger.Step();
        using MemoryStep third = youngest.Step();
        Task<bool> last = third.HoldAsync(Mib / 4, Ct).AsTask();
        Task<bool> next = second.HoldAsync(Mib / 4, Ct).AsTask();
        Task<bool> one = first.HoldAsync(Mib / 4, Ct).AsTask();
        holder.Shrink(Mib / 4);
        Assert.True(await one.WaitAsync(Soon, Ct));
        Assert.False(next.IsCompleted);
        holder.Shrink(Mib / 4);
        Assert.True(await next.WaitAsync(Soon, Ct));
        Assert.False(last.IsCompleted);
        holder.Shrink(Mib / 4);
        Assert.True(await last.WaitAsync(Soon, Ct));
        Assert.Equal(Mib, budget.ReservedBytes);
    }

    /// <summary>
    /// Past a ceiling the process bounds, the work that cannot stop takes a thirty-second of it more, and the first of the line,
    /// once nothing else goes on, a sixteenth: a room of its own to write what it holds to the scratch.
    /// </summary>
    [Fact]
    public async Task HalfOfTheMarginPastTheProcessIsLeftToTheFirstOfTheLine()
    {
        QueryMemoryBudget budget = new QueryMemoryBudget(Mib, QueryMemoryBudget.Process) { BoundsAsProcess = true };
        using QueryMemory question = new QueryMemory(budget);
        Assert.True(question.TryGrow(Mib));
        Assert.True(question.TryForce(Mib / 32));
        Assert.False(question.TryForce(4096));
        using MemoryStep step = question.Step();
        Assert.True(await step.HoldAsync(Mib / 64, Ct));
        Assert.True(await step.HoldAsync(Mib / 32, Ct));
        Assert.False(await step.HoldAsync(Mib / 16, Ct));
        Assert.Equal(Mib + (Mib / 16), budget.ReservedBytes);
    }

    /// <summary>
    /// The questions that wait each hold groups they can write to the scratch: the youngest is told to give its own back, once,
    /// the oldest served from them, rather than each keep what the others wait for.
    /// </summary>
    [Fact]
    public async Task TheYoungestThatWaitsGivesBackWhatItHoldsToTheOldest()
    {
        QueryMemoryBudget budget = new QueryMemoryBudget(Mib, QueryMemoryBudget.Process) { BoundsAsProcess = true };
        using QueryMemory oldest = new QueryMemory(budget);
        using QueryMemory middle = new QueryMemory(budget);
        using QueryMemory youngest = new QueryMemory(budget);
        Assert.True(oldest.TryGrow(Mib / 4));
        Assert.True(middle.TryGrow(Mib / 4));
        Assert.True(youngest.TryGrow(Mib / 2));
        using MemoryStep first = oldest.Step();
        using MemoryStep second = middle.Step();
        using MemoryStep third = youngest.Step();
        Task<bool> last = third.RoomAsync(Mib / 8, Ct, gives: Mib / 4).AsTask();
        Task<bool> next = second.RoomAsync(Mib / 8, Ct, gives: Mib / 4).AsTask();
        Task<bool> one = first.RoomAsync(Mib / 2, Ct, gives: Mib / 4).AsTask();

        Assert.False(await last.WaitAsync(Soon, Ct));
        Assert.True(third.ToldToGive);
        Assert.False(one.IsCompleted);
        Assert.False(next.IsCompleted);
        youngest.Shrink(Mib / 2);
        Assert.True(await one.WaitAsync(Soon, Ct));
        Assert.False(first.ToldToGive);
        Assert.False(next.IsCompleted);
        Assert.Equal(Mib, budget.ReservedBytes);
    }

    /// <summary>
    /// Others go on, and may for long: a question that waits, begun after the first of the line, is told to give back what it
    /// holds all the same, which it does nothing with; one at a time, and none for a question that began before.
    /// </summary>
    [Fact]
    public async Task AYoungerThatWaitsGivesBackWhileOthersGoOn()
    {
        QueryMemoryBudget budget = new QueryMemoryBudget(Mib, QueryMemoryBudget.Process) { BoundsAsProcess = true };
        using QueryMemory goingOn = new QueryMemory(budget);
        using QueryMemory older = new QueryMemory(budget);
        using QueryMemory asking = new QueryMemory(budget);
        using QueryMemory younger = new QueryMemory(budget);
        using QueryMemory youngest = new QueryMemory(budget);
        Assert.True(older.TryGrow(Mib / 2));
        Assert.True(younger.TryGrow(Mib / 4));
        Assert.True(youngest.TryGrow(Mib / 4));
        using QueryMemory.Doing running = goingOn.Runs();
        using MemoryStep first = older.Step();
        using MemoryStep second = asking.Step();
        using MemoryStep third = younger.Step();
        using MemoryStep fourth = youngest.Step();
        Task<bool> last = fourth.RoomAsync(Mib / 8, Ct, gives: Mib / 4).AsTask();
        Task<bool> next = third.RoomAsync(Mib / 8, Ct, gives: Mib / 4).AsTask();
        Task<bool> one = second.RoomAsync(Mib / 2, Ct).AsTask();

        Assert.False(await last.WaitAsync(Soon, Ct));
        Assert.True(fourth.ToldToGive);
        Assert.False(next.IsCompleted);
        youngest.Shrink(Mib / 4);
        Assert.False(next.IsCompleted);

        // What it held is given back and it waits again: the next is told, the room it left not being enough.
        Task<bool> again = fourth.RoomAsync(Mib / 8, Ct).AsTask();
        Assert.False(await next.WaitAsync(Soon, Ct));
        younger.Shrink(Mib / 4);
        Assert.True(await one.WaitAsync(Soon, Ct));
        Assert.False(again.IsCompleted);

        // The first to begin waits now: none is told to give for one that began after it.
        Task<bool> before = first.RoomAsync(Mib / 8, Ct, gives: Mib / 2).AsTask();
        Assert.False(before.IsCompleted);
        Assert.False(first.ToldToGive);
        second.GiveBackAhead();
        Assert.True(await before.WaitAsync(Soon, Ct));
        Assert.True(await again.WaitAsync(Soon, Ct));
    }

    /// <summary>
    /// Told to give back little, a question writes a run that relieves no one: the youngest of those that hold what is worth
    /// one is told, not the youngest of all.
    /// </summary>
    [Fact]
    public async Task ThoseThatHoldLittleAreLeftAlone()
    {
        QueryMemoryBudget budget = new QueryMemoryBudget(Mib, QueryMemoryBudget.Process) { BoundsAsProcess = true };
        using QueryMemory oldest = new QueryMemory(budget);
        using QueryMemory large = new QueryMemory(budget);
        using QueryMemory little = new QueryMemory(budget);
        Assert.True(large.TryGrow(Mib - (Mib / 32)));
        Assert.True(little.TryGrow(Mib / 32));
        using MemoryStep first = oldest.Step();
        using MemoryStep second = large.Step();
        using MemoryStep third = little.Step();
        Task<bool> last = third.RoomAsync(Mib / 8, Ct, gives: Mib / 32).AsTask();
        Task<bool> next = second.RoomAsync(Mib / 8, Ct, gives: Mib - (Mib / 32)).AsTask();
        Task<bool> one = first.RoomAsync(Mib / 2, Ct).AsTask();

        Assert.False(await next.WaitAsync(Soon, Ct));
        Assert.True(second.ToldToGive);
        Assert.False(last.IsCompleted);
        large.Shrink(Mib - (Mib / 32));
        Assert.True(await one.WaitAsync(Soon, Ct));
        Assert.True(await last.WaitAsync(Soon, Ct));
    }

    /// <summary>
    /// What is short is a limit some budgets of the process lie under: the questions under it alone are told to give back what
    /// they hold, for what one of another host's holds would make no room there.
    /// </summary>
    [Fact]
    public async Task AQuestionUnderAnotherLimitIsNotToldToGiveBack()
    {
        QueryMemoryBudget limit = new QueryMemoryBudget(Mib, QueryMemoryBudget.Process) { BoundsAsProcess = true };
        QueryMemoryBudget under = new QueryMemoryBudget(8 * Mib, limit);
        QueryMemoryBudget beside = new QueryMemoryBudget(8 * Mib, limit);
        QueryMemoryBudget apart = new QueryMemoryBudget(Mib, QueryMemoryBudget.Process);
        using QueryMemory oldest = new QueryMemory(under);
        using QueryMemory younger = new QueryMemory(beside);
        using QueryMemory goingOn = new QueryMemory(apart);
        using QueryMemory youngest = new QueryMemory(apart);
        Assert.True(oldest.TryGrow(Mib / 2));
        Assert.True(younger.TryGrow(Mib / 2));
        Assert.True(youngest.TryGrow(Mib));
        using QueryMemory.Doing running = goingOn.Runs();
        using MemoryStep first = oldest.Step();
        using MemoryStep second = younger.Step();
        using MemoryStep third = youngest.Step();
        Task<bool> unrelated = third.RoomAsync(Mib / 8, Ct, gives: Mib / 4).AsTask();
        Task<bool> last = second.RoomAsync(Mib / 8, Ct, gives: Mib / 4).AsTask();
        Task<bool> one = first.RoomAsync(Mib / 2, Ct, gives: Mib / 4).AsTask();

        Assert.False(await last.WaitAsync(Soon, Ct));
        Assert.False(unrelated.IsCompleted);
        younger.Shrink(Mib / 2);
        Assert.True(await one.WaitAsync(Soon, Ct));
        Assert.False(unrelated.IsCompleted);
    }

    /// <summary>
    /// What stands in the way of the one question that goes on is a batch another's reader has in hand: it goes past the margin rather
    /// than fail, one question at a time, and not for more than the limit by itself.
    /// </summary>
    [Fact]
    public async Task TheOneThatGoesOnIsNotRefusedForWhatAReaderHasInHand()
    {
        QueryMemoryBudget budget = new QueryMemoryBudget(Mib, QueryMemoryBudget.Process) { BoundsAsProcess = true };
        using QueryMemory read = new QueryMemory(budget);
        Assert.True(read.TryGrow(Mib));
        using QueryMemory asking = new QueryMemory(budget);
        using MemoryStep step = asking.Step();
        Assert.False(await step.HoldAsync(Mib + 4096, Ct).AsTask().WaitAsync(Soon, Ct));
        Assert.True(await step.HoldAsync(Mib / 2, Ct).AsTask().WaitAsync(Soon, Ct));
        Assert.Equal(Mib + (Mib / 2), budget.ReservedBytes);
        step.Keep();

        // Past the margin already: the next is refused.
        using QueryMemory another = new QueryMemory(budget);
        using MemoryStep beside = another.Step();
        using (asking.Outside())
        {
            Assert.False(await beside.HoldAsync(Mib / 2, Ct).AsTask().WaitAsync(Soon, Ct));
        }

        read.Shrink(Mib);
        Assert.True(await beside.HoldAsync(Mib / 2, Ct).AsTask().WaitAsync(Soon, Ct));
    }

    [Fact]
    public async Task OnceEveryQuestionWaitsTheFirstGoesPastTheCeilingAndTheNextOnceItEnds()
    {
        QueryMemoryBudget budget = Budget(Mib);
        using QueryMemory first = new QueryMemory(budget);
        using QueryMemory second = new QueryMemory(budget);
        Assert.True(first.TryGrow(Mib / 2));
        Assert.True(second.TryGrow(Mib / 2));
        MemoryStep one = first.Step();
        using MemoryStep two = second.Step();
        Task<bool> waiting = one.HoldAsync(Mib / 4, Ct).AsTask();
        Assert.False(waiting.IsCompleted);

        // Its question's own last work waits now: the first is served, and the second waits on it.
        Task<bool> next = two.HoldAsync(Mib / 4, Ct).AsTask();
        Assert.True(await waiting.WaitAsync(Soon, Ct));
        Assert.False(next.IsCompleted);
        Assert.Equal(Mib + (Mib / 4), budget.ReservedBytes);
        one.Dispose();
        Assert.True(await next.WaitAsync(Soon, Ct));
        Assert.Equal(Mib + (Mib / 4), budget.PeakBytes);
    }

    [Fact]
    public async Task AWaitCancelledLeavesTheLineAndHoldsNothing()
    {
        QueryMemoryBudget budget = Budget(Mib);
        using QueryMemory holder = new QueryMemory(budget);
        using QueryMemory.Doing running = holder.Runs();
        Assert.True(holder.TryGrow(Mib));
        using QueryMemory first = new QueryMemory(budget);
        using QueryMemory second = new QueryMemory(budget);
        using MemoryStep left = first.Step();
        using MemoryStep kept = second.Step();
        using CancellationTokenSource leaving = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        Task<bool> cancelled = left.HoldAsync(Mib / 2, leaving.Token).AsTask();
        Task<bool> waiting = kept.HoldAsync(Mib / 4, Ct).AsTask();
        holder.Shrink(Mib / 4);
        Assert.False(waiting.IsCompleted);
        await leaving.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        Assert.True(await waiting.WaitAsync(Soon, Ct));
        Assert.Equal(0, first.Held);
        Assert.Equal(Mib, budget.ReservedBytes);
    }

    /// <summary>What stands in the way is the ceiling both budgets lie under, and what goes back does under the other one.</summary>
    [Fact]
    public async Task ARoomMadeUnderAnotherBudgetServesTheLine()
    {
        QueryMemoryBudget parent = Budget(Mib);
        QueryMemoryBudget budget = parent.HardChild(Mib);
        QueryMemoryBudget other = parent.HardChild(Mib);
        using QueryMemory holder = new QueryMemory(other);
        using QueryMemory.Doing running = holder.Runs();
        Assert.True(holder.TryGrow(Mib));
        using QueryMemory asking = new QueryMemory(budget);
        using MemoryStep step = asking.Step();
        Task<bool> waiting = step.HoldAsync(Mib / 2, Ct).AsTask();
        Assert.False(waiting.IsCompleted);
        holder.Shrink(Mib / 2);
        Assert.True(await waiting.WaitAsync(Soon, Ct));
        Assert.Equal(Mib, parent.ReservedBytes);
        Assert.Equal(Mib, parent.PeakBytes);
    }

    /// <summary>A question whose reader has a batch in hand, or that reads another's result, may be what the one that waits holds up.</summary>
    [Fact]
    public async Task AQuestionThatWaitsOnTheOutsideDoesNotHoldUpTheLine()
    {
        QueryMemoryBudget budget = Budget(Mib);
        using QueryMemory outer = new QueryMemory(budget);
        using QueryMemory.Doing running = outer.Runs();
        Assert.True(outer.TryGrow(Mib));
        using QueryMemory inner = new QueryMemory(budget);
        using MemoryStep step = inner.Step();
        Task<bool> waiting = step.HoldAsync(Mib / 2, Ct).AsTask();
        Assert.False(waiting.IsCompleted);
        using (outer.Outside())
        {
            Assert.True(await waiting.WaitAsync(Soon, Ct));
        }

        Assert.Equal(Mib + (Mib / 2), budget.ReservedBytes);
    }

    /// <summary>A job at the head of the line waits for what the question behind it holds: the question goes on, and the job is served as it ends.</summary>
    [Fact]
    public async Task AQuestionPassesAJobThatWaitsForWhatItHolds()
    {
        QueryMemoryBudget budget = Budget(Mib);
        QueryMemory asking = new QueryMemory(budget);
        Assert.True(asking.TryGrow(3 * Mib / 4));
        Task<MemoryGrant?> job = budget.ReserveAsync(Mib / 2, Ct).AsTask();
        using MemoryStep step = asking.Step();
        Assert.True(await step.HoldAsync(Mib / 2, Ct).AsTask().WaitAsync(Soon, Ct));
        Assert.False(job.IsCompleted);
        asking.Dispose();
        MemoryGrant grant = (await job.WaitAsync(Soon, Ct))!;
        Assert.Equal(Mib / 2, budget.ReservedBytes);
        grant.Release();
    }

    /// <summary>Refused twice, a piece of work starts again with more than it held each time, whatever it held the second.</summary>
    [Fact]
    public async Task APieceOfWorkRefusedStartsAgainWithWhatItHeldAndTheBlockRefused()
    {
        QueryMemoryBudget budget = Budget(Mib);
        using QueryMemory memory = new QueryMemory(budget);
        using MemoryStep step = memory.Step();
        Assert.False(step.TryGrow(2 * Mib));
        step.Refused(held: 300_000, refused: 100_000);
        Assert.Equal(400_000, step.Asked);
        Assert.True(await step.HoldAsync(step.Asked, Ct));
        Assert.Equal(400_000, memory.Held);
        Assert.True(step.TryGrow(300_000));
        Assert.Equal(400_000, memory.Held);
        Assert.Equal(100_000, step.Ahead);
        memory.Shrink(300_000);
        step.Refused(held: 200_000, refused: 50_000);
        Assert.Equal(450_000, step.Asked);
        Assert.Equal(0, memory.Held);
    }
}
