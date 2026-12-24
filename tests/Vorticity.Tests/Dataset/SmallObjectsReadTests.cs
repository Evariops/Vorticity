// The rows of many objects of a batch or less, decoded several at once on the lanes of a scan.
//
// WHAT IS HELD: the rows come in the dataset's order whatever the degree, small objects and one of several batches among
// them, whole or under a filter; a scan stopped at its first rows leaves no read behind it; and an object that cannot be
// read fails the scan at its place, once every row before it is handed over.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Dataset;
using Vorticity.Expressions;
using Vorticity.IO;
using Xunit;

namespace Vorticity.Tests.Dataset;

public sealed partial class SmallObjectsReadTests
{
    private const int Objects = 90;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(1, false)]
    [InlineData(4, false)]
    [InlineData(16, false)]
    [InlineData(1, true)]
    [InlineData(4, true)]
    [InlineData(16, true)]
    public async Task TheRowsComeInTheDatasetsOrderAtAnyDegree(int degree, bool remote)
    {
        await using MemoryObjectStore store = new MemoryObjectStore();
        List<Row> rows = await FillAsync(store);
        await using VortexSession session = VortexSession.Create(options => options.MaxDegreeOfParallelism = degree);
        await using VortexDataset dataset = await VortexDataset.OpenAsync(store, Options(session, remote), Ct);
        for (int again = 0; again < 3; again++)
        {
            Assert.Equal(rows.Select(static row => row.Id), await IdsAsync(dataset.ScanBuilder()));
            Assert.Equal(
                rows.Where(static row => row.Part < 3).Select(static row => row.Id),
                await IdsAsync(dataset.ScanBuilder().Where(Expr.Lt(Expr.Field(nameof(Row.Part)), Expr.Literal(FilterLiteral.From(3))))));
        }

        // A scan stopped inside its first objects, then one after the other to its end.
        for (int taken = 1; taken < 12; taken++)
        {
            int batches = 0;
            await foreach (RecordBatch batch in dataset.ScanBuilder().ExecuteAsync(Ct))
            {
                Assert.True(batch.RowCount > 0);
                if (++batches == taken)
                {
                    break;
                }
            }
        }

        Assert.Equal(0, session.Lanes.Held);
        Assert.Equal(rows.Select(static row => row.Id), await IdsAsync(dataset.ScanBuilder()));
    }

    /// <summary>An object gone from the store: the rows of those before it are handed over, then the scan fails, and no lane stays held.</summary>
    [Theory]
    [InlineData(1, false)]
    [InlineData(4, false)]
    [InlineData(1, true)]
    [InlineData(4, true)]
    public async Task AnObjectThatCannotBeReadFailsTheScanAtItsPlace(int degree, bool remote)
    {
        await using MemoryObjectStore store = new MemoryObjectStore();
        List<Row> rows = await FillAsync(store);
        await using VortexSession session = VortexSession.Create(options => options.MaxDegreeOfParallelism = degree);
        await using VortexDataset dataset = await VortexDataset.OpenAsync(store, Options(session, remote), Ct);
        List<PositionedObject> held = await dataset.ScanBuilder().ObjectsAsync(Ct).ToListAsync(Ct);
        PositionedObject gone = held[held.Count / 2];
        await store.DeleteAsync([gone.Entry.Key], Ct);
        List<long> read = [];
        await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            await foreach (RecordBatch batch in dataset.ScanBuilder().ExecuteAsync(Ct))
            {
                read.AddRange(Ids(batch));
            }
        });
        Assert.Equal(rows.Take((int)gone.FirstRow).Select(static row => row.Id), read);
        Assert.Equal(0, session.Lanes.Held);
    }

    /// <summary>Under the profile of a store a request takes a round trip to, a scan opens its objects ahead of their turn.</summary>
    private static DatasetOptions Options(VortexSession session, bool remote) =>
        new DatasetOptions { Session = session, CostProfile = remote ? CostProfile.Remote : CostProfile.Memory };

    private static async Task<List<long>> IdsAsync(DatasetScanBuilder scan)
    {
        List<long> ids = [];
        await foreach (RecordBatch batch in scan.ExecuteAsync(Ct))
        {
            ids.AddRange(Ids(batch));
        }

        return ids;
    }

    private static long[] Ids(RecordBatch batch) => batch.Column(0).AsPrimitive<long>().Values.ToArray();

    /// <summary>Objects of one to a hundred rows, the thirtieth of three batches: their rows in the dataset's order.</summary>
    private static async Task<List<Row>> FillAsync(MemoryObjectStore store)
    {
        await using VortexDataset dataset = await VortexDataset.CreateAsync(store, Row.Schema, new DatasetOptions
        {
            Layout = new DatasetLayout { SortKey = [LayoutValue.Column(nameof(Row.Id))] },
        }, Ct);
        Random random = new Random(12);
        List<Row> rows = [];
        for (int part = 0; part < Objects; part++)
        {
            Row[] batch = new Row[part == 30 ? 20_000 : random.Next(1, 100)];
            for (int i = 0; i < batch.Length; i++)
            {
                batch[i] = new Row(rows.Count + i, random.Next(10), $"row {random.Next(1_000)}");
            }

            await using ObjectDraft draft = dataset.StartObject();
            await draft.Writer.WriteAsync<Row>(batch, Ct);
            await dataset.AppendAsync(draft, Ct);
            rows.AddRange(batch);
        }

        return rows;
    }

    [VortexRecord]
    public partial record struct Row(long Id, int Part, string Text);
}
