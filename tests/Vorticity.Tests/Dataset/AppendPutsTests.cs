// An append of rows of many partitions: an object each, put side by side, and named in the order the partitions came.
//
// THE ORACLE IS THE STORE AND THE ROWS: a store that lets no put of a data object through before another is asked with it, and
// every row read back at its place.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Dataset;
using Xunit;

namespace Vorticity.Tests.Dataset;

public sealed partial class AppendPutsTests
{
    private const int Days = 40;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// Forty partitions in one append, more than are put at once: two puts at least are in flight together, and each partition's
    /// rows are placed after those of the partition before, as they were when one was put after the other.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ThePartitionsOfAnAppendArePutSideBySide(bool keyed)
    {
        await using MemoryObjectStore memory = new MemoryObjectStore();
        PutsInPairs store = new PutsInPairs(memory);
        await using VortexDataset dataset = await CreateAsync(store, keyed);
        Row[] rows = Rows();

        store.Holding = true;
        await AppendAsync(dataset, rows);
        store.Holding = false;

        Assert.Equal(0, store.InFlight);
        Assert.Equal(Days, dataset.ObjectCount);
        List<Row> read = await dataset.Scan<Row>().ToRecordsAsync(Ct).ToListAsync(Ct);
        Assert.Equal(keyed ? rows.OrderBy(r => r.Day).ThenBy(r => r.Sequence) : rows.OrderBy(r => r.Day), keyed ? read.OrderBy(r => r.Day).ThenBy(r => r.Sequence) : read);
        Assert.True((await dataset.VerifyAsync(cancellationToken: Ct)).Holds);

        // The rows of the next append lie past these, whatever order their puts ended in.
        await AppendAsync(dataset, rows);
        Assert.Equal(2 * rows.Length, await dataset.Scan<Row>().CountAsync(Ct));
        Assert.True((await dataset.VerifyAsync(cancellationToken: Ct)).Holds);
    }

    /// <summary>A put refused fails the append once the others have ended: nothing is committed, and the rows are appended again.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(17)]
    [InlineData(Days)]
    public async Task APutRefusedCommitsNothing(int refused)
    {
        await using MemoryObjectStore memory = new MemoryObjectStore();
        PutsInPairs store = new PutsInPairs(memory);
        await using VortexDataset dataset = await CreateAsync(store, keyed: true);
        ulong before = dataset.Version;
        store.Fails = refused;
        await Assert.ThrowsAsync<TimeoutException>(() => AppendAsync(dataset, Rows()));

        Assert.Equal(0, store.InFlight);
        Assert.Equal(before, dataset.Version);
        Assert.Equal(0, await dataset.Scan<Row>().CountAsync(Ct));
        await AppendAsync(dataset, Rows());
        Assert.Equal(Rows().Length, await dataset.Scan<Row>().CountAsync(Ct));
    }

    private static Row[] Rows() => [.. Enumerable.Range(0, Days * 25).Select(i => new Row((i * 7) % Days, i))];

    private static async Task AppendAsync(VortexDataset dataset, Row[] rows)
    {
        await using ObjectDraft draft = dataset.StartObject();
        await draft.Writer.WriteAsync<Row>(rows, Ct);
        await dataset.AppendAsync(draft, Ct);
    }

    private static ValueTask<VortexDataset> CreateAsync(PutsInPairs store, bool keyed) => VortexDataset.CreateAsync(store, Row.Schema, new DatasetOptions
    {
        Layout = new DatasetLayout
        {
            Partition = LayoutValue.Column(nameof(Row.Day)),
            SortKey = keyed ? [LayoutValue.Column(nameof(Row.Sequence))] : [],
        },
    }, Ct);

    [VortexRecord]
    public partial record struct Row(int Day, long Sequence);
}
