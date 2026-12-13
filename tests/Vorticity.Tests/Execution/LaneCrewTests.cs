using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Execution;
using Xunit;

namespace Vorticity.Tests.Execution;

/// <summary>
/// An owner's crew: its loops run every piece of work once, never past the lanes, under the owner's context, urgent work
/// first; a failure is thrown to the owner, who goes on off the loop that woke it; a loop gives its lane to a waiter; a lane
/// given back calls the crew that wanted one, never one that ended; and the end waits for every loop.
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
    /// Two crews want the one lane, and the owner of the first takes its work back before the lane comes back: the lane
    /// given back goes to the second, which still has work queued. Called alone, the first had nothing to wake, and the
    /// second's work waited for a lane given back later, or for its owner.
    /// </summary>
    [Fact]
    public async Task ALaneGivenBackPassesACrewWithNothingQueued()
    {
        LaneBudget budget = new LaneBudget(1);
        Assert.True(budget.TryEnter(out long held));
        LaneCrew first = new LaneCrew(budget, 1);
        LaneCrew second = new LaneCrew(budget, 1);
        Gated taken = new Gated(null);
        taken.Offer(first);
        Gated waiting = new Gated(null);
        waiting.Offer(second);
        await taken.RunOrWaitAsync(first);
        Assert.True(taken.Started.IsSet, "the first crew's owner did not run its unit");
        budget.Exit(held);
        Assert.True(waiting.Started.Wait(TimeSpan.FromSeconds(10), Ct), "the lane given back did not reach the second crew");
        await waiting.RunOrWaitAsync(second);
        await first.EndAsync();
        await second.EndAsync();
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
    /// The owner a loop wakes goes on off that loop's stack: while the owner holds its thread without awaiting, a unit it
    /// offers runs on the crew's one loop all the same. Woken on the loop's stack, the owner held the loop with it, and the
    /// unit waited until the owner awaited again.
    /// </summary>
    [Fact]
    public async Task AnOwnerALoopWakesLeavesTheLoopFree()
    {
        LaneBudget budget = new LaneBudget(2);
        LaneCrew crew = new LaneCrew(budget, 1);
        using ManualResetEventSlim arrived = new ManualResetEventSlim(false);
        Lingering first = new Lingering(arrived);
        first.Offer(crew);
        Assert.True(first.Started.Wait(TimeSpan.FromSeconds(10), Ct), "no loop ran the unit");

        // The loop holds the unit: the owner awaits it, and the loop wakes the owner as it ends it.
        ValueTask awaited = first.RunOrWaitAsync(crew);
        arrived.Set();
        await awaited;

        Gated second = new Gated(null);
        second.Offer(crew);
        bool ranBeside = second.Started.Wait(TimeSpan.FromSeconds(10), Ct);
        await second.RunOrWaitAsync(crew);
        Assert.True(ranBeside, "the unit waited for the owner to let its loop go");
        await crew.EndAsync();
        await AssertEveryLaneBackAsync(budget);
    }

    /// <summary>The end waits for a loop at work, and completes once the loop parks.</summary>
    [Fact]
    public async Task TheEndWaitsForALoopAtWork()
    {
        LaneBudget budget = new LaneBudget(2);
        LaneCrew crew = new LaneCrew(budget, 1);
        using ManualResetEventSlim gate = new ManualResetEventSlim(false);
        Gated unit = new Gated(gate);
        unit.Offer(crew);
        Assert.True(unit.Started.Wait(TimeSpan.FromSeconds(10), Ct), "no loop ran the unit");
        Task ending = crew.EndAsync().AsTask();
        await Task.Delay(50, Ct);
        Assert.False(ending.IsCompleted, "the end went on while a loop ran a unit");
        gate.Set();
        await ending.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await unit.RunOrWaitAsync(crew);
        await AssertEveryLaneBackAsync(budget);
    }

    /// <summary>Work offered as urgent goes ahead of the queue: the loop takes it before the work offered earlier.</summary>
    [Fact]
    public async Task UrgentWorkGoesAheadOfTheQueue()
    {
        LaneBudget budget = new LaneBudget(2);
        LaneCrew crew = new LaneCrew(budget, 1);
        using ManualResetEventSlim gate = new ManualResetEventSlim(false);
        Gated holding = new Gated(gate);
        holding.Offer(crew);
        Assert.True(holding.Started.Wait(TimeSpan.FromSeconds(10), Ct), "no loop ran the unit");
        ConcurrentQueue<string> order = new ConcurrentQueue<string>();
        Noted early = new Noted("early", order);
        Noted urgent = new Noted("urgent", order);
        crew.Offer(early, 1);
        crew.Offer(urgent, 1, urgent: true);
        gate.Set();
        Assert.True(early.Ran.Wait(TimeSpan.FromSeconds(10), Ct), "no loop ran the work offered first");
        Assert.True(urgent.Ran.Wait(TimeSpan.FromSeconds(10), Ct), "no loop ran the urgent work");
        Assert.Equal(["urgent", "early"], order.ToArray());
        await holding.RunOrWaitAsync(crew);
        await crew.EndAsync();
        await AssertEveryLaneBackAsync(budget);
    }

    /// <summary>
    /// A crew that ended leaves the crews that want a lane: the lane given back next calls the one behind it, whose work runs
    /// on it. Left first in line, the ended crew took the call and ran nothing.
    /// </summary>
    [Fact]
    public async Task ACrewThatEndedLeavesTheCrewsThatWantALane()
    {
        LaneBudget budget = new LaneBudget(1);
        Assert.True(budget.TryEnter(out long held));
        LaneCrew ended = new LaneCrew(budget, 1);
        LaneCrew wanting = new LaneCrew(budget, 1);
        ConcurrentQueue<string> order = new ConcurrentQueue<string>();
        ended.Offer(new Noted("ended", order), 1);
        Noted work = new Noted("wanting", order);
        wanting.Offer(work, 1);
        await ended.EndAsync();
        budget.Exit(held);
        Assert.True(work.Ran.Wait(TimeSpan.FromSeconds(10), Ct), "the lane given back called the crew that ended");
        Assert.Equal(["wanting"], order.ToArray());
        await wanting.EndAsync();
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
        await Eventually.HoldsAsync(
            () =>
            {
                while (taken < budget.Lanes && budget.TryEnter(out _))
                {
                    taken++;
                }

                return taken == budget.Lanes;
            },
            Ct);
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

    /// <summary>
    /// A unit that says it started, waits for its owner to await it, then runs a while longer: the owner's wait is the loop's
    /// to end.
    /// </summary>
    private sealed class Lingering(ManualResetEventSlim arrived) : AheadUnit
    {
        internal ManualResetEventSlim Started { get; } = new ManualResetEventSlim(false);

        protected override void Execute()
        {
            Started.Set();
            arrived.Wait(TimeSpan.FromSeconds(10));
            long until = Stopwatch.GetTimestamp() + (Stopwatch.Frequency / 20);
            while (Stopwatch.GetTimestamp() < until)
            {
                Thread.SpinWait(100);
            }
        }
    }

    /// <summary>Work of one claim that notes its name as a loop runs it.</summary>
    private sealed class Noted(string name, ConcurrentQueue<string> order) : CrewWork
    {
        private bool _claimed;

        internal ManualResetEventSlim Ran { get; } = new ManualResetEventSlim(false);

        internal override bool TryClaim(out bool more, out long ticket)
        {
            more = false;
            ticket = 0;
            if (_claimed)
            {
                return false;
            }

            _claimed = true;
            return true;
        }

        internal override bool Run(long ticket)
        {
            order.Enqueue(name);
            Ran.Set();
            return false;
        }

        internal override void Signal()
        {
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
