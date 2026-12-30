using System;
using System.IO;
using System.IO.Pipelines;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Aggregating;
using Vorticity.Execution;
using Vorticity.IO;
using Xunit;

namespace Vorticity.Tests.Execution;

/// <summary>Work that began on the few lanes free then takes one more as another work gives it back, while it has a piece left.</summary>
public sealed partial class GrowingLanesTests
{
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(30);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>No lane of four free beside the caller's as the work begins, three given back at its tenth piece: it ends on four, each piece run once.</summary>
    [Fact]
    public async Task WorkTakesTheLanesGivenBackAsItGoes()
    {
        LaneBudget budget = new LaneBudget(4);
        Assert.True(budget.TryEnter(out long own));
        long[] held = Lanes.Take(budget, 4);
        Assert.Equal(3, held.Length);
        int[] runs = new int[1_000];
        int next = -1;
        GrowingLanes work = null!;
        work = new GrowingLanes(budget, 4, WorkAsync, _ => Volatile.Read(ref next) + 1 < runs.Length);
        Assert.Equal(1, work.Enter());
        await work.BeginAsync().WaitAsync(Soon, Ct);
        await work.EndedAsync().WaitAsync(Soon, Ct);
        budget.Exit(own);
        Assert.Equal(4, work.Count);
        Assert.All(runs, static count => Assert.Equal(1, count));
        Assert.True(budget.PeakHeld <= budget.Lanes, $"{budget.PeakHeld} lanes held at once of {budget.Lanes}");
        await LaneCrewTests.AssertEveryLaneBackAsync(budget);

        async Task WorkAsync(int number)
        {
            int piece;
            while ((piece = Interlocked.Increment(ref next)) < runs.Length)
            {
                if (piece == 10)
                {
                    Assert.Equal(1, work.Count);
                    foreach (long lane in held)
                    {
                        budget.Exit(lane);
                    }
                }

                work.Grow();
                Interlocked.Increment(ref runs[piece]);
                await Task.Yield();
            }
        }
    }

    /// <summary>None is taken without a piece left, past the most the work asked for, while another work waits for a lane, nor once it ended.</summary>
    [Fact]
    public async Task ALaneIsTakenForAPieceAloneAndFromNoWorkThatWaits()
    {
        LaneBudget budget = new LaneBudget(3);
        TaskCompletionSource stop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool more = false;
        GrowingLanes work = new GrowingLanes(budget, 2, _ => stop.Task.WaitAsync(Ct), _ => more);
        work.Grow();
        Assert.Equal(0, work.Count);
        more = true;
        long[] held = Lanes.Take(budget, 3);
        work.Grow();
        Assert.Equal(0, work.Count);

        // The lane given back goes to the work that waits for one.
        ValueTask<long> waits = budget.EnterAsync(Ct);
        budget.Exit(held[0]);
        work.Grow();
        Assert.Equal(0, work.Count);
        budget.Exit(await waits.AsTask().WaitAsync(Soon, Ct));
        budget.Exit(held[1]);
        budget.Exit(held[2]);
        work.Grow();
        work.Grow();
        work.Grow();
        Assert.Equal(2, work.Count);
        stop.SetResult();
        await work.EndedAsync().WaitAsync(Soon, Ct);
        await LaneCrewTests.AssertEveryLaneBackAsync(budget);
        work.Grow();
        Assert.Equal(2, work.Count);
        Assert.Equal(0, budget.Held);
    }

    /// <summary>
    /// The lane a flow gave back for a read, a write or its turn for memory is not free to one more flow, which would have it
    /// and the first on one core: a work that waits for a lane takes it all the same. One given back for any other wait is free.
    /// </summary>
    [Fact]
    public void ALaneItsFlowComesBackToIsNotFree()
    {
        LaneBudget budget = new LaneBudget(1);
        Assert.True(budget.HasFree);
        Assert.True(budget.TryEnter(out long entered));
        HeldLane lane = new HeldLane(budget, entered);
        lane.Leave(returns: true);
        Assert.Equal(0, budget.Held);
        Assert.False(budget.HasFree);
        Assert.True(budget.TryEnter(out long other));
        budget.Exit(other);
        lane.Retake();
        Assert.Equal(1, budget.Held);
        lane.Leave();
        Assert.True(budget.HasFree);
        lane.Retake();

        // A flow that ends before what its read brings leaves nothing behind.
        lane.Leave(returns: true);
        lane.Exit();
        lane.Retake();
        Assert.Equal(0, budget.Held);
        Assert.True(budget.HasFree);
    }

    /// <summary>The lanes taken for flows that never began go back with the work, and each of those that did begin with its flow.</summary>
    [Fact]
    public async Task LanesTakenForFlowsThatNeverBeganGoBack()
    {
        LaneBudget budget = new LaneBudget(3);
        using (GrowingLanes work = new GrowingLanes(budget, 8, static _ => Task.CompletedTask, static _ => false))
        {
            Assert.Equal(4, work.Enter());
            Assert.Equal(3, budget.Held);
        }

        Assert.Equal(0, budget.Held);
        using (GrowingLanes work = new GrowingLanes(budget, 8, static _ => Task.CompletedTask, static _ => false))
        {
            Assert.Equal(4, work.Enter());
            await work.BeginAsync();
            await work.EndedAsync().WaitAsync(Soon, Ct);
        }

        await LaneCrewTests.AssertEveryLaneBackAsync(budget);
        Assert.Equal(0, budget.Held);
    }

    /// <summary>The failure of a flow that came later is the work's, thrown once every one ended.</summary>
    [Fact]
    public async Task TheFailureOfAFlowThatCameLaterIsThrown()
    {
        LaneBudget budget = new LaneBudget(2);
        GrowingLanes work = null!;
        work = new GrowingLanes(budget, 2, WorkAsync, static _ => true);
        await work.BeginAsync().WaitAsync(Soon, Ct);
        InvalidDataException thrown = await Assert.ThrowsAsync<InvalidDataException>(() => work.EndedAsync().WaitAsync(Soon, Ct));
        Assert.Equal("the second", thrown.Message);
        await LaneCrewTests.AssertEveryLaneBackAsync(budget);

        async Task WorkAsync(int number)
        {
            if (number == 1)
            {
                throw new InvalidDataException("the second");
            }

            work.Grow();
            await Task.Yield();
        }
    }

    /// <summary>
    /// A group by that found one lane of four as it began, the others given back at its first read, ends on more: it had one to
    /// its end, whatever the session's other lanes had to do.
    /// </summary>
    [Fact]
    public async Task AGroupByTakesTheLanesGivenBackAsItGoes()
    {
        const int Rows = 800_000;
        await using VortexSession session = VortexSession.Create(options => options.MaxDegreeOfParallelism = 4);
        await using MemoryStream stream = new MemoryStream();
        await using (VortexFileWriter writer = session.CreateWriter(PipeWriter.Create(stream, new StreamPipeWriterOptions(leaveOpen: true)), Visit.Schema))
        {
            await writer.WriteRecordsAsync<Visit>(Enumerable.Range(0, Rows).Select(static i => new Visit(i * 7_919L % 50_000, i)).ToArray(), Ct);
            await writer.CompleteAsync(Ct);
        }

        long[] held = [];
        Told reader = new Told(new MemorySegmentSource(stream.ToArray()), () =>
        {
            foreach (long lane in Interlocked.Exchange(ref held, []))
            {
                session.Lanes.Exit(lane);
            }
        });
        await using VortexFile file = await session.OpenAsync(reader, cancellationToken: Ct);
        Vorticity.Aggregation grouped = file.Scan<Visit>().GroupBy(static v => v.User).Select(static g => (g.Key, g.Count(), g.Sum(static v => v.At)));
        AggregationPartition[] partitions = [];
        grouped.Plan.Watch = watched =>
        {
            partitions = watched;
            held = Lanes.Take(session.Lanes, 4);
        };
        long rows = 0;
        long sum = 0;
        await foreach (PerUser user in grouped.As<PerUser>().ToRecordsAsync(Ct))
        {
            rows += user.Count;
            sum += user.Sum;
        }

        Assert.Equal(Rows, rows);
        Assert.Equal((long)Rows * (Rows - 1) / 2, sum);

        // The lanes that came, not what each read: on a machine whose threads are all taken, the first may have read it all.
        Assert.Equal(4, partitions.Length);
        Assert.InRange(partitions[0].Crew!.Count, 2, 4);
        Assert.True(session.Lanes.PeakHeld <= 4, $"{session.Lanes.PeakHeld} lanes held at once");
        await LaneCrewTests.AssertEveryLaneBackAsync(session.Lanes);
    }

    /// <summary>A source that tells of each of its reads before it makes it.</summary>
    private sealed class Told(ISegmentSource inner, Action read) : ISegmentSource
    {
        public long Length => inner.Length;

        public ValueTask<SegmentLease> ReadAsync(SegmentRange range, CancellationToken cancellationToken)
        {
            read();
            return inner.ReadAsync(range, cancellationToken);
        }

        public ValueTask ReadAsync(ReadOnlyMemory<SegmentRange> ranges, Memory<SegmentLease> leases, CancellationToken cancellationToken)
        {
            read();
            return inner.ReadAsync(ranges, leases, cancellationToken);
        }

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    [VortexRecord]
    public readonly partial record struct Visit(long User, long At);

    [VortexRecord]
    public readonly partial record struct PerUser(long User, long Count, long Sum);
}
