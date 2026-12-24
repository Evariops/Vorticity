// Compaction jobs of distinct partitions run side by side: a consolidation of every partition, the background loop, and the
// commits they share. One that fails fails alone.
//
// THE ORACLE IS THE STORE AND THE ROWS: a store that lets no put of a data object through before another is asked with it, which
// jobs run one after the other never get past; and every row read back, once, whatever failed.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO.Pipelines;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Dataset;
using Vorticity.IO;
using Xunit;

namespace Vorticity.Tests.Dataset;

public sealed partial class JobsTogetherTests
{
    private const int Days = 12;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// Twelve partitions consolidated at a degree of one: their objects are put two at once at least, in no more versions than
    /// partitions, and each partition's result is in the plan's order.
    /// </summary>
    [Fact]
    public async Task PartitionsAreConsolidatedSideBySide()
    {
        await using MemoryObjectStore memory = new MemoryObjectStore();
        PutsInPairs store = new PutsInPairs(memory);
        await using VortexDataset dataset = await CreateAsync(store, calmAfter: null);
        List<Row> all = await AppendAsync(dataset);
        CompactionPlan plan = await CompactionPolicy.PlanConsolidationsAsync(dataset, Ct);
        ulong before = dataset.Version;

        store.Holding = true;
        IReadOnlyList<CompactionResult> results = await dataset.ConsolidateAsync(Ct);
        store.Holding = false;

        Assert.Equal(Days, results.Count);
        Assert.All(results, result => Assert.Equal(OperationOutcome.Applied, result.Outcome));
        Assert.Equal(plan.Jobs.Select(job => job.Rows), results.Select(result => result.Rows));
        Assert.InRange(dataset.Version - before, 1ul, (ulong)Days);
        Assert.Empty((await CompactionPolicy.PlanConsolidationsAsync(dataset, Ct)).Jobs);
        await HoldsAsync(dataset, all);
    }

    /// <summary>
    /// One put of twelve refused: the consolidation throws what the store said once the others have ended, what they made is
    /// committed, and the next consolidation makes what is left.
    /// </summary>
    [Fact]
    public async Task AJobThatFailsLeavesTheOthersCommitted()
    {
        await using MemoryObjectStore memory = new MemoryObjectStore();
        PutsInPairs store = new PutsInPairs(memory);
        await using VortexDataset dataset = await CreateAsync(store, calmAfter: null);
        List<Row> all = await AppendAsync(dataset);

        store.Fails = 5;
        await Assert.ThrowsAsync<TimeoutException>(() => dataset.ConsolidateAsync(Ct).AsTask());
        int left = (await CompactionPolicy.PlanConsolidationsAsync(dataset, Ct)).Jobs.Length;
        Assert.InRange(left, 1, Days - 1);
        await HoldsAsync(dataset, all);

        IReadOnlyList<CompactionResult> results = await dataset.ConsolidateAsync(Ct);
        Assert.Equal(left, results.Count);
        await HoldsAsync(dataset, all);
    }

    /// <summary>The background loop runs the merges due of several partitions side by side, and drains them all.</summary>
    [Fact]
    public async Task ALoopRunsThePartitionsDueSideBySide()
    {
        await using MemoryObjectStore memory = new MemoryObjectStore();
        PutsInPairs store = new PutsInPairs(memory);
        await using VortexDataset dataset = await CreateAsync(store, calmAfter: null);
        List<Row> all = await AppendAsync(dataset);

        store.Holding = true;
        Results results = new Results();
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        Task loop = dataset.RunCompactionAsync(new CompactionSchedule { Idle = TimeSpan.FromMilliseconds(5), Progress = results }, stop.Token);
        await Eventually.HoldsAsync(() => results.All.Count >= Days, Ct);
        store.Holding = false;
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loop);

        Assert.All(results.All, result => Assert.Equal(OperationOutcome.Applied, result.Outcome));
        Assert.Null((await dataset.PlanCompactionAsync(cancellationToken: Ct)).Job);
        await HoldsAsync(dataset, all);
    }

    /// <summary>A loop that paces what it writes runs one job at a time, however many partitions are due.</summary>
    [Fact]
    public async Task APacedLoopRunsOneJobAtATime()
    {
        await using MemoryObjectStore memory = new MemoryObjectStore();
        PutsInPairs store = new PutsInPairs(memory);
        await using VortexDataset dataset = await CreateAsync(store, calmAfter: null);
        _ = await AppendAsync(dataset);
        ulong before = dataset.Version;

        Results results = new Results();
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        Task loop = dataset.RunCompactionAsync(
            new CompactionSchedule { Idle = TimeSpan.FromMilliseconds(5), BytesPerSecond = 1, Progress = results }, stop.Token);
        await Eventually.HoldsAsync(() => !results.All.IsEmpty, Ct);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loop);

        Assert.Single(results.All);
        Assert.Equal(before + 1, dataset.Version);
    }

    /// <summary>
    /// Three moves to level 1 asked at once: the first commits alone, the two that came meanwhile together. One of these two
    /// names objects too old to commit, which refuses the commit of both: it fails alone, the other committed after it.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACommitRefusedForOneJobIsMadeForTheOthers(bool old)
    {
        await using MemoryObjectStore memory = new MemoryObjectStore();
        PutsInPairs store = new PutsInPairs(memory);
        await using VortexDataset dataset = await CreateAsync(store, calmAfter: null);
        List<Row> all = await AppendAsync(dataset);
        CompactionPlan plan = await CompactionPolicy.PlanConsolidationsAsync(dataset, Ct);
        ulong before = dataset.Version;

        JobCommits commits = new JobCommits(dataset, Ct);
        TaskCompletionSource commit = store.HoldCommits();
        Task<CommitResult>[] asked =
        [
            commits.CommitAsync(MoveOf(plan.Jobs[0], null), TimeSpan.Zero).AsTask(),
            commits.CommitAsync(MoveOf(plan.Jobs[1], old ? DateTimeOffset.UtcNow.AddYears(-1) : null), TimeSpan.Zero).AsTask(),
            commits.CommitAsync(MoveOf(plan.Jobs[2], null), TimeSpan.Zero).AsTask(),
        ];
        Assert.DoesNotContain(asked, task => task.IsCompleted);
        commit.SetResult();

        Assert.Equal(before + 1, (await asked[0]).Version);
        Assert.Equal(before + 2, (await asked[2]).Version);
        Assert.Equal([OperationOutcome.Applied], (await asked[2]).Outcomes);
        if (old)
        {
            await Assert.ThrowsAsync<DatasetIntegrityException>(() => asked[1]);
        }
        else
        {
            Assert.Equal(before + 2, (await asked[1]).Version);
            Assert.Equal([OperationOutcome.Applied], (await asked[1]).Outcomes);
        }

        Assert.Equal(before + 2, dataset.Version);
        await HoldsAsync(dataset, all);
    }

    /// <summary>The first object of <paramref name="job"/> moved to level 1 whole.</summary>
    private static DatasetOperation.ReplaceObjects MoveOf(CompactionJob job, DateTimeOffset? firstPut)
    {
        CompactionInput input = job.Inputs[0];
        return new DatasetOperation.ReplaceObjects([(input.Level, input.Key)], [(1, input.Key, input.Entry)]) { FirstPutAt = firstPut };
    }

    private static ValueTask<VortexDataset> CreateAsync(IObjectStore store, TimeSpan? calmAfter) => VortexDataset.CreateAsync(store, Row.Schema, new DatasetOptions
    {
        Layout = new DatasetLayout
        {
            Partition = LayoutValue.Column(nameof(Row.Day)),
            SortKey = [LayoutValue.Column(nameof(Row.Service))],
            ObjectBytes = 64 << 20,
            MergeFanout = 4,
            CalmAfter = calmAfter,
        },
        ContentsObjectBytes = 0,
        Identifiers = [nameof(Row.Sequence)],
    }, Ct);

    /// <summary>Four appends of each of the days, of as many rows more as the day is late: a size class full in each.</summary>
    private static async Task<List<Row>> AppendAsync(VortexDataset dataset)
    {
        List<Row> all = [];
        Random random = new Random(41);
        for (int a = 0; a < 4; a++)
        {
            for (int day = 0; day < Days; day++)
            {
                Row[] rows = [.. Enumerable.Range(0, 10 + day).Select(i => new Row(day, $"svc-{random.Next(0, 6)}", all.Count + i))];
                all.AddRange(rows);
                await using ObjectDraft draft = dataset.StartObject();
                await draft.Writer.WriteAsync<Row>(rows, Ct);
                await dataset.AppendAsync(draft, Ct);
            }
        }

        return all;
    }

    /// <summary>The dataset holds <paramref name="all"/>, each row once, and finds one by its identifier.</summary>
    private static async Task HoldsAsync(VortexDataset dataset, List<Row> all)
    {
        Assert.Equal(all.OrderBy(r => r.Sequence), (await dataset.Scan<Row>().ToRecordsAsync(Ct).ToListAsync(Ct)).OrderBy(r => r.Sequence));
        Assert.True((await dataset.VerifyAsync(cancellationToken: Ct)).Holds);
        long looked = all[all.Count / 3].Sequence;
        Assert.Equal([all[all.Count / 3]], await dataset.Scan<Row>().Where(r => r.Sequence == looked).ToRecordsAsync(Ct).ToListAsync(Ct));
    }

    private sealed class Results : IProgress<CompactionResult>
    {
        internal ConcurrentQueue<CompactionResult> All { get; } = new ConcurrentQueue<CompactionResult>();

        public void Report(CompactionResult value) => All.Enqueue(value);
    }

    /// <summary>
    /// A store that holds the first put of a data object, while <see cref="Holding"/>, until another is asked, and fails after
    /// ten seconds when none is; that refuses the put of the data object numbered <see cref="Fails"/>; and that holds the next
    /// commit until told.
    /// </summary>
    private sealed class PutsInPairs(IObjectStore inner) : ForwardingStore(inner)
    {
        private readonly TaskCompletionSource _second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        private TaskCompletionSource? _commit;
        private int _held;
        private int _puts;

        internal bool Holding { get; set; }

        internal int Fails { get; set; }

        internal TaskCompletionSource HoldCommits() => _commit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<PutOutcome> PutAsync(string key, PipeReader content, long length, PutCondition condition, CancellationToken cancellationToken)
        {
            if (key.StartsWith("data/", StringComparison.Ordinal))
            {
                if (Fails > 0 && Interlocked.Increment(ref _puts) == Fails)
                {
                    TimeoutException refused = new TimeoutException("The store takes no more.");
                    await content.CompleteAsync(refused);
                    throw refused;
                }

                if (Holding && Interlocked.Increment(ref _held) == 1)
                {
                    await _second.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
                }
                else if (Holding)
                {
                    _second.TrySetResult();
                }
            }
            else if (_commit is { } held)
            {
                await held.Task.WaitAsync(cancellationToken);
            }

            return await Inner.PutAsync(key, content, length, condition, cancellationToken);
        }
    }

    [VortexRecord]
    public partial record struct Row(int Day, string Service, long Sequence);
}
