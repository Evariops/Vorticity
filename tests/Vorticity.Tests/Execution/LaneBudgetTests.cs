using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Execution;
using Xunit;

namespace Vorticity.Tests.Execution;

/// <summary>
/// The lanes of a session, taken without a lock: a lane given back goes to the work that waits for one first, never to a
/// taker past it; a wait cancelled leaves its turn and takes no lane; no lane is lost or given twice under many takers and
/// waiters; and the time the lanes are held is counted only when asked.
/// </summary>
public sealed class LaneBudgetTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Two works wait on a budget of one lane: the lane given back goes to the first, then to the second, and no taker passes them.</summary>
    [Fact]
    public async Task ALaneGivenBackGoesToTheOldestWaiterAndNotToATaker()
    {
        LaneBudget budget = new LaneBudget(1);
        Assert.True(budget.TryEnter(out long held));
        ValueTask<long> first = budget.EnterAsync(Ct);
        ValueTask<long> second = budget.EnterAsync(Ct);
        Assert.False(first.IsCompleted);
        Assert.False(second.IsCompleted);
        Assert.Equal(2, budget.Waiting);

        budget.Exit(held);
        long firstEntered = await first.AsTask().WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.False(second.IsCompleted);
        Assert.Equal(1, budget.Held);
        Assert.False(budget.TryEnter(out _), "a taker took the lane past the waiter");

        budget.Exit(firstEntered);
        long secondEntered = await second.AsTask().WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.Equal(0, budget.Waiting);
        budget.Exit(secondEntered);
        await LaneCrewTests.AssertEveryLaneBackAsync(budget);
    }

    /// <summary>A wait cancelled before a lane comes ends canceled, leaves its turn to the next, and takes no lane.</summary>
    [Fact]
    public async Task AWaitCancelledLeavesItsTurnAndTakesNoLane()
    {
        LaneBudget budget = new LaneBudget(1);
        Assert.True(budget.TryEnter(out long held));
        using CancellationTokenSource cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        ValueTask<long> cancelled = budget.EnterAsync(cancel.Token);
        ValueTask<long> after = budget.EnterAsync(Ct);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await cancelled);
        Assert.Equal(1, budget.Waiting);

        budget.Exit(held);
        long entered = await after.AsTask().WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.Equal(1, budget.Held);
        budget.Exit(entered);
        await LaneCrewTests.AssertEveryLaneBackAsync(budget);
    }

    /// <summary>
    /// Sixteen works take three lanes two thousand times each, half of them by a take that does not wait, half by a wait:
    /// no more than three are ever held, every wait ends, and every lane comes back. A lane lost between a give and a wait
    /// leaves a waiter waiting, which the time limit fails.
    /// </summary>
    [Fact]
    public async Task ManyTakersAndWaitersLoseNoLaneAndPassNoBound()
    {
        LaneBudget budget = new LaneBudget(3);
        int inside = 0;
        int most = 0;
        int ran = 0;
        Task[] works = [.. Enumerable.Range(0, 16).Select(work => Task.Run(
            async () =>
            {
                for (int i = 0; i < 2_000; i++)
                {
                    long entered;
                    if (work % 2 == 0)
                    {
                        if (!budget.TryEnter(out entered))
                        {
                            continue;
                        }
                    }
                    else
                    {
                        entered = await budget.EnterAsync(Ct);
                    }

                    int now = Interlocked.Increment(ref inside);
                    int seen;
                    while (now > (seen = Volatile.Read(ref most)) && Interlocked.CompareExchange(ref most, now, seen) != seen)
                    {
                    }

                    Interlocked.Decrement(ref inside);
                    Interlocked.Increment(ref ran);
                    budget.Exit(entered);
                }
            },
            Ct))];
        await Task.WhenAll(works).WaitAsync(TimeSpan.FromSeconds(60), Ct);
        Assert.True(most <= budget.Lanes, $"{most} lanes held at once of {budget.Lanes}");
        Assert.True(budget.PeakHeld <= budget.Lanes);
        Assert.True(ran >= 8 * 2_000, $"{ran} works ran, fewer than the waits alone");
        Assert.Equal(0, budget.Waiting);
        Assert.Equal(0, budget.Held);
        await LaneCrewTests.AssertEveryLaneBackAsync(budget);
    }

    /// <summary>The time a lane is held is counted only once asked for: no clock is read until then.</summary>
    [Fact]
    public void TheTimeHeldIsCountedOnlyWhenAsked()
    {
        LaneBudget budget = new LaneBudget(1);
        Assert.True(budget.TryEnter(out long entered));
        Assert.Equal(0, entered);
        budget.Exit(entered);
        Assert.Equal(0, budget.HeldTicks);

        budget.TimesHolds = true;
        Assert.True(budget.TryEnter(out entered));
        Assert.NotEqual(0, entered);

        // Held until the clock has moved, which a clock of 100 ns may not have done by the next line.
        while (Stopwatch.GetTimestamp() == entered)
        {
        }

        budget.Exit(entered);
        Assert.True(budget.HeldTicks > 0);
    }

    /// <summary>Lanes added go at once to the works that wait; lanes taken away are given back by those that hold them, to no one until they are as few as there are.</summary>
    [Fact]
    public async Task TheLanesFollowTheirNumberAsItChanges()
    {
        LaneBudget budget = new LaneBudget(1);
        long first = await budget.EnterAsync(Ct);
        Task<long> second = budget.EnterAsync(Ct).AsTask();
        Task<long> third = budget.EnterAsync(Ct).AsTask();
        Task<long> fourth = budget.EnterAsync(Ct).AsTask();
        Assert.False(second.IsCompleted);

        budget.Resize(3);
        await Task.WhenAll(second, third).WaitAsync(Eventually.Patience, Ct);
        Assert.False(fourth.IsCompleted);
        Assert.Equal(3, budget.Held);

        budget.Resize(1);
        Assert.True(budget.Crowded);
        budget.Exit(first);
        budget.Exit(await second);
        Assert.False(fourth.IsCompleted, "a lane past the number went to a work that waits");
        Assert.Equal(1, budget.Held);
        budget.Exit(await third);
        budget.Exit(await fourth.WaitAsync(Eventually.Patience, Ct));
        Assert.Equal(0, budget.Held);
    }
}
