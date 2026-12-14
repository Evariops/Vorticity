// The background driver: a loop that plans, runs the job due for it, paces what it wrote, and
// sleeps when nothing is due, until it is cancelled.
//
// A LOOP IS ONLY EVER A CALLER OF CompactAsync'S JOB, so what these tests hold it to is what it adds:
// that it drains a dataset and then waits instead of spinning, that loops which know one another
// take distinct jobs from one plan, and that the pace is the rate it was given.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Dataset;
using Vorticity.IO;
using Vorticity.Tests.Scan;
using Xunit;

namespace Vorticity.Tests.Dataset;

public sealed class DatasetCompactionLoopTests
{
    private static readonly string[] Cities = ["Paris", "Lyon", "Nice", "Lille"];

    private static readonly CompactionOptions Compaction = new CompactionOptions { LevelZeroCeiling = 2, TargetBytesAtLevelOne = 1 << 20 };

    [Fact]
    public async Task ALoopDrainsWhatIsDueAndThenWaits()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using MemoryObjectStore inner = new MemoryObjectStore();
        await using CountingObjectStore store = new CountingObjectStore(inner);
        await using VortexDataset dataset = await CreateAsync(store, 6, ct);
        Assert.True((await dataset.PlanCompactionAsync(Compaction, ct)).HasWork);

        ConcurrentQueue<CompactionResult> ran = new ConcurrentQueue<CompactionResult>();
        Recorder recorder = new Recorder(ran);
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // No vacuum: its first turn comes among the first idle ones, which this test counts the requests of. It has a test of its own.
        Task loop = dataset.RunCompactionAsync(
            new CompactionSchedule { Compaction = Compaction, Idle = TimeSpan.FromMilliseconds(40), Progress = recorder, VacuumEvery = Timeout.InfiniteTimeSpan },
            stop.Token);
        await UntilDrainedAsync(dataset, ct);

        // A loop reports a job once its commit is in, so the dataset can be found drained before the
        // job that drained it is reported: what it ran is counted once that report is in too.
        await recorder.ReportedAsync(dataset.Version, ct);

        // Drained, it sleeps and asks again: a while later it has run nothing more, and asked the
        // store a head request or so a turn rather than spinning.
        int drained = ran.Count;
        store.Reset();
        await Task.Delay(200, ct);
        Assert.Equal(drained, ran.Count);
        Assert.InRange(store.Requests, 0, 12);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loop);

        Assert.NotEmpty(ran);
        Assert.All(ran, result => Assert.Equal(OperationOutcome.Applied, result.Outcome));
        Assert.Equal(0, dataset.Lag);
        Assert.Equal(6 * 50, await RowsAsync(dataset, ct));
        Assert.True((await dataset.VerifyAsync(cancellationToken: ct)).Holds);
    }

    [Fact]
    public async Task ALoopHandsItsTaskBackBeforeItRunsAJob()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using MemoryObjectStore store = new MemoryObjectStore();
        await using VortexDataset dataset = await CreateAsync(store, 6, ct);
        ConcurrentQueue<CompactionResult> ran = new ConcurrentQueue<CompactionResult>();
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(ct);

        // A store that answers at once never suspends a job: what the caller gets back first is the task.
        using ManualResetEventSlim gate = new ManualResetEventSlim();
        Task loop = dataset.RunCompactionAsync(
            new CompactionSchedule { Compaction = Compaction, Idle = TimeSpan.FromMilliseconds(5), Progress = new Gated(ran, gate) },
            stop.Token);
        Assert.Empty(ran);
        gate.Set();
        await UntilDrainedAsync(dataset, ct);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loop);
    }

    [Fact]
    public async Task TwoLoopsThatKnowEachOtherDrainADatasetTogether()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using MemoryObjectStore store = new MemoryObjectStore();
        await using VortexDataset first = await CreateAsync(store, 9, ct);
        await using VortexDataset second = await VortexDataset.OpenAsync(store, Options(), ct);

        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task[] loops =
        [
            first.RunCompactionAsync(new CompactionSchedule { Compaction = Compaction, Idle = TimeSpan.FromMilliseconds(5), Loops = 2, Loop = 0 }, stop.Token),
            second.RunCompactionAsync(new CompactionSchedule { Compaction = Compaction, Idle = TimeSpan.FromMilliseconds(5), Loops = 2, Loop = 1 }, stop.Token),
        ];
        await UntilDrainedAsync(first, ct);
        stop.Cancel();
        foreach (Task loop in loops)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loop);
        }

        await first.RefreshAsync(ct);
        Assert.Equal(9 * 50, await RowsAsync(first, ct));
        Assert.True((await first.VerifyAsync(cancellationToken: ct)).Holds);
    }

    [Fact]
    public void EachLoopTakesTheJobRankedAtItsIndex()
    {
        CompactionPlan plan = new CompactionPlan { Jobs = [Job(0, 1), Job(2, 3)] };
        Assert.Same(plan.Jobs[0], CompactionLoop.Choose(new CompactionSchedule { Loops = 2, Loop = 0 }, plan));
        Assert.Same(plan.Jobs[1], CompactionLoop.Choose(new CompactionSchedule { Loops = 2, Loop = 1 }, plan));
        Assert.Null(CompactionLoop.Choose(new CompactionSchedule { Loops = 3, Loop = 2 }, plan));
    }

    /// <summary>A plan of one loop's partitions hands that loop its first job, whatever the loop's index.</summary>
    [Fact]
    public void ALoopTakesTheFirstJobOfAPlanOfItsPartitions()
    {
        CompactionPlan plan = new CompactionPlan { Jobs = [Job(0, 1)], Sharded = true };
        Assert.Same(plan.Jobs[0], CompactionLoop.Choose(new CompactionSchedule { Loops = 3, Loop = 2 }, plan));
        Assert.Null(CompactionLoop.Choose(new CompactionSchedule { Loops = 3, Loop = 2 }, new CompactionPlan { Sharded = true }));
    }

    [Fact]
    public async Task ALoopPacedBelowWhatAJobWroteWaitsBeforeItsNext()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using MemoryObjectStore store = new MemoryObjectStore();
        await using VortexDataset dataset = await CreateAsync(store, 6, ct);
        ConcurrentQueue<CompactionResult> ran = new ConcurrentQueue<CompactionResult>();
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task loop = dataset.RunCompactionAsync(
            new CompactionSchedule { Compaction = Compaction, Idle = TimeSpan.FromMilliseconds(5), BytesPerSecond = 1, Progress = new Recorder(ran) },
            stop.Token);
        await UntilDrainedAsync(dataset, ct);

        // A byte a second, after a job that wrote kilobytes: level 0 fills again and waits.
        await CreateMoreAsync(dataset, 3, ct);
        await Task.Delay(200, ct);
        Assert.Single(ran);
        Assert.True((await dataset.PlanCompactionAsync(Compaction, ct)).HasWork);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loop);
    }

    [Fact]
    public void ALoopWaitsUntilWhatAJobWroteFitsItsRate()
    {
        CompactionSchedule paced = new CompactionSchedule { BytesPerSecond = 1 << 20 };
        Assert.Equal(TimeSpan.FromSeconds(6), paced.PauseAfter(10L << 20, TimeSpan.FromSeconds(4)));
        Assert.Equal(TimeSpan.Zero, paced.PauseAfter(10L << 20, TimeSpan.FromSeconds(12)));
        Assert.Equal(TimeSpan.Zero, new CompactionSchedule().PauseAfter(10L << 20, TimeSpan.Zero));
    }

    /// <summary>
    /// A loop over 200 appends, its jobs done, the clock two windows on: unasked, the loop's vacuum deletes what only the
    /// versions past the window read, commit objects included, until a vacuum would find nothing more. The counter of what
    /// vacuums deleted rises with it. Then, at rest, its turns list nothing: the next vacuum is a period away.
    /// </summary>
    [Fact]
    public async Task ALoopVacuumsWhatLeftTheWindowUnasked()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        ManualClock clock = new ManualClock(new DateTimeOffset(2026, 11, 16, 12, 0, 0, TimeSpan.Zero));
        await using MemoryObjectStore inner = new MemoryObjectStore { TimeProvider = clock };
        await using CountingObjectStore store = new CountingObjectStore(inner);
        Decoders.EnsureRegistered();
        await using VortexDataset dataset = await VortexDataset.CreateAsync(store, ChangeRow.Schema, Options() with { TimeProvider = clock }, ct);
        await CreateMoreAsync(dataset, 200, ct);
        long deleted = 0;
        using MeterListener counted = Deletions(objects => Interlocked.Add(ref deleted, objects));

        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task loop = dataset.RunCompactionAsync(new CompactionSchedule { Compaction = Compaction, Idle = TimeSpan.FromMilliseconds(5), TimeProvider = clock }, stop.Token);
        await UntilDrainedAsync(dataset, ct);
        int objects = inner.Count;
        int commits = await CommitObjectsAsync(inner, ct);
        Assert.True(commits > 200, $"{commits} commit objects");

        // Two windows on, only the latest version is retained: what a vacuum would delete, the loop's deletes.
        clock.Advance(TimeSpan.FromHours(2));
        Assert.True(
            await Eventually.HoldsAsync(async () => (await dataset.VacuumAsync(new VacuumOptions { TimeProvider = clock, DryRun = true }, ct)).Deleted.Length == 0, ct),
            "the loop's vacuum left versions a vacuum would delete");

        // The data objects its jobs replaced went by the loop's own deletes; the commit objects, by its vacuum alone.
        int left = await CommitObjectsAsync(inner, ct);
        Assert.True(left < commits / 4, $"{left} commit objects of {commits} left");

        // The loop's vacuum counts what it deleted as its pass ends, after its last delete: a dry run that finds nothing
        // left to delete can come before the count, and read none of it.
        await Eventually.HoldsAsync(() => Interlocked.Read(ref deleted) >= commits - left, ct);
        Assert.True(Interlocked.Read(ref deleted) >= commits - left, $"{deleted} counted for {commits - left} commit objects deleted");
        Assert.True(inner.Count < objects - (commits - left), $"{inner.Count} objects left of {objects}");

        // At rest, inside the period: a turn refreshes and plans, and lists nothing. The first refresh after the clock's jump
        // lists the commits, as a handle that has not known its version to be the latest for half a window must; when the
        // jump fell between a turn's refresh and its vacuum, that refresh is the next turn's, and would come after the count
        // is reset. It is made here instead, and two turns that ask for the version after it, a head each, let any turn
        // that read the handle before it end first.
        await dataset.RefreshAsync(ct);
        store.Reset();
        Assert.True(await Eventually.HoldsAsync(() => store.CountOf(ObjectOperation.Head) >= 2, ct), "the loop turned no more");
        store.Reset();
        await Task.Delay(100, ct);
        Assert.Equal(0, store.CountOf(ObjectOperation.List));
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loop);
        Assert.Equal(dataset.RowCount, await RowsAsync(dataset, ct));
    }

    /// <summary>The commit objects <paramref name="store"/> holds.</summary>
    private static async Task<int> CommitObjectsAsync(IObjectStore store, CancellationToken ct)
    {
        int count = 0;
        await foreach (ObjectListing _ in store.ListAsync(CommitKey.Prefix, null, ct))
        {
            count++;
        }

        return count;
    }

    /// <summary>Listens to what every vacuum of the process deletes: the counter only rises, whatever other tests vacuum.</summary>
    private static MeterListener Deletions(Action<long> add)
    {
        MeterListener listener = new MeterListener
        {
            InstrumentPublished = static (instrument, listening) =>
            {
                if (instrument.Name == "vortex.dataset.vacuum.objects_deleted")
                {
                    listening.EnableMeasurementEvents(instrument);
                }
            },
        };
        listener.SetMeasurementEventCallback<long>((_, value, _, _) => add(value));
        listener.Start();
        return listener;
    }

    [Fact]
    public async Task AScheduleOutOfRangeIsRefusedBeforeAnythingRuns()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using MemoryObjectStore store = new MemoryObjectStore();
        await using VortexDataset dataset = await CreateAsync(store, 1, ct);
        foreach (CompactionSchedule wrong in (CompactionSchedule[])
            [
                new CompactionSchedule { Loops = 2, Loop = 2 },
                new CompactionSchedule { Loop = -1 },
                new CompactionSchedule { Loops = 0 },
                new CompactionSchedule { Idle = TimeSpan.Zero },
                new CompactionSchedule { BytesPerSecond = -1 },
                new CompactionSchedule { VacuumEvery = TimeSpan.Zero },
            ])
        {
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => dataset.RunCompactionAsync(wrong, ct));
        }
    }

    /// <summary>A job reading one object at <paramref name="from"/> and writing <paramref name="to"/>, for a plan made by hand.</summary>
    private static CompactionJob Job(int from, int to) =>
        new CompactionJob(
            from,
            to,
            CompactionStyle.Leveled,
            CompactionTrigger.LevelSize,
            [new CompactionInput(from, new byte[] { (byte)from }, new ObjectEntry(CommitKey.ForData($"{from:x8}"), (UInt128)(from + 1), 10, 100, UInt128.Zero))],
            1 << 20,
            0);

    /// <summary>Waits until the handle's version, refreshed, has no compaction due.</summary>
    private static async Task UntilDrainedAsync(VortexDataset dataset, CancellationToken ct)
    {
        bool drained = await Eventually.HoldsAsync(
            async () =>
            {
                await dataset.RefreshAsync(ct);
                return !(await dataset.PlanCompactionAsync(Compaction, ct)).HasWork;
            },
            ct);
        Assert.True(drained, "the loop left compaction due");
    }

    private static async Task<long> RowsAsync(VortexDataset dataset, CancellationToken ct) =>
        (await dataset.Scan<ChangeRow>().ToRecordsAsync(ct).ToListAsync(ct)).Count;

    private static DatasetOptions Options() => new DatasetOptions
    {
        Seed = 0x100_9ED,
        Layout = new DatasetLayout { SortKey = [LayoutValue.Column("Key")] },
        RetentionWindow = TimeSpan.FromHours(1),
        Write = new VortexWriteOptions { RowBlockSize = 64, DataBlockTargetBytes = 2 << 10 },
    };

    /// <summary>A clustered dataset of <paramref name="appends"/> objects of fifty rows, each in level 0.</summary>
    private static async Task<VortexDataset> CreateAsync(IObjectStore store, int appends, CancellationToken ct)
    {
        Decoders.EnsureRegistered();
        VortexDataset dataset = await VortexDataset.CreateAsync(store, ChangeRow.Schema, Options(), ct);
        await CreateMoreAsync(dataset, appends, ct);
        return dataset;
    }

    /// <summary>Appends <paramref name="appends"/> objects of fifty rows after every key the dataset holds.</summary>
    private static async Task CreateMoreAsync(VortexDataset dataset, int appends, CancellationToken ct)
    {
        long from = dataset.RowCount;
        for (int append = 0; append < appends; append++)
        {
            ChangeRow[] rows = [.. Enumerable.Range(0, 50).Select(i => new ChangeRow(((from / 50) + append) * 1_000L + i, i * 0.5, Cities[i % Cities.Length]))];
            await using ObjectDraft draft = dataset.StartObject();
            await draft.Writer.WriteAsync<ChangeRow>(rows, ct);
            await dataset.AppendAsync(draft, ct);
        }
    }

    /// <summary>Keeps what a loop reports, once the test lets it.</summary>
    private sealed class Gated(ConcurrentQueue<CompactionResult> into, ManualResetEventSlim gate) : IProgress<CompactionResult>
    {
        public void Report(CompactionResult value)
        {
            gate.Wait(TimeSpan.FromSeconds(30));
            into.Enqueue(value);
        }
    }

    /// <summary>Keeps what a loop reports, on the thread that reports it.</summary>
    /// <summary>What a loop reports, kept in <paramref name="into"/>, and a task for the report of a version.</summary>
    private sealed class Recorder(ConcurrentQueue<CompactionResult> into) : IProgress<CompactionResult>
    {
        private readonly Lock _gate = new Lock();
        private readonly List<(ulong Version, TaskCompletionSource Reported)> _awaited = [];

        public void Report(CompactionResult value)
        {
            lock (_gate)
            {
                into.Enqueue(value);
                foreach ((ulong version, TaskCompletionSource reported) in _awaited)
                {
                    if (version == value.Version)
                    {
                        reported.TrySetResult();
                    }
                }
            }
        }

        /// <summary>Completes once the job that created <paramref name="version"/> is reported, within <see cref="Eventually.Patience"/>.</summary>
        internal Task ReportedAsync(ulong version, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                if (into.Any(result => result.Version == version))
                {
                    return Task.CompletedTask;
                }

                TaskCompletionSource reported = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _awaited.Add((version, reported));
                return reported.Task.WaitAsync(Eventually.Patience, cancellationToken);
            }
        }
    }
}
