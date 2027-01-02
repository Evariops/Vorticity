// What a compaction job's input does when it lacks room for its next batch, and what its merge does when there will never be
// any: it ends at the key it reached, and the job commits what it merged.
//
// THE ORACLES: a scan delivers every row of its object, whatever it had to wait for;
// and a dataset whose consolidation ended short of room part way holds, once the rest is consolidated, the rows it was
// appended, each once.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Buffers;
using Vorticity.Dataset;
using Vorticity.Paging;
using Vorticity.Scanning;
using Xunit;

namespace Vorticity.Tests.Dataset;

public sealed partial class JobRoomTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The distinct messages the heavy object's rows name, kept in a dictionary a reader decodes whole.</summary>
    private const int Messages = 2_000;

    /// <summary>
    /// Messages of some 600 bytes each, of words that repeat: their dictionary's values are compressed, and a reader of
    /// any row of their chunk decodes them whole, 1.2 MB in a block of 2 MiB.
    /// </summary>
    private static readonly string[] Texts = [.. Enumerable.Range(0, Messages).Select(static m =>
        string.Join(' ', Enumerable.Range(0, 60).Select(w => $"word{(m * 31 + w * 7) % 97:D2}-{m % 13}")) + $" #{m:D5}")];

    /// <summary>
    /// Five hundred messages of some 64 KiB each, of words that repeat: a dictionary of 32 MB of values, compressed to
    /// little, which a reader of any row of its chunk decodes whole. What an object a small budget cannot hold open names.
    /// </summary>
    private static readonly Lazy<string[]> Long = new Lazy<string[]>(static () => [.. Enumerable.Range(0, 500).Select(static m =>
        string.Join(' ', Enumerable.Range(0, 6_400).Select(w => $"word{(m * 31 + w * 7) % 97:D2}-{m % 13}")) + $" #{m:D5}")]);

    /// <summary>
    /// The rows of an object that names each of <see cref="Long"/>'s messages twice: 64 MB of text in the writer's hands, which
    /// a 32-bit process has the addresses for beside the four other objects and what reads them back.
    /// </summary>
    private const int HeavyRows = 1_000;

    /// <summary>
    /// A scan that lacks the room for what a chunk decodes whole asks its consumer's job to give some back, on the consumer's
    /// flow, and makes its split again once the room is there: others hold the budget but two mebibytes until the scan asks,
    /// and give it back then. The scan delivers every row.
    /// </summary>
    [Fact]
    public async Task AnInputShortOfRoomHasItsJobMakeRoomAndRunsItsSplitAgain()
    {
        await using VortexSession session = VortexSession.Create(static o => o.MaxDegreeOfParallelism = 1);
        await using MemoryObjectStore store = new MemoryObjectStore();
        await using VortexDataset dataset = await VortexDataset.CreateAsync(store, Line.Schema, Options(session), Ct);
        ObjectEntry entry = await AppendHeavyAsync(dataset, rows: 40_000);

        QueryMemoryBudget budget = Budgets.Of(64L << 20);
        IDisposable? others = Budgets.Press(budget, budget.CeilingBytes - (2L << 20));
        int asked = 0;
        (long rows, BatchHandover handover) = await ScanAsync(dataset, entry, budget, level =>
        {
            // What the job gives back at its first level: here, what the others held, once.
            if (level > 0 || Interlocked.Exchange(ref others, null) is not { } held)
            {
                return new ValueTask<bool>(false);
            }

            asked++;
            held.Dispose();
            return new ValueTask<bool>(true);
        });

        Assert.Equal(entry.Rows, rows);
        Assert.Equal(1, asked);
        Assert.InRange(handover.Reruns, 1, 8);
        Assert.Equal(0, budget.ReservedBytes);
    }

    /// <summary>
    /// A scan that will never have the room it cannot go on without, its consumer's job having nothing left to give back,
    /// tells its consumer so on the consumer's flow, and how much it needed: the consumer's merge ends there. It holds nothing
    /// any more.
    /// </summary>
    [Fact]
    public async Task AnInputShortOfRoomWithNothingLeftToGiveBackTellsItsConsumer()
    {
        await using VortexSession session = VortexSession.Create(static o => o.MaxDegreeOfParallelism = 1);
        await using MemoryObjectStore store = new MemoryObjectStore();
        await using VortexDataset dataset = await VortexDataset.CreateAsync(store, Line.Schema, Options(session), Ct);
        ObjectEntry entry = await AppendHeavyAsync(dataset, rows: 40_000);

        // Two mebibytes for good: the dictionary's two do not fit, and no level gives anything back.
        QueryMemoryBudget budget = Budgets.Of(64L << 20);
        using IDisposable others = Budgets.Press(budget, budget.CeilingBytes - (2L << 20));
        await Assert.ThrowsAsync<VortexMemoryException>(
            async () => await ScanAsync(dataset, entry, budget, static _ => new ValueTask<bool>(false)));
        Assert.Equal(budget.CeilingBytes - (2L << 20), budget.ReservedBytes);
    }

    /// <summary>
    /// A consolidation of four objects that follow one another along the keys, two by two, the third holding a dictionary
    /// a reader decodes whole, run under a budget that dictionary does not fit: its merge opens the first two, comes to
    /// the third at its first key, has the job give back what it started ahead, and ends there. The job commits what it
    /// merged, a piece of itself: the rows below that key in level 1, the first object gone, the second left in level 0
    /// with its first rows marked, the third and the fourth as they were. Consolidated to the end under a budget that
    /// holds them, the dataset holds every row it was appended, once.
    /// </summary>
    /// <remarks>
    /// The job is planned by a handle under a large budget and run by one under a small budget: a handle's own plan counts
    /// the third object at what its entry says it holds open, and takes no job that holds it.
    /// </remarks>
    [Fact]
    public async Task AMergeShortOfRoomEndsAtItsKeyAndCommitsWhatItMerged()
    {
        // A budget that holds the first two objects open and the writer of a small object, 11 MiB whatever it writes, and
        // not the third's dictionary, 32 MB of values in a block of the next power of two.
        const long Small = 32L << 20;
        QueryMemoryBudget budget = Budgets.Of(Small);
        await using VortexSession session = VortexSession.Create(o => o.JobMemoryBudget = budget);
        await using VortexSession large = VortexSession.Create(static o => o.JobMemoryBudget = Budgets.Of(4L << 30));
        await using MemoryObjectStore store = new MemoryObjectStore();
        await using VortexDataset dataset = await VortexDataset.CreateAsync(store, Line.Schema, Options(session), Ct);

        // Services 000 to 199, 100 to 299, 200 to 399 and 300 to 499: each object starts where the one two before it ends.
        List<Line> all = [];
        await AppendAsync(dataset, all, Light(all.Count, services: 0..200));
        await AppendAsync(dataset, all, Light(all.Count, services: 100..300));
        string[] texts = Long.Value;
        await AppendAsync(dataset, all, [.. Enumerable.Range(0, HeavyRows).Select(i => new Line(0, $"svc-{200 + (i / 5):D3}", all.Count + i, texts[i * 7 % texts.Length]))]);
        await AppendAsync(dataset, all, Light(all.Count, services: 300..500));

        List<ObjectEntry> appended = await EntriesAsync(dataset, 0);
        Assert.Equal(4, appended.Count);
        ObjectEntry heavy = appended.MaxBy(static entry => entry.OpenBytes)!;
        Assert.True(heavy.OpenBytes >= Small, $"the heavy object holds {heavy.OpenBytes:N0} bytes open, which a budget of {Small:N0} may hold");

        await using VortexDataset wide = await VortexDataset.OpenAsync(store, Options(large), Ct);
        CompactionJob whole = Assert.Single((await CompactionPolicy.PlanConsolidationsAsync(wide, Ct)).Jobs);
        Assert.Equal((CompactionTrigger.Consolidation, 4), (whole.Trigger, whole.Inputs.Count));

        CompactionResult? stopped = await dataset.RunWithinBudgetAsync(whole, static _ => new ValueTask<CompactionJob?>((CompactionJob?)null), Ct);

        Assert.NotNull(stopped);
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"STOPPED: {stopped.ObjectsIn} -> {stopped.ObjectsOut} objects, {stopped.Rows:N0} rows, by {stopped.StoppedBy}; held {stopped.MemoryReserved:N0}");
        Assert.True(stopped.StoppedShort, "the consolidation ran to its end under a budget its third input does not fit");
        Assert.Equal(OperationOutcome.Applied, stopped.Outcome);
        Assert.True(stopped.Piece);

        // The first object whole, and the second's services 100 to 200: every row below the third object's first key.
        string firstOfHeavy = "svc-200";
        long below = all.Count(row => row.Sequence < 8_000 && (string.CompareOrdinal(row.Service, firstOfHeavy) < 0 || row.Service == firstOfHeavy));
        Assert.Equal(below, stopped.Rows);
        Assert.Equal(2, stopped.ObjectsIn);
        Assert.Equal(0, budget.ReservedBytes);

        await dataset.RefreshAsync(Ct);
        Assert.Equal(stopped.ObjectsOut, (await EntriesAsync(dataset, 1)).Count);
        List<ObjectEntry> left = await EntriesAsync(dataset, 0);
        Assert.Equal(3, left.Count);
        Assert.Equal(all.Count - below, left.Sum(static entry => entry.Rows));
        Assert.Single(left, static entry => entry.Deletions.LeadingRun > 0);
        Assert.Equal(all.OrderBy(static row => row.Sequence), (await dataset.Scan<Line>().ToRecordsAsync(Ct).ToListAsync(Ct)).OrderBy(static row => row.Sequence));

        // The rest, under a budget that holds it: the rows left in level 0 join those the piece wrote, none of them twice.
        await wide.RefreshAsync(Ct);
        IReadOnlyList<CompactionResult> rest = await wide.ConsolidateAsync(Ct);
        Assert.NotEmpty(rest);
        Assert.All(rest, static job => Assert.False(job.StoppedShort));
        Assert.Empty(await EntriesAsync(wide, 0));
        Assert.Equal(all.OrderBy(static row => row.Sequence), (await wide.Scan<Line>().ToRecordsAsync(Ct).ToListAsync(Ct)).OrderBy(static row => row.Sequence));
    }

    /// <summary>
    /// A consolidation of three objects that all start at the first key, the third holding, past its first 8 192 rows, a
    /// dictionary a reader decodes whole, run under a budget that dictionary does not fit. Its merge opens the three, goes
    /// through the third's first rows, and ends where the third's next batch finds no room: no input is being opened, and
    /// nothing in the merge says what key that batch starts at. The key is read in the third's file, through the key's
    /// columns alone; it lies past the last key written, so the object being written is sealed and the job commits what it
    /// merged, where it gave up everything before its first sealed object. Consolidated to the end under a budget that
    /// holds it, the dataset holds every row once.
    /// </summary>
    [Fact]
    public async Task AMergeStoppedByAnInputsNextBatchReadsItsNextKeyAndCommits()
    {
        const long Small = 32L << 20;
        (VortexSession session, VortexSession large, MemoryObjectStore store, VortexDataset dataset, List<Line> all) = await HeavyPastItsFirstRowsAsync(Small, sharedKey: false);
        await using (session)
        await using (large)
        await using (store)
        await using (dataset)
        {
            await using VortexDataset wide = await VortexDataset.OpenAsync(store, Grouped(large), Ct);
            CompactionJob whole = Assert.Single((await CompactionPolicy.PlanConsolidationsAsync(wide, Ct)).Jobs);
            Assert.Equal((CompactionTrigger.Consolidation, 3), (whole.Trigger, whole.Inputs.Count));

            CompactionResult? stopped = await dataset.RunWithinBudgetAsync(whole, static _ => new ValueTask<CompactionJob?>((CompactionJob?)null), Ct);

            Assert.NotNull(stopped);
            TestContext.Current.TestOutputHelper?.WriteLine(
                $"STOPPED: {stopped.ObjectsIn} -> {stopped.ObjectsOut} objects, {stopped.Rows:N0} rows of {all.Count:N0}, {stopped.StoppedHow}; by {stopped.StoppedBy}");
            Assert.True(stopped.StoppedShort, "the consolidation ran to its end under a budget its third input does not fit");
            Assert.Equal(OperationOutcome.Applied, stopped.Outcome);
            Assert.Contains("its next key read past the last one written", stopped.StoppedHow, StringComparison.Ordinal);
            Assert.InRange(stopped.Rows, 1, all.Count - 1);
            Assert.Equal(3, stopped.ObjectsIn);

            // Every input gave its first rows and keeps the rest, marked: none is gone, none is as it was.
            await dataset.RefreshAsync(Ct);
            List<ObjectEntry> left = await EntriesAsync(dataset, 0);
            Assert.Equal(3, left.Count);
            Assert.Equal(all.Count - stopped.Rows, left.Sum(static entry => entry.Rows));
            Assert.All(left, static entry => Assert.True(entry.Deletions.LeadingRun > 0, "an input gave none of its rows"));
            Assert.Equal(all.OrderBy(static row => row.Sequence), (await dataset.Scan<Line>().ToRecordsAsync(Ct).ToListAsync(Ct)).OrderBy(static row => row.Sequence));

            await wide.RefreshAsync(Ct);
            IReadOnlyList<CompactionResult> rest = await wide.ConsolidateAsync(Ct);
            Assert.NotEmpty(rest);
            Assert.Empty(await EntriesAsync(wide, 0));
            Assert.Equal(all.OrderBy(static row => row.Sequence), (await wide.Scan<Line>().ToRecordsAsync(Ct).ToListAsync(Ct)).OrderBy(static row => row.Sequence));
        }
    }

    /// <summary>
    /// The same three objects merged as a size class is, what they become staying in level 0: ended short of room with the first
    /// rows of each and none of them whole, the merge would leave four objects where there were three, for the next to merge
    /// back. It commits nothing, and the dataset is as it was.
    /// </summary>
    [Fact]
    public async Task AMergeWithinLevelZeroCommitsNothingThatLeavesAsManyObjects()
    {
        const long Small = 32L << 20;
        (VortexSession session, VortexSession large, MemoryObjectStore store, VortexDataset dataset, List<Line> all) = await HeavyPastItsFirstRowsAsync(Small, sharedKey: false);
        await using (session)
        await using (large)
        await using (store)
        await using (dataset)
        {
            await using VortexDataset wide = await VortexDataset.OpenAsync(store, Grouped(large), Ct);
            CompactionJob whole = Assert.Single((await CompactionPolicy.PlanConsolidationsAsync(wide, Ct)).Jobs);
            CompactionJob tier = new CompactionJob(0, 0, whole.Style, CompactionTrigger.Tier, whole.Inputs, whole.TargetBytes, whole.FirstRow);

            JobRun run = await DatasetCompactor.RunAsync(dataset, tier, Ct);

            Assert.True(run.Compacted is null, $"the merge committed {run.Compacted?.Rows} rows of {all.Count}: {run.Compacted?.ObjectsIn} -> {run.Compacted?.ObjectsOut} objects");
            Assert.NotNull(run.Stopped);
            await dataset.RefreshAsync(Ct);
            List<ObjectEntry> left = await EntriesAsync(dataset, 0);
            Assert.Equal(3, left.Count);
            Assert.All(left, static entry => Assert.False(entry.HasDeletions));

            // Run until it commits, past its budget at last, it merges the three.
            CompactionResult? merged = await dataset.RunWithinBudgetAsync(tier, _ => new ValueTask<CompactionJob?>(tier), Ct);
            Assert.NotNull(merged);
            Assert.Equal((3L, (long)all.Count), (merged.ObjectsIn, merged.Rows));
            await dataset.RefreshAsync(Ct);
            Assert.True((await EntriesAsync(dataset, 0)).Count < 3);
            Assert.Equal(all.OrderBy(static row => row.Sequence), (await dataset.Scan<Line>().ToRecordsAsync(Ct).ToListAsync(Ct)).OrderBy(static row => row.Sequence));
        }
    }

    /// <summary>
    /// The same three objects under a key several rows share, the third's heavy rows starting inside the rows of one
    /// service: the next row of the input whose batch found no room holds the key the last run ended on. Sealed there, the
    /// object would end in the middle of a key. The merge's end is judged not to be on a whole key, the job commits
    /// nothing, and the dataset is as it was.
    /// </summary>
    [Fact]
    public async Task AMergeStoppedInTheMiddleOfAKeyCommitsNothing()
    {
        const long Small = 32L << 20;
        (VortexSession session, VortexSession large, MemoryObjectStore store, VortexDataset dataset, List<Line> all) = await HeavyPastItsFirstRowsAsync(Small, sharedKey: true);
        await using (session)
        await using (large)
        await using (store)
        await using (dataset)
        {
            await using VortexDataset wide = await VortexDataset.OpenAsync(store, Grouped(large, sharedKey: true), Ct);
            CompactionJob whole = Assert.Single((await CompactionPolicy.PlanConsolidationsAsync(wide, Ct)).Jobs);

            JobRun run = await DatasetCompactor.RunAsync(dataset, whole, Ct);
            JobStopped? given = run.Stopped;
            CompactionResult? stopped = run.Compacted;

            TestContext.Current.TestOutputHelper?.WriteLine($"GIVEN UP: {given?.Reason}; stopped {stopped?.StoppedHow}");
            Assert.True(stopped is null, $"the merge committed {stopped?.Rows} rows, its end judged: {stopped?.StoppedHow}");
            Assert.NotNull(given);

            await dataset.RefreshAsync(Ct);
            Assert.Empty(await EntriesAsync(dataset, 1));
            List<ObjectEntry> left = await EntriesAsync(dataset, 0);
            Assert.Equal(3, left.Count);
            Assert.All(left, static entry => Assert.False(entry.HasDeletions));
            Assert.Equal(all.Count, await dataset.ScanBuilder().CountAsync(Ct));
        }
    }

    /// <summary>
    /// The same objects under the shared key, the heavy one appended first and its heavy rows starting where a service
    /// does: the input whose batch found no room goes on at another key, but the two others, which come after it in the
    /// rows of one key, still hold the service the last run ended on. The merge's end is not on a whole key, whatever the
    /// next key of the input that stopped it: the job commits nothing, and the dataset is as it was.
    /// </summary>
    [Fact]
    public async Task AMergeStoppedWhileAnotherInputHoldsItsLastKeyCommitsNothing()
    {
        const long Small = 32L << 20;
        (VortexSession session, VortexSession large, MemoryObjectStore store, VortexDataset dataset, List<Line> all) =
            await HeavyPastItsFirstRowsAsync(Small, sharedKey: true, heavyFirst: true, each: 32);
        await using (session)
        await using (large)
        await using (store)
        await using (dataset)
        {
            await using VortexDataset wide = await VortexDataset.OpenAsync(store, Grouped(large, sharedKey: true), Ct);
            CompactionJob whole = Assert.Single((await CompactionPolicy.PlanConsolidationsAsync(wide, Ct)).Jobs);

            JobRun run = await DatasetCompactor.RunAsync(dataset, whole, Ct);
            CompactionResult? stopped = run.Compacted;
            JobStopped given = Assert.IsType<JobStopped>(run.Stopped);

            TestContext.Current.TestOutputHelper?.WriteLine($"GIVEN UP: {given.Reason}");
            Assert.Null(stopped);
            await dataset.RefreshAsync(Ct);
            Assert.Empty(await EntriesAsync(dataset, 1));
            List<ObjectEntry> left = await EntriesAsync(dataset, 0);
            Assert.Equal(3, left.Count);
            Assert.All(left, static entry => Assert.False(entry.HasDeletions));
            Assert.Equal(all.Count, await dataset.ScanBuilder().CountAsync(Ct));
        }
    }

    /// <summary>
    /// Three objects of one day that all start at the first service: two of light rows over every service, and one
    /// whose first 8 192 rows are light and whose rows past them name the long messages, in the chunk a group's end
    /// starts there (<see cref="DatasetOptions.GroupRows"/>); the last appended, or the first with
    /// <paramref name="heavyFirst"/>. Under <paramref name="small"/>, its first rows are read as the others are, and its
    /// dictionary does not fit beside them. With <paramref name="sharedKey"/>, the key is the service alone,
    /// <paramref name="each"/> rows a service: at thirty, the heavy rows start inside a service's; at thirty-two, where
    /// one starts.
    /// </summary>
    private static async Task<(VortexSession Session, VortexSession Large, MemoryObjectStore Store, VortexDataset Dataset, List<Line> All)> HeavyPastItsFirstRowsAsync(
        long small, bool sharedKey, bool heavyFirst = false, int each = 30)
    {
        const int Light = 8_192;
        VortexSession session = VortexSession.Create(o => o.JobMemoryBudget = Budgets.Of(small));
        VortexSession large = VortexSession.Create(static o => o.JobMemoryBudget = Budgets.Of(4L << 30));
        MemoryObjectStore store = new MemoryObjectStore();
        VortexDataset dataset = await VortexDataset.CreateAsync(store, Line.Schema, Grouped(session, sharedKey), Ct);
        List<Line> all = [];
        int services = (Light + HeavyRows + each - 1) / each;
        string[] texts = Long.Value;
        // The heavy object first in the tree's order, which is the order of a key's rows in the merge: the light ones then
        // start a service later, the objects' first keys telling them apart where their identifiers would.
        int from = heavyFirst ? 1 : 0;
        Line[] Over(long first) => [.. Enumerable.Range(0, services * each).Select(i => new Line(0, $"svc-{(i / each) + from:D3}", first + i, "m"))];
        Line[] HeavyPast(long first) => [.. Enumerable.Range(0, Light + HeavyRows).Select(i =>
            new Line(0, $"svc-{i / each:D3}", first + i, i < Light ? "m" : texts[i * 7 % texts.Length]))];
        if (heavyFirst)
        {
            await AppendAsync(dataset, all, HeavyPast(all.Count));
        }

        await AppendAsync(dataset, all, Over(all.Count));
        await AppendAsync(dataset, all, Over(all.Count));
        if (!heavyFirst)
        {
            await AppendAsync(dataset, all, HeavyPast(all.Count));
        }

        return (session, large, store, dataset, all);
    }

    /// <summary>
    /// <see cref="Options"/> with the chunks of every column ending together every 8 192 rows, so that an object's rows
    /// past them lie in chunks of their own; with <paramref name="sharedKey"/>, sorted by the service alone.
    /// </summary>
    private static DatasetOptions Grouped(VortexSession session, bool sharedKey = false)
    {
        DatasetOptions options = Options(session);
        return options with
        {
            GroupRows = 8_192,
            Layout = sharedKey
                ? options.Layout! with { SortKey = [LayoutValue.Column(nameof(Line.Service))] }
                : options.Layout,
        };
    }

    /// <summary>
    /// The consolidation of what a merge ended short of room left in level 0 leaves an object that merge wrote at its
    /// size as it is: the handle that committed it keeps the key it ends at, past which every row left lies
    /// (<see cref="VortexDataset.NoteTakenThrough"/>), where the rows' sparse index tells where they start to a granule
    /// only, in which the object ends, and it was read again. The object stays in level 1, the same object, and the
    /// dataset holds every row once.
    /// </summary>
    /// <remarks>
    /// The stop of <see cref="AMergeShortOfRoomEndsAtItsKeyAndCommitsWhatItMerged"/> seals the object it was writing,
    /// short of its size, which the next piece takes with its own rows and keeps no key for. The key is given here as a
    /// merge that committed objects ended by their size gives it, to the handle that consolidates the rest.
    /// </remarks>
    [Fact]
    public async Task TheConsolidationAfterAStopLeavesTheObjectsItWroteAtTheirSize()
    {
        const long Small = 32L << 20;
        QueryMemoryBudget budget = Budgets.Of(Small);
        await using VortexSession session = VortexSession.Create(o => o.JobMemoryBudget = budget);
        await using VortexSession large = VortexSession.Create(static o => o.JobMemoryBudget = Budgets.Of(4L << 30));
        await using MemoryObjectStore store = new MemoryObjectStore();
        await using VortexDataset dataset = await VortexDataset.CreateAsync(store, Line.Schema, Options(session, indexed: true), Ct);
        List<Line> all = [];
        await AppendAsync(dataset, all, Light(all.Count, services: 0..200));
        await AppendAsync(dataset, all, Light(all.Count, services: 100..300));
        string[] texts = Long.Value;
        await AppendAsync(dataset, all, [.. Enumerable.Range(0, HeavyRows).Select(i => new Line(0, $"svc-{200 + (i / 5):D3}", all.Count + i, texts[i * 7 % texts.Length]))]);
        await AppendAsync(dataset, all, Light(all.Count, services: 300..500));

        await using VortexDataset wide = await VortexDataset.OpenAsync(store, Options(large, indexed: true), Ct);
        CompactionJob whole = Assert.Single((await CompactionPolicy.PlanConsolidationsAsync(wide, Ct)).Jobs);
        CompactionResult? stopped = await dataset.RunWithinBudgetAsync(whole, static _ => new ValueTask<CompactionJob?>((CompactionJob?)null), Ct);
        Assert.True(stopped is { StoppedShort: true, Outcome: OperationOutcome.Applied });

        await wide.RefreshAsync(Ct);
        ObjectEntry written = Assert.Single(await EntriesAsync(wide, 1));
        ObjectEntry marked = Assert.Single(await EntriesAsync(wide, 0), static entry => entry.Deletions.LeadingRun > 0);
        wide.NoteTakenThrough(marked.Key, marked.Deletions.LeadingRun, written.LastKey.Span);

        IReadOnlyList<CompactionResult> rest = await wide.ConsolidateAsync(Ct);

        Assert.NotEmpty(rest);
        Assert.Empty(await EntriesAsync(wide, 0));
        Assert.Contains(await EntriesAsync(wide, 1), entry => entry.Key == written.Key);
        Assert.Equal(all.Count - written.Rows, rest.Sum(static job => job.Rows));
        Assert.Equal(all.OrderBy(static row => row.Sequence), (await wide.Scan<Line>().ToRecordsAsync(Ct).ToListAsync(Ct)).OrderBy(static row => row.Sequence));
    }

    /// <summary>
    /// The rows of <paramref name="entry"/>'s object read as a merge reads an input, its batches handed over, in the memory of
    /// a work under <paramref name="budget"/> whose job gives back what <paramref name="makeRoom"/> does: how many, and what
    /// the scan handed them over through.
    /// </summary>
    private static async Task<(long Rows, BatchHandover Handover)> ScanAsync(
        VortexDataset dataset, ObjectEntry entry, QueryMemoryBudget budget, Func<int, ValueTask<bool>> makeRoom)
    {
        BatchHandover handover = new BatchHandover { MakeRoom = makeRoom };
        using Work work = budget.Engine.Begin(budget.Ceiling);
        long rows = 0;
        ObjectLease lease = await dataset.RentAsync(entry, Ct);
        await using (lease.ConfigureAwait(false))
        {
            ScanBuilder scan = lease.File.ScanBuilder().WithWork(work).WithPrefetch(1).WithConsumerLane()
                .WithMaxBatchRows(1_024).WithWindowRows(1_024).WithHandover(handover);
            await foreach (RecordBatch batch in scan.ExecuteAsync().WithCancellation(Ct).ConfigureAwait(false))
            {
                rows += batch.RowCount;
            }
        }

        return (rows, handover);
    }

    /// <summary>An object of <paramref name="rows"/> rows that name the long messages, appended, and its entry.</summary>
    private static async Task<ObjectEntry> AppendHeavyAsync(VortexDataset dataset, int rows)
    {
        Random random = new Random(11);
        List<Line> all = [];
        await AppendAsync(dataset, all, [.. Enumerable.Range(0, rows).Select(i => new Line(0, $"svc-{random.Next(0, 12):D3}", i, Texts[random.Next(Messages)]))]);
        return Assert.Single(await EntriesAsync(dataset, 0));
    }

    /// <summary>Twenty rows of a one-letter message for each service of <paramref name="services"/>, numbered from <paramref name="first"/>.</summary>
    private static Line[] Light(long first, Range services) =>
        [.. Enumerable.Range(services.Start.Value, services.End.Value - services.Start.Value)
            .SelectMany(service => Enumerable.Range(0, 20).Select(i => (service, i)))
            .Select((row, at) => new Line(0, $"svc-{row.service:D3}", first + at, "m"))];

    /// <summary>The entries of level <paramref name="level"/>, in key order.</summary>
    private static async Task<List<ObjectEntry>> EntriesAsync(VortexDataset dataset, int level)
    {
        List<ObjectEntry> entries = [];
        await foreach ((_, ObjectEntry parsed) in dataset.Snapshot.EntriesAsync(level, Ct).ConfigureAwait(false))
        {
            entries.Add(parsed);
        }

        return entries;
    }

    /// <summary>
    /// The options of a dataset under <paramref name="session"/>; with <paramref name="indexed"/>, its objects' entries
    /// carry their table of contents and the sparse index of their keys however small they are, as a large object's do,
    /// which a consolidation in pieces reads.
    /// </summary>
    private static DatasetOptions Options(VortexSession session, bool indexed = false) => new DatasetOptions
    {
        Session = session,
        TableInFileBytes = indexed ? 0 : ObjectEntry.FirstReadBytes,
        Layout = new DatasetLayout
        {
            Partition = LayoutValue.Column(nameof(Line.Day)),
            SortKey = [LayoutValue.Column(nameof(Line.Service)), LayoutValue.Column(nameof(Line.Sequence))],
            ObjectBytes = 64 << 20,
            MergeFanout = 64,
            CalmAfter = null,
        },
        ContentsObjectBytes = 0,
    };

    private static async Task AppendAsync(VortexDataset dataset, List<Line> all, Line[] rows)
    {
        all.AddRange(rows);
        await using ObjectDraft draft = dataset.StartObject();
        await draft.Writer.WriteAsync<Line>(rows, Ct);
        await dataset.AppendAsync(draft, Ct);
    }

    [VortexRecord]
    public partial record struct Line(int Day, string Service, long Sequence, string Message);
}
