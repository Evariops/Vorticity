// An object a commit of the handle replaced leaves the objects the handle keeps open as soon as no read that may ask for it
// is under way: no read of the version the commit made asks for it, and a read of an earlier one, begun before the commit,
// finds it open until it ends rather than open it again.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Dataset;
using Vorticity.IO;
using Xunit;

namespace Vorticity.Tests.Dataset;

public sealed partial class RetiredObjectsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// Eight appends read, then merged into one object: the eight the merge replaced are closed by its commit, where the
    /// cache kept them open until its capacity of thousands of objects, or until the registry's next turn, was reached.
    /// </summary>
    [Fact]
    public async Task ACommitClosesTheObjectsItReplaced()
    {
        await using MemoryObjectStore store = new MemoryObjectStore();
        await using VortexDataset dataset = await VortexDataset.CreateAsync(store, Row.Schema, Options(), Ct);
        List<Row> all = await AppendAsync(dataset, appends: 8);
        Assert.Equal(all.Count, (await dataset.Scan<Row>().ToRecordsAsync(Ct).ToListAsync(Ct)).Count);
        Assert.True(dataset.OpenObjects.Open >= 8, $"{dataset.OpenObjects.Open} objects open after a read of eight");

        CompactionResult? job = await dataset.CompactAsync(cancellationToken: Ct);
        Assert.NotNull(job);
        Assert.Equal(OperationOutcome.Applied, job.Outcome);
        Assert.True(dataset.OpenObjects.Open <= 1, $"{dataset.OpenObjects.Open} objects open after a merge of eight into one");
        Assert.Equal(all.OrderBy(r => r.Sequence), (await dataset.Scan<Row>().ToRecordsAsync(Ct).ToListAsync(Ct)).OrderBy(r => r.Sequence));
    }

    /// <summary>
    /// A read of the eight appends begun before the merge's commit, its sink claimed and nothing leased yet, takes every row
    /// after it: the objects it asks for are the ones it found open, not opened again, and they close as it ends. Counted by
    /// its leases alone, the read would hold nothing at the commit, and would open all eight again.
    /// </summary>
    [Fact]
    public async Task AReadBegunBeforeACommitFindsOpenWhatTheCommitReplaced()
    {
        await using MemoryObjectStore store = new MemoryObjectStore();
        await using VortexDataset dataset = await VortexDataset.CreateAsync(store, Row.Schema, Options(), Ct);
        List<Row> all = await AppendAsync(dataset, appends: 8);
        Assert.Equal(all.Count, (await dataset.Scan<Row>().ToRecordsAsync(Ct).ToListAsync(Ct)).Count);

        long read = 0;
        await using (Scan<Row>.AsyncEnumerator batches = dataset.Scan<Row>().GetAsyncEnumerator(Ct))
        {
            CompactionResult? job = await dataset.CompactAsync(cancellationToken: Ct);
            Assert.Equal(OperationOutcome.Applied, job?.Outcome);
            long opened = dataset.OpenObjects.Opened;
            while (await batches.MoveNextAsync())
            {
                read += batches.Current.RowCount;
            }

            Assert.True(dataset.OpenObjects.Opened == opened, $"{dataset.OpenObjects.Opened - opened} objects opened again by the read begun before the commit");
        }

        Assert.Equal(all.Count, read);
        Assert.True(dataset.OpenObjects.Open <= 1, $"{dataset.OpenObjects.Open} objects open once the read ended");
    }

    /// <summary>
    /// A read begun before a merge and never ended, its enumerator taken a batch from and left undisposed, keeps the objects
    /// the merge replaced for as long as it lasts, the reads after it ending all the same: the handle counts what it keeps,
    /// and lets go of it once the enumerator is disposed at last.
    /// </summary>
    [Fact]
    public async Task AnEnumeratorNotDisposedKeepsWhatTheCommitsAfterItRetired()
    {
        await using MemoryObjectStore store = new MemoryObjectStore();
        await using VortexDataset dataset = await VortexDataset.CreateAsync(store, Row.Schema, Options(), Ct);
        List<Row> all = await AppendAsync(dataset, appends: 8);
        Assert.Equal(all.Count, (await dataset.Scan<Row>().ToRecordsAsync(Ct).ToListAsync(Ct)).Count);

        Scan<Row>.AsyncEnumerator left = dataset.Scan<Row>().GetAsyncEnumerator(Ct);
        try
        {
            Assert.True(await left.MoveNextAsync());
            CompactionResult? job = await dataset.CompactAsync(cancellationToken: Ct);
            Assert.Equal(OperationOutcome.Applied, job?.Outcome);
            Assert.Equal(all.Count, (await dataset.Scan<Row>().ToRecordsAsync(Ct).ToListAsync(Ct)).Count);
            Assert.True(dataset.RetiredHeld > 0, $"{dataset.RetiredHeld} objects kept for the read left under way");
        }
        finally
        {
            await left.DisposeAsync();
        }

        Assert.Equal(0, dataset.RetiredHeld);
        Assert.True(dataset.OpenObjects.Open <= 1, $"{dataset.OpenObjects.Open} objects open once the read ended");
    }

    /// <summary>
    /// Deletes one after another in one object write its deletion vector and its counts of deleted rows anew each time,
    /// out of its entry, and the handle keeps each as it writes them: those a later delete replaced leave its pages, where
    /// they stayed until the registry's next turn, two pages a delete.
    /// </summary>
    [Fact]
    public async Task DeletesLeaveTheVectorsTheyReplaced()
    {
        await using MemoryObjectStore store = new MemoryObjectStore();
        await using VortexDataset dataset = await VortexDataset.CreateAsync(store, Row.Schema, Marking(), Ct);
        List<Row> all = await AppendAsync(dataset, appends: 1);
        const int Deletes = 20;
        for (int i = 0; i < Deletes; i++)
        {
            long sequence = i;
            RowChangeResult deleted = await dataset.DeleteAsync<Row>(r => r.Sequence == sequence, Ct);
            Assert.Equal(1, deleted.Rows);
        }

        Assert.True(dataset.KeptPages <= 4, $"{dataset.KeptPages} pages kept after {Deletes} deletes in one object");
        Assert.Equal(all.Count - Deletes, (await dataset.Scan<Row>().ToRecordsAsync(Ct).ToListAsync(Ct)).Count);
    }

    /// <summary>
    /// A read of the object begun before a delete keeps the vector it may ask for until it ends: the delete's commit does
    /// not let go of it under the read, which would ask the store for it again.
    /// </summary>
    [Fact]
    public async Task AReadBegunBeforeADeleteKeepsTheVectorItMayAskFor()
    {
        await using MemoryObjectStore store = new MemoryObjectStore();
        await using VortexDataset dataset = await VortexDataset.CreateAsync(store, Row.Schema, Marking(), Ct);
        List<Row> all = await AppendAsync(dataset, appends: 1);
        _ = await dataset.DeleteAsync<Row>(r => r.Sequence == 0, Ct);
        int kept = dataset.KeptPages;
        await using (Scan<Row>.AsyncEnumerator batches = dataset.Scan<Row>().GetAsyncEnumerator(Ct))
        {
            _ = await dataset.DeleteAsync<Row>(r => r.Sequence == 1, Ct);
            Assert.True(dataset.KeptPages > kept, $"{dataset.KeptPages} pages kept under a read begun before the delete, {kept} before it");
            long read = 0;
            while (await batches.MoveNextAsync())
            {
                read += batches.Current.RowCount;
            }

            Assert.Equal(all.Count - 1, read);
        }

        Assert.True(dataset.KeptPages <= kept, $"{dataset.KeptPages} pages kept once the read ended, {kept} before the delete");
    }

    /// <summary>
    /// <see cref="Options"/> under which a delete marks its rows in the object's entry, whatever the object's size and
    /// however many of its rows are marked, its vector written out of the entry: what a large object's deletes do.
    /// </summary>
    private static DatasetOptions Marking() => Options() with { MarkedObjectBytes = 0, MarkedShare = 1, InlineVectorBytes = 1 };

    private static DatasetOptions Options() => new DatasetOptions
    {
        Layout = new DatasetLayout
        {
            Partition = LayoutValue.Column(nameof(Row.Day)),
            SortKey = [LayoutValue.Column(nameof(Row.Service)), LayoutValue.Column(nameof(Row.Sequence))],
            MergeFanout = 8,
            CalmAfter = null,
        },
        ContentsObjectBytes = 0,
    };

    private static async Task<List<Row>> AppendAsync(VortexDataset dataset, int appends)
    {
        List<Row> all = [];
        for (int a = 0; a < appends; a++)
        {
            Row[] rows = [.. Enumerable.Range(0, 64).Select(i => new Row(0, $"svc-{i % 5}", all.Count + i))];
            all.AddRange(rows);
            await using ObjectDraft draft = dataset.StartObject();
            await draft.Writer.WriteAsync<Row>(rows, Ct);
            await dataset.AppendAsync(draft, Ct);
        }

        return all;
    }

    [VortexRecord]
    public partial record struct Row(int Day, string Service, long Sequence);
}
