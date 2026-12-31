using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Execution;
using Xunit;

namespace Vorticity.Tests.Execution;

/// <summary>
/// The ways work starts beside its caller: every item runs once and never past the lanes, a failure is thrown to the
/// caller with its lanes given back, helpers run under the caller's context, and what needs no helper completes at once
/// without allocating.
/// </summary>
public sealed class LanesTests
{
    private static readonly AsyncLocal<int> Mark = new AsyncLocal<int>();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// Pieces of synchronous items spread from many callers at once over a budget of three lanes: every item runs once, no
    /// more lanes are ever held than there are, and every lane comes back.
    /// </summary>
    [Fact]
    public async Task ItemsRunOnceAndNeverPastTheLanes()
    {
        LaneBudget budget = new LaneBudget(3);
        int[] runs = new int[16 * 50 * 64];
        Task[] callers = [.. Enumerable.Range(0, 16).Select(caller => Task.Run(
            async () =>
            {
                for (int piece = 0; piece < 50; piece++)
                {
                    int from = ((caller * 50) + piece) * 64;
                    await Lanes.ForAsync(budget, 64, 8, item => Interlocked.Increment(ref runs[from + item]), Ct);
                }
            },
            Ct))];
        await Task.WhenAll(callers).WaitAsync(TimeSpan.FromSeconds(60), Ct);
        Assert.All(runs, count => Assert.Equal(1, count));
        Assert.True(budget.PeakHeld <= budget.Lanes, $"{budget.PeakHeld} lanes held at once of {budget.Lanes}");
        await LaneCrewTests.AssertEveryLaneBackAsync(budget);
    }

    /// <summary>An item that throws fails the piece with its error, and every lane its helpers took comes back.</summary>
    /// <remarks>A second's worth of items: an exception took longer to be caught than a thousand of them did to run.</remarks>
    [Fact]
    public async Task AnItemThatThrowsFailsThePieceAndGivesTheLanesBack()
    {
        LaneBudget budget = new LaneBudget(4);
        int[] runs = new int[1_000_000];
        InvalidOperationException thrown = await Assert.ThrowsAsync<InvalidOperationException>(async () => await Lanes.ForAsync(
            budget,
            runs.Length,
            4,
            item =>
            {
                Interlocked.Increment(ref runs[item]);
                if (item == 10)
                {
                    throw new InvalidOperationException("item 10");
                }

                Thread.SpinWait(200);
            },
            Ct));
        Assert.Equal("item 10", thrown.Message);
        Assert.True(runs.Sum() < runs.Length, "every item ran past the first failure");
        await LaneCrewTests.AssertEveryLaneBackAsync(budget);
    }

    /// <summary>A cancellation stops the claims: the items no one took yet are left, the cancellation is thrown, the lanes come back.</summary>
    [Fact]
    public async Task ACancellationStopsTheClaims()
    {
        LaneBudget budget = new LaneBudget(4);
        using CancellationTokenSource cancelled = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        int[] runs = new int[10_000];
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await Lanes.ForAsync(
            budget,
            runs.Length,
            4,
            item =>
            {
                Interlocked.Increment(ref runs[item]);
                if (item == 100)
                {
                    cancelled.Cancel();
                }

                Thread.SpinWait(200);
            },
            cancelled.Token));
        Assert.True(runs.Sum() < runs.Length, "every item ran past the cancellation");
        Assert.All(runs, count => Assert.True(count <= 1));
        await LaneCrewTests.AssertEveryLaneBackAsync(budget);
    }

    /// <summary>A helper runs under the context its caller had: what an activity or any async local is to an item.</summary>
    [Fact]
    public async Task HelpersRunUnderTheCallersContext()
    {
        LaneBudget budget = new LaneBudget(4);
        int[] seen = new int[256];
        int[] threads = new int[256];
        Mark.Value = 7;
        await Lanes.ForAsync(
            budget,
            seen.Length,
            4,
            item =>
            {
                seen[item] = Mark.Value;
                threads[item] = Environment.CurrentManagedThreadId;
                Thread.SpinWait(2_000);
            },
            Ct);
        Mark.Value = 0;
        Assert.All(seen, mark => Assert.Equal(7, mark));
        await LaneCrewTests.AssertEveryLaneBackAsync(budget);
    }

    /// <summary>
    /// What needs no helper completes at once and allocates nothing: no item, one item, a degree of one, every lane held, and
    /// a lane taken while one is free.
    /// </summary>
    [Fact]
    public async Task WhatNeedsNoHelperCompletesAtOnceWithoutAllocating()
    {
        Scan.ReleaseOnlyCeilings.Require();
        LaneBudget budget = new LaneBudget(2);
        LaneBudget full = new LaneBudget(1);
        Assert.True(full.TryEnter(out long held));
        Action<int> body = static _ => { };
        long floor = long.MaxValue;

        // Awaits of tasks already complete, which never suspend this method: what is counted is the calls' own.
        for (int window = 0; window < 5; window++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 200; i++)
            {
                await Lanes.ForAsync(budget, 0, 4, body, CancellationToken.None);
                await Lanes.ForAsync(budget, 1, 4, body, CancellationToken.None);
                await Lanes.ForAsync(budget, 8, 1, body, CancellationToken.None);
                await Lanes.ForAsync(full, 8, 4, body, CancellationToken.None);
                budget.Exit(await budget.EnterAsync(CancellationToken.None));
            }

            floor = Math.Min(floor, GC.GetAllocatedBytesForCurrentThread() - before);
        }

        full.Exit(held);
        Assert.Equal(0, floor);
    }

    /// <summary>Async items: every item runs once, each worker on a lane it holds until it ends.</summary>
    [Fact]
    public async Task AsyncItemsRunOnceOnTheLanes()
    {
        LaneBudget budget = new LaneBudget(3);
        int[] runs = new int[500];
        await Lanes.ForAsync(
            budget,
            runs.Length,
            6,
            async (item, token) =>
            {
                Interlocked.Increment(ref runs[item]);
                await Task.Yield();
            },
            Ct);
        Assert.All(runs, count => Assert.Equal(1, count));
        Assert.True(budget.PeakHeld <= budget.Lanes);
        await LaneCrewTests.AssertEveryLaneBackAsync(budget);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task TheFaultThatCancelledTheOthersIsTheOneThrown(int faulty)
    {
        LaneBudget lanes = new LaneBudget(8);
        using CancellationTokenSource failed = new CancellationTokenSource();
        IOException thrown = await Assert.ThrowsAsync<IOException>(async () => await Lanes.RunAsync(
            lanes,
            4,
            async (worker, _) =>
            {
                if (worker == faulty)
                {
                    await Task.Yield();
                    throw new IOException($"worker {worker}");
                }

                await Task.Delay(Timeout.Infinite, failed.Token);
            },
            static () => false,
            failed));
        Assert.Equal($"worker {faulty}", thrown.Message);
    }

    [Fact]
    public async Task OnlyCancellationsThrowACancellation()
    {
        LaneBudget lanes = new LaneBudget(8);
        using CancellationTokenSource failed = new CancellationTokenSource();
        await failed.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await Lanes.RunAsync(lanes, 3, (_, _) => new ValueTask(Task.Delay(Timeout.Infinite, failed.Token)), static () => false, failed));
    }

    /// <summary>Items that begin with no lane free but the caller's are shared with those given back meanwhile, each item run once.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ItemsAreSharedWithTheLanesGivenBackMeanwhile(bool asynchronous)
    {
        LaneBudget budget = new LaneBudget(4);
        Assert.True(budget.TryEnter(out long own));
        long[] held = Lanes.Take(budget, 4);
        Assert.Equal(3, held.Length);
        int[] runs = new int[10_000];
        System.Collections.Concurrent.ConcurrentDictionary<int, int> threads = [];
        using ManualResetEventSlim came = new ManualResetEventSlim();
        await (asynchronous
            ? Lanes.ForAsync(
                budget,
                runs.Length,
                4,
                async (item, _) =>
                {
                    Run(item);
                    await Task.Yield();
                },
                Ct)
            : Lanes.ForAsync(budget, runs.Length, 4, Run, Ct)).AsTask().WaitAsync(TimeSpan.FromSeconds(60), Ct);
        budget.Exit(own);
        Assert.All(runs, count => Assert.Equal(1, count));
        Assert.True(threads.Count > 1, "every item ran on the caller's thread");
        Assert.InRange(budget.PeakHeld, 2, 4);
        await LaneCrewTests.AssertEveryLaneBackAsync(budget);

        void Run(int item)
        {
            Interlocked.Increment(ref runs[item]);
            _ = threads.TryAdd(Environment.CurrentManagedThreadId, item);
            if (item == 10)
            {
                foreach (long entered in held)
                {
                    budget.Exit(entered);
                }

                budget.ResetPeak();
            }

            // The items last until a helper came for one, however long a busy machine takes to run it.
            if (threads.Count > 1)
            {
                came.Set();
            }
            else if (item > 10)
            {
                came.Wait(TimeSpan.FromSeconds(20), Ct);
            }
        }
    }

    /// <summary>A helper that finds no lane free as it starts leaves its share: the workers share the work, and all of it is done.</summary>
    [Fact]
    public async Task AHelperWithoutALaneLeavesItsShareToTheOthers()
    {
        LaneBudget budget = new LaneBudget(1);
        Assert.True(budget.TryEnter(out long held));
        int[] next = [-1];
        int[] runs = new int[100];
        Task[] started = Lanes.Start(budget, 3, async _ =>
        {
            int item;
            while ((item = Interlocked.Increment(ref next[0])) < runs.Length)
            {
                Interlocked.Increment(ref runs[item]);
                await Task.Yield();
            }
        });
        Assert.Empty(started);
        budget.Exit(held);
        started = Lanes.Start(budget, 3, async _ =>
        {
            int item;
            while ((item = Interlocked.Increment(ref next[0])) < runs.Length)
            {
                Interlocked.Increment(ref runs[item]);
                await Task.Yield();
            }
        });
        await Task.WhenAll(started).WaitAsync(TimeSpan.FromSeconds(30), Ct);
        int item;
        while ((item = Interlocked.Increment(ref next[0])) < runs.Length)
        {
            Interlocked.Increment(ref runs[item]);
        }

        Assert.All(runs, count => Assert.Equal(1, count));
        await LaneCrewTests.AssertEveryLaneBackAsync(budget);
    }
}
