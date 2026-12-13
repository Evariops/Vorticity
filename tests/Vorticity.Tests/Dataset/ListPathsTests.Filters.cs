// The questions next to those the paths were made for: a measure past the signed range, rows whose lists differ in length.
// Each answers as the rows do, or reads them; none fails a write.
//
// THE ORACLE IS LINQ OVER THE ROWS WRITTEN, and the same question with the synopses off, which reads every row.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Vorticity.Dataset;
using Vorticity.IO;
using Xunit;

namespace Vorticity.Tests.Dataset;

public sealed partial class ListPathsTests
{
    /// <summary>
    /// An unsigned measure past the signed range, summed by the trees: the compaction that writes them succeeds, and the
    /// sums are the rows', exactly, by the trees and by the rows.
    /// </summary>
    [Fact]
    public async Task AnUnsignedMeasurePastTheSignedRangeIsSummedExactly()
    {
        await using MemoryObjectStore store = new MemoryObjectStore();
        await using VortexDataset dataset = await VortexDataset.CreateAsync(store, Wide.Schema, new DatasetOptions
        {
            Layout = new DatasetLayout
            {
                Partition = LayoutValue.Column(nameof(Wide.At)).Bucket(1_000),
                SortKey = [LayoutValue.Column(nameof(Wide.Service)), LayoutValue.Column(nameof(Wide.At))],
                MergeFanout = 2,
                CalmAfter = null,
            },
            ListPaths = [new ListPaths([nameof(Wide.Stack)], ListEnd.Last, [nameof(Wide.Service)]) { Measures = [nameof(Wide.Value)] }],
            ContentsObjectBytes = 0,
            SheetObjectBytes = 0,
            TableInFileBytes = 0,
        }, Ct);
        string[][] stacks = [["main"], ["main", "run"], ["main", "run", "read"]];
        Wide[] rows = new Wide[200];
        for (int i = 0; i < rows.Length; i++)
        {
            rows[i] = new Wide(i % 2 == 0 ? "api" : "db", i * 3, stacks[i % stacks.Length], i == 40 ? (1UL << 63) + 5 : (ulong)(i + 1));
        }

        foreach (Wide[] half in (Wide[][])[rows[..100], rows[100..]])
        {
            await using ObjectDraft draft = dataset.StartObject();
            await draft.Writer.WriteAsync<Wide>(half, Ct);
            await dataset.AppendAsync(draft, Ct);
        }

        while (await dataset.CompactAsync(cancellationToken: Ct) is not null)
        {
        }

        Dictionary<string, (long Rows, ulong Total, ulong Self)> expected = [];
        foreach (Wide row in rows.Where(static r => r.Service == "api"))
        {
            for (int length = 0; length <= row.Stack.Length; length++)
            {
                string name = Name(row.Stack[(row.Stack.Length - length)..]);
                (long Rows, ulong Total, ulong Self) known = expected.GetValueOrDefault(name);
                expected[name] = (known.Rows + 1, known.Total + row.Value, known.Self + (length == row.Stack.Length ? row.Value : 0));
            }
        }

        Assert.True(expected[string.Empty].Total > long.MaxValue, "The rows hold no sum past the signed range.");
        foreach (bool synopses in (bool[])[true, false])
        {
            Vorticity.Aggregation flame = dataset.Scan<Wide>().With(new ScanOptions { UseSynopses = synopses })
                .Where(r => (r.Service == "api") & (r.At >= 0L) & (r.At < 1_000L))
                .GroupByPrefixes(r => r.Stack, ListEnd.Last)
                .Select(g => (g.Key, g.Count(), g.Sum(r => r.Value), g.Ending.Sum(r => r.Value)));
            List<WideFrame> frames = await flame.As<WideFrame>().ToRecordsAsync(Ct).ToListAsync(Ct);
            Assert.Equal(expected.Count, frames.Count);
            foreach (WideFrame frame in frames)
            {
                Assert.Equal(expected[Name(frame.Path)], (frame.Rows, frame.Total, frame.Self));
            }

            Assert.True(!synopses || flame.Metrics.BlocksDecoded == 0, $"The trees answered with {flame.Metrics.BlocksDecoded} blocks decoded.");
        }
    }

    /// <summary>
    /// A row whose lists walked together differ in length gives its object's paths up: the compaction that writes it
    /// succeeds, the object keeps no paths, and the others keep theirs.
    /// </summary>
    [Fact]
    public async Task ARowWhoseListsDifferInLengthGivesItsObjectsPathsUp()
    {
        await using MemoryObjectStore store = new MemoryObjectStore();
        await using VortexDataset dataset = await VortexDataset.CreateAsync(store, Paired.Schema, new DatasetOptions
        {
            Layout = new DatasetLayout
            {
                Partition = LayoutValue.Column(nameof(Paired.At)).Bucket(1_000),
                SortKey = [LayoutValue.Column(nameof(Paired.Service)), LayoutValue.Column(nameof(Paired.At))],
                MergeFanout = 2,
                CalmAfter = null,
            },
            ListPaths = [new ListPaths([nameof(Paired.Stack), nameof(Paired.Lines)], ListEnd.Last, [nameof(Paired.Service)])],
            ContentsObjectBytes = 0,
            SheetObjectBytes = 0,
            TableInFileBytes = 0,
        }, Ct);
        int written = 0;
        for (int slice = 0; slice < 2; slice++)
        {
            for (int half = 0; half < 2; half++)
            {
                Paired[] rows = new Paired[100];
                for (int i = 0; i < rows.Length; i++)
                {
                    // In the first slice, one row's lines are one short of its stack.
                    bool unequal = slice == 0 && half == 1 && i == 50;
                    rows[i] = new Paired("api", (slice * 1_000) + (half * 100) + i, ["main", "run"], unequal ? [10L] : [10L, 20L]);
                }

                await using ObjectDraft draft = dataset.StartObject();
                await draft.Writer.WriteAsync<Paired>(rows, Ct);
                await dataset.AppendAsync(draft, Ct);
                written += rows.Length;
            }
        }

        while (await dataset.CompactAsync(cancellationToken: Ct) is not null)
        {
        }

        int stack = dataset.Snapshot.Schema.DType.IndexOfField(nameof(Paired.Stack));
        List<bool> kept = [];
        await foreach (PositionedObject held in dataset.ScanBuilder().ObjectsAsync(Ct))
        {
            if (held.Entry.Contents is { DirectoryRegion: not null })
            {
                kept.Add(await dataset.ReadPathCountsAsync(held.Entry, stack, Ct) is not null);
            }
        }

        Assert.Equal([false, true], kept);
        Assert.Equal(written, await dataset.Scan<Paired>().CountAsync(Ct));
    }

    [VortexRecord]
    public partial record struct Wide(string Service, long At, string[] Stack, ulong Value);

    [VortexRecord]
    public partial record struct WideFrame(ReadOnlyMemory<string> Path, long Rows, ulong Total, ulong Self);

    [VortexRecord]
    public partial record struct Paired(string Service, long At, string[] Stack, long[] Lines);
}
