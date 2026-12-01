using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Execution;
using Xunit;

namespace Vorticity.Tests.Execution;

/// <summary>
/// An owner's crew: its loops run every piece of work once, never past the lanes, under the owner's context; a failure is
/// thrown to the owner; a loop gives its lane to a waiter; a lane given back calls the crew that wanted one; and the end
/// waits for every loop.
/// </summary>
public sealed class LaneCrewTests
{
    private const int Owners = 16;

    private const int Pieces = 200;

    private const int Items = 8;

    private static readonly AsyncLocal<int> Mark = new AsyncLocal<int>();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// Owners spreading pieces at once over one budget of three lanes, each with a crew of its own, more of them than the
    /// lanes: every item runs once, the owners end, and once their crews ended every lane comes back, those of the loops that
    /// claimed a piece as it closed included, which no owner waited for.
    /// </summary>
    [Fact]
    public async Task PiecesSpreadAtOnceRunEveryItemOnceAndGiveEveryLaneBack()
    {
        LaneBudget budget = new LaneBudget(3);
        int[] runs = new int[Owners * Pieces * Items];
        Task[] owners = [.. Enumerable.Range(0, Owners).Select(owner => Task.Run(
            async () =>
            {
                LaneCrew crew = new LaneCrew(budget, 3);
                CrewPiece piece = CrewPiece.Rent(crew, 4);
                try
                {
                    for (int at = 0; at < Pieces; at++)
                    {
                        await piece.RunAsync(Counting.Instance, Items, runs, ((owner * Pieces) + at) * Items);
                    }
                }
                finally
                {
                    CrewPiece.Return(piece);
                    await crew.EndAsync();
                }
            },
            Ct))];
        await Task.WhenAll(owners).WaitAsync(TimeSpan.FromSeconds(60), Ct);
        Assert.All(runs, count => Assert.Equal(1, count));
        Assert.True(budget.PeakHeld <= budget.Lanes);
        await AssertEveryLaneBackAsync(budget);
    }

    /// <summary>
    /// Units offered to a crew over two lanes, many more than its lanes, each counting how many run at once: every unit runs
    /// once, never more than two at a time beside the owner's flow, and those its owner takes back before a loop does run on
    /// the owner's flow.
    /// </summary>
    [Fact]
    public async Task UnitsRunOnceAndNeverPastTheLanes()
    {
        LaneBudget budget = new LaneBudget(2);
        LaneCrew crew = new LaneCrew(budget, 2);
        Probe[] units = [.. Enumerable.Range(0, 400).Select(_ => new Probe())];
        foreach (Probe unit in units)
        {
            unit.Offer(crew);
        }

        foreach (Probe unit in units)
        {
            await unit.RunOrWaitAsync(crew);
        }

        await crew.EndAsync();
        Assert.All(units, unit => Assert.Equal(1, unit.Runs));
        Assert.True(Probe.Most <= 3, $"{Probe.Most} units ran at once on two lanes and the owner's flow");
        await AssertEveryLaneBackAsync(budget);
    }

    /// <summary>A unit that throws rethrows to whoever awaits it, run by a loop or taken back by its owner.</summary>
    [Fact]
    public async Task AUnitThatThrowsRethrowsToItsOwner()
    {
        LaneBudget budget = new LaneBudget(1);
        LaneCrew crew = new LaneCrew(budget, 1);
        Failing unit = new Failing();
        unit.Offer(crew);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await unit.RunOrWaitAsync(crew));

        // Held by another work, the only lane leaves the unit to its owner, who runs it and sees it throw.
        Assert.True(budget.TryEnter(out long held));
        unit.Offer(crew);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await unit.RunOrWaitAsync(crew));
        budget.Exit(held);
        await crew.EndAsync();
        await AssertEveryLaneBackAsync(budget);
    }

    /// <summary>
    /// A work that waits for a lane, holding none, gets the one a loop gives back at its claim's end, while units are still
    /// queued: the loop does not keep its lane from one unit to the next past a waiter.
    /// </summary>
    [Fact]
    public async Task ALoopGivesItsLaneToAWaiterAtAClaimsEnd()
    {
        LaneBudget budget = new LaneBudget(1);
        LaneCrew crew = new LaneCrew(budget, 1);
        using ManualResetEventSlim release = new ManualResetEventSlim(false);
        Gated first = new Gated(release);
        Gated[] after = [.. Enumerable.Range(0, 8).Select(_ => new Gated(null))];
        first.Offer(crew);
        foreach (Gated unit in after)
        {
            unit.Offer(crew);
        }

        Assert.True(first.Started.Wait(TimeSpan.FromSeconds(10), Ct), "no loop ran the first unit");
        long yields = budget.Yields;
        ValueTask<long> waiter = budget.EnterAsync(Ct);
        release.Set();
        long entered = await waiter.AsTask().WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.True(budget.Yields > yields, "the loop kept its lane past the waiter");
        budget.Exit(entered);
        foreach (Gated unit in after)
        {
            await unit.RunOrWaitAsync(crew).AsTask().WaitAsync(TimeSpan.FromSeconds(10), Ct);
        }

        await first.RunOrWaitAsync(crew);
        await crew.EndAsync();
        await AssertEveryLaneBackAsync(budget);
    }

    /// <summary>
    /// A unit offered while every lane is held waits for none: the lane given back next calls the crew, whose loop runs the
    /// unit without its owner taking it back.
    /// </summary>
    [Fact]
    public async Task ALaneGivenBackCallsTheCrewThatWantedOne()
    {
        LaneBudget budget = new LaneBudget(1);
        LaneCrew crew = new LaneCrew(budget, 1);
        Assert.True(budget.TryEnter(out long held));
        Gated unit = new Gated(null);
        unit.Offer(crew);
        Assert.False(unit.Started.Wait(TimeSpan.FromMilliseconds(50), Ct), "a unit ran with no lane free");
        budget.Exit(held);
        Assert.True(unit.Started.Wait(TimeSpan.FromSeconds(10), Ct), "the lane given back did not call the crew");
        await unit.RunOrWaitAsync(crew);
        await crew.EndAsync();
        await AssertEveryLaneBackAsync(budget);
    }

    /// <summary>
    /// A loop runs under the context its owner had when it made the crew, whatever flow offers the work: what an activity or
    /// any async local is to a unit.
    /// </summary>
    [Fact]
    public async Task ALoopRunsUnderItsOwnersContext()
    {
        LaneBudget budget = new LaneBudget(2);
        Mark.Value = 7;
        LaneCrew crew = new LaneCrew(budget, 1);
        Mark.Value = 0;
        Marked unit = new Marked();
        unit.Offer(crew);
        Assert.True(unit.Started.Wait(TimeSpan.FromSeconds(10), Ct), "no loop ran the unit");
        await unit.RunOrWaitAsync(crew);
        Assert.Equal(7, unit.Seen);
        await crew.EndAsync();
        await AssertEveryLaneBackAsync(budget);
    }

    /// <summary>
    /// A piece whose first item throws on one lane, the caller's, leaves the items not claimed yet: it fails with the first
    /// error, and runs none of the rest for a result nobody takes.
    /// </summary>
    [Fact]
    public async Task APieceStopsClaimingItemsAtItsFirstError()
    {
        LaneBudget budget = new LaneBudget(1);
        LaneCrew crew = new LaneCrew(budget, 0);
        CrewPiece piece = CrewPiece.Rent(crew, 1);
        int[] runs = new int[100];
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await piece.RunAsync(FirstThrows.Instance, runs.Length, runs));
        Assert.Equal(1, runs.Sum());
        CrewPiece.Return(piece);
        await crew.EndAsync();
        await AssertEveryLaneBackAsync(budget);
    }

    /// <summary>A signal closed before its wait completes the wait at once; a failure is thrown to the waiter; a cycle opens again.</summary>
    [Fact]
    public async Task ASignalClosedFirstCompletesItsWaitAtOnce()
    {
        LaneSignal<int> signal = new LaneSignal<int>();
        signal.Set(3);
        ValueTask<int> first = signal.ResultAsync();
        Assert.True(first.IsCompletedSuccessfully);
        Assert.Equal(3, await first);
        signal.Reset();
        Assert.False(signal.IsClosed);
        signal.Fail(new InvalidOperationException("failed"));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await signal.WaitAsync());
        signal.Reset();
        ValueTask<int> later = signal.ResultAsync();
        signal.Set(5);
        Assert.Equal(5, await later.AsTask().WaitAsync(TimeSpan.FromSeconds(10), Ct));
    }

    /// <summary>Every lane of <paramref name="budget"/> taken back once, then given back: none is held, none given twice.</summary>
    internal static async Task AssertEveryLaneBackAsync(LaneBudget budget)
    {
        int taken = 0;
        Stopwatch waited = Stopwatch.StartNew();
        while (taken < budget.Lanes && waited.Elapsed < TimeSpan.FromSeconds(10))
        {
            if (budget.TryEnter(out _))
            {
                taken++;
            }
            else
            {
                await Task.Delay(10, Ct);
            }
        }

        Assert.Equal(budget.Lanes, taken);
        Assert.False(budget.TryEnter(out _), "a lane was given back twice");
        for (int i = 0; i < taken; i++)
        {
            budget.Exit(Stopwatch.GetTimestamp());
        }
    }

    /// <summary>Counts each item of a piece in the array the piece reads, from the place it starts at.</summary>
    private sealed class Counting : IPieceWork
    {
        internal static readonly Counting Instance = new Counting();

        public void Run(CrewPiece piece, int item) => Interlocked.Increment(ref ((int[])piece.State!)[piece.Value + item]);
    }

    private sealed class FirstThrows : IPieceWork
    {
        internal static readonly FirstThrows Instance = new FirstThrows();

        public void Run(CrewPiece piece, int item)
        {
            Interlocked.Increment(ref ((int[])piece.State!)[item]);
            if (item == 0)
            {
                throw new InvalidOperationException("the first item");
            }
        }
    }

    /// <summary>A unit that counts its runs and the units running beside it.</summary>
    private sealed class Probe : AheadUnit
    {
        private static int s_running;
        private static int s_most;

        internal static int Most => Volatile.Read(ref s_most);

        internal int Runs;

        protected override void Execute()
        {
            int running = Interlocked.Increment(ref s_running);
            int most;
            while (running > (most = Volatile.Read(ref s_most)) && Interlocked.CompareExchange(ref s_most, running, most) != most)
            {
            }

            Thread.SpinWait(2_000);
            Interlocked.Increment(ref Runs);
            Interlocked.Decrement(ref s_running);
        }
    }

    private sealed class Failing : AheadUnit
    {
        protected override void Execute() => throw new InvalidOperationException("failed");
    }

    /// <summary>A unit that says it started, then waits for its gate, if it has one.</summary>
    private sealed class Gated(ManualResetEventSlim? gate) : AheadUnit
    {
        internal ManualResetEventSlim Started { get; } = new ManualResetEventSlim(false);

        protected override void Execute()
        {
            Started.Set();
            gate?.Wait(TimeSpan.FromSeconds(10));
        }
    }

    /// <summary>A unit that keeps what the async local held where it ran.</summary>
    private sealed class Marked : AheadUnit
    {
        internal ManualResetEventSlim Started { get; } = new ManualResetEventSlim(false);

        internal int Seen;

        protected override void Execute()
        {
            Seen = Mark.Value;
            Started.Set();
        }
    }
}
