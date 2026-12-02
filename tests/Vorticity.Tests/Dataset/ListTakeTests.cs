// A take of a few rows of a list column decodes the elements those rows name, whatever the encoding of the list: a list
// written in order (vortex.list) or one a consolidation laid in the key's order over elements in another
// (vortex.listview), its elements in zstd frames and its offsets in pco, which takes a few rows only when they lie pages
// apart. The batch's list holds the rows' elements alone, where it shared the chunk's, every frame of it inflated.
//
// THE ORACLE IS THE ROWS WRITTEN: the frames read back are those written, row by row.
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Arrays;
using Vorticity.Dataset;
using Xunit;

namespace Vorticity.Tests.Dataset;

public sealed partial class ListTakeTests
{
    private const int Frames = 32;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Three rows taken out of one object of 16 384 rows written in order: each batch holds their frames alone.</summary>
    [Fact]
    public async Task ATakeOfAFewRowsDecodesTheElementsTheyName()
    {
        await using MemoryObjectStore store = new MemoryObjectStore();
        (VortexDataset dataset, Dictionary<long, string[]> written) = await CreateAsync(store, consolidated: false);
        await using (dataset)
        {
            await AssertTakeAsync(dataset, written, [5, 7_000, 16_000]);
        }
    }

    /// <summary>
    /// The same out of an object a consolidation wrote in the key's order from two appends that interleave their keys, its
    /// lists' elements in the order the appends gave them.
    /// </summary>
    [Fact]
    public async Task ATakeFromAConsolidatedObjectDecodesTheElementsItsRowsName()
    {
        await using MemoryObjectStore store = new MemoryObjectStore();
        (VortexDataset dataset, Dictionary<long, string[]> written) = await CreateAsync(store, consolidated: true);
        await using (dataset)
        {
            await AssertTakeAsync(dataset, written, [5, 7_000, 16_000]);
            Random random = new Random(3);
            await AssertTakeAsync(dataset, written, [.. Enumerable.Range(0, 200).Select(_ => (long)random.Next(16_384)).Distinct().Order()]);
        }
    }

    /// <summary>
    /// Takes <paramref name="taken"/>: every batch's list holds the frames of its rows and no other, and the frames read are
    /// those written.
    /// </summary>
    private static async Task AssertTakeAsync(VortexDataset dataset, Dictionary<long, string[]> written, long[] taken)
    {
        int rows = 0;
        await foreach (RecordBatch batch in dataset.ScanBuilder().Take(taken).ExecuteAsync(Ct))
        {
            Assert.Equal(batch.RowCount * Frames, ElementsOf(batch));
            rows += batch.RowCount;
        }

        Assert.Equal(taken.Length, rows);
        List<Call> read = await dataset.Scan<Call>().Rows(taken).ToRecordsAsync(Ct).ToListAsync(Ct);
        Assert.Equal(taken.Length, read.Select(static c => c.Sequence).Distinct().Count());
        Assert.All(read, call => Assert.Equal(written[call.Sequence], call.Frames));
    }

    /// <summary>
    /// 16 384 calls of 32 frames each, under a key on the sequence, the frames pinned to zstd and the rest priced by size,
    /// numbers in pco: one append, or two that interleave their sequences, consolidated.
    /// </summary>
    private static async Task<(VortexDataset Dataset, Dictionary<long, string[]> Written)> CreateAsync(MemoryObjectStore store, bool consolidated)
    {
        VortexDataset dataset = await VortexDataset.CreateAsync(store, Call.Schema, new DatasetOptions
        {
            Layout = new DatasetLayout
            {
                Partition = LayoutValue.Column(nameof(Call.Sequence)).Bucket(1L << 20),
                SortKey = [LayoutValue.Column(nameof(Call.Sequence))],
                MergeFanout = 2,
                CalmAfter = null,
            },
            Write = new VortexWriteOptions
            {
                Compression = CompressionProfile.Smallest,
                Hints = ImmutableDictionary<string, EncodingHint>.Empty.Add(nameof(Call.Frames), EncodingHint.Zstd),
            },
        }, Ct);
        Random random = new Random(43);
        Call[] calls = [.. Enumerable.Range(0, 16_384).Select(i => new Call(
            i, [.. Enumerable.Range(0, Frames).Select(_ => $"frame-{random.Next(4_000):D4}-of-a-function")]))];
        Call[][] appends = consolidated ? [[.. calls.Where(c => c.Sequence % 2 == 0)], [.. calls.Where(c => c.Sequence % 2 == 1)]] : [calls];
        foreach (Call[] append in appends)
        {
            await using ObjectDraft draft = dataset.StartObject();
            await draft.Writer.WriteAsync<Call>(append, Ct);
            await dataset.AppendAsync(draft, Ct);
        }

        if (consolidated)
        {
            while (await dataset.CompactAsync(cancellationToken: Ct) is not null)
            {
            }

            await dataset.ConsolidateAsync(Ct);
            Assert.Single(await dataset.ListObjectsAsync(Ct).ToListAsync(Ct));
        }

        return (dataset, calls.ToDictionary(static c => c.Sequence, static c => c.Frames));
    }

    /// <summary>The elements the batch's list column holds, those its rows name or not.</summary>
    private static int ElementsOf(RecordBatch batch)
    {
        CanonicalArena arena = batch.Arena;
        int list = arena.GetNode(batch.RootIndex).GetFieldIndex(1);
        return arena.GetNode(arena.GetNode(list).ElementsIndex).Length;
    }

    [VortexRecord]
    public partial record struct Call(long Sequence, string[] Frames);
}
