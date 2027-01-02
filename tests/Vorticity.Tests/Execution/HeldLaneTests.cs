using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Execution;
using Xunit;

namespace Vorticity.Tests.Execution;

public sealed class HeldLaneTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// A flow back from a wait inside its work goes on at once, past the count when its lane went to another meanwhile: the
    /// next lane given back makes up for it, and goes to no work that waits.
    /// </summary>
    [Fact]
    public async Task AFlowBackFromAWaitGoesOnPastTheCountWhichTheNextLaneGivenBackMakesUpFor()
    {
        LaneBudget budget = new LaneBudget(1);
        HeldLane held = new HeldLane(budget, await budget.EnterAsync(Ct));
        held.Leave();
        held.Leave();
        Assert.Equal(0, budget.Held);
        Assert.True(budget.TryEnter(out long other));

        held.Retake();
        held.Retake();
        Assert.Equal(2, budget.Held);
        Assert.True(budget.Crowded);
        Assert.True(held.MustStandAside);

        Task<long> waiting = budget.EnterAsync(Ct).AsTask();
        budget.Exit(other);
        Assert.False(waiting.IsCompleted);
        Assert.Equal(1, budget.Held);
        Assert.False(budget.Crowded);

        held.Exit();
        budget.Exit(await waiting.WaitAsync(TimeSpan.FromSeconds(30), Ct));
        Assert.Equal(0, budget.Held);
    }

    /// <summary>A flow that had its slice stands aside for the work that waits, and goes on once that work gives the lane back.</summary>
    [Fact]
    public async Task AFlowThatHadItsSliceLetsTheWorkThatWaitsGoFirst()
    {
        LaneBudget budget = new LaneBudget(1);
        HeldLane held = new HeldLane(budget, await budget.EnterAsync(Ct));
        Task<long> waiting = budget.EnterAsync(Ct).AsTask();
        await Eventually.HoldsAsync(() => held.MustStandAside, Ct);

        ValueTask aside = held.StandAsideAsync(Ct);
        long entered = await waiting.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.False(aside.IsCompleted);
        budget.Exit(entered);
        await aside.AsTask().WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.Equal(1, budget.Held);
        held.Exit();
        Assert.Equal(0, budget.Held);
    }

    /// <summary>
    /// Three reads of one flow, which share its lane, stand aside together, as those of a top's objects do: each goes on, and
    /// the flow holds one lane, not one a read.
    /// </summary>
    [Fact]
    public async Task ReadsOfOneFlowThatStandAsideTogetherTakeOneLaneBack()
    {
        LaneBudget budget = new LaneBudget(1);
        HeldLane held = new HeldLane(budget, await budget.EnterAsync(Ct));
        Task<long> waiting = budget.EnterAsync(Ct).AsTask();
        Task[] reads = [.. Enumerable.Range(0, 3).Select(_ => held.StandAsideAsync(Ct).AsTask())];

        budget.Exit(await waiting.WaitAsync(TimeSpan.FromSeconds(30), Ct));
        await Task.WhenAll(reads).WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.Equal(1, budget.Held);
        held.Exit();
        Assert.Equal(0, budget.Held);
        Assert.Equal(0, budget.Waiting);
    }

    /// <summary>Of two reads of one flow that stand aside, the first is called off: the other waits for the lane in its place.</summary>
    [Fact]
    public async Task AReadWaitsForTheLaneInThePlaceOfOneCalledOff()
    {
        LaneBudget budget = new LaneBudget(1);
        using CancellationTokenSource cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        HeldLane held = new HeldLane(budget, await budget.EnterAsync(Ct));
        Task<long> waiting = budget.EnterAsync(Ct).AsTask();
        Task first = held.StandAsideAsync(cancel.Token).AsTask();
        Task second = held.StandAsideAsync(Ct).AsTask();
        long entered = await waiting.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.False(second.IsCompleted);
        budget.Exit(entered);
        await second.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.Equal(1, budget.Held);
        held.Exit();
        Assert.Equal(0, budget.Held);
    }

    /// <summary>A flow cancelled as it stands aside holds no lane, and gives none back twice as it ends.</summary>
    [Fact]
    public async Task AFlowCancelledAsItStandsAsideHoldsNoLane()
    {
        LaneBudget budget = new LaneBudget(1);
        using CancellationTokenSource cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        HeldLane held = new HeldLane(budget, await budget.EnterAsync(Ct));
        Task<long> first = budget.EnterAsync(Ct).AsTask();
        Task aside = held.StandAsideAsync(cancel.Token).AsTask();
        long entered = await first.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => aside);
        held.Exit();
        Assert.Equal(1, budget.Held);
        budget.Exit(entered);
        Assert.Equal(0, budget.Held);
    }

    /// <summary>
    /// Sixteen flows on three lanes wait, go on past the count and stand aside, two thousand times each: every one ends, and
    /// every lane comes back.
    /// </summary>
    [Fact]
    public async Task ManyFlowsThatWaitAndStandAsideLoseNoLane()
    {
        LaneBudget budget = new LaneBudget(3);
        Task[] flows = [.. Enumerable.Range(0, 16).Select(_ => Task.Run(
            async () =>
            {
                HeldLane held = new HeldLane(budget, await budget.EnterAsync(Ct));
                try
                {
                    for (int i = 0; i < 2_000; i++)
                    {
                        held.Leave();
                        await Lanes.YieldBehind();
                        held.Retake();
                        if (held.MustStandAside)
                        {
                            await held.StandAsideAsync(Ct);
                        }
                    }
                }
                finally
                {
                    held.Exit();
                }
            },
            Ct))];
        await Task.WhenAll(flows).WaitAsync(TimeSpan.FromSeconds(60), Ct);
        Assert.Equal(0, budget.Waiting);
        Assert.Equal(0, budget.Held);
    }

    /// <summary>
    /// A caller that suppresses the flow of its context around a call: the call's work holds its lane past its awaits all the
    /// same, and the caller's flow is suppressed still as the call returns.
    /// </summary>
    [Fact]
    public async Task AStepKeepsItsLaneWhereItsCallerSuppressesTheFlow()
    {
        LaneBudget budget = new LaneBudget(1);
        TaskCompletionSource<int> store = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool> step;
        Task<bool> steps;
        using (ExecutionContext.SuppressFlow())
        {
            step = HeldLane.StepAsync(budget, StepAsync, Ct).AsTask();
            Assert.True(ExecutionContext.IsFlowSuppressed());
            steps = HeldSteps<int>.OverAsync(ItemsAsync(), budget, null).GetAsyncEnumerator(Ct).MoveNextAsync().AsTask();
            Assert.True(ExecutionContext.IsFlowSuppressed());
        }

        // Both wait for the store, their lanes given back.
        Assert.True(await Eventually.HoldsAsync(() => budget.Held == 0, Ct));
        store.SetResult(1);
        Assert.True(await step.WaitAsync(Eventually.Patience, Ct));
        Assert.True(await steps.WaitAsync(Eventually.Patience, Ct));
        Assert.Equal(0, budget.Held);

        async ValueTask<bool> StepAsync()
        {
            await Lanes.YieldBehind();
            _ = await HeldLane.AwaitAsync(new ValueTask<int>(store.Task));
            return HeldLane.Has(budget);
        }

        async IAsyncEnumerable<int> ItemsAsync()
        {
            await Lanes.YieldBehind();
            yield return await HeldLane.AwaitAsync(new ValueTask<int>(store.Task));
        }
    }
}
