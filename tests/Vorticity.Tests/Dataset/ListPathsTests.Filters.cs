// The questions next to those the paths were made for: a filter that fixes a column besides the emitter's, an integer
// literal past its column's type, a measure past the signed range, rows whose lists differ in length. Each answers as the
// rows do, or reads them; none fails a write.
//
// THE ORACLE IS LINQ OVER THE ROWS WRITTEN, and the same question with the synopses off, which reads every row.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Vorticity.Dataset;
using Vorticity.Expressions;
using Vorticity.IO;
using Xunit;

namespace Vorticity.Tests.Dataset;

public sealed partial class ListPathsTests
{
    /// <summary>
    /// An equality on a column that does not name the emitter, the measure itself, is a conjunct the object's summaries must
    /// prove, as any other: a tree holds every row of its emitter, and answers only when the rest keeps them all. The answer
    /// is the rows', not the emitter's whole tree.
    /// </summary>
    [Theory]
    [InlineData(7L)]
    [InlineData(123L)]
    [InlineData(499L)]
    public async Task AnEqualityOnAColumnOtherThanTheEmittersIsNotDropped(long value)
    {
        await using MemoryObjectStore store = new MemoryObjectStore();
        (VortexDataset dataset, Sample[] rows) = await CreateAsync(store);
        await using (dataset)
        {
            Dictionary<string, (long Rows, long Total, long Self)> expected =
                Oracle(rows.Where(r => r.Service == "checkout" && r.Type == "cpu" && r.Value == value && r.At is >= 1_000 and < 3_000));
            foreach (bool synopses in (bool[])[true, false])
            {
                List<Frame> frames = await FramesAsync(
                    dataset, synopses, r => (r.Service == "checkout") & (r.Type == "cpu") & (r.Value == value) & (r.At >= 1_000L) & (r.At < 3_000L));
                AssertFrames(expected, frames, $"Value == {value}, synopses {synopses}");
            }
        }
    }

    /// <summary>
    /// Filters drawn at random over a dataset of objects and rollups, each the emitter fixed and some of the conjuncts beside
    /// it, the window, ranges and equalities of the measure, the emitter's columns fixed twice: the trees answer as the
    /// rows do, every filter.
    /// </summary>
    [Fact]
    public async Task AFilterDrawnAtRandomAnswersAsTheRowsDo()
    {
        await using MemoryObjectStore store = new MemoryObjectStore();
        (VortexDataset dataset, Sample[] rows) = await CreateAsync(store, slices: 8, rollupFanout: 2);
        await using (dataset)
        {
            Assert.True(await dataset.RollUpAsync(Ct) > 0, "No rollup was written.");
            string[] services = ["checkout", "search", "billing"];
            string[] types = ["cpu", "alloc"];
            Random random = new Random(61);
            int answeredByTrees = 0;
            for (int draw = 0; draw < 40; draw++)
            {
                string service = services[random.Next(services.Length)];
                string type = types[random.Next(types.Length)];
                List<(Func<Probe<Sample>, Predicate> Asked, Func<Sample, bool> Kept, string Text)> conjuncts =
                [
                    (r => r.Service == service, r => r.Service == service, $"Service == {service}"),
                    (r => r.Type == type, r => r.Type == type, $"Type == {type}"),
                ];

                long from = random.Next(9) * 1_000L;
                long to = from + ((1 + random.Next(8)) * 1_000L);
                conjuncts.Add((r => (r.At >= from) & (r.At < to), r => r.At >= from && r.At < to, $"At in [{from}, {to})"));
                switch (random.Next(6))
                {
                    case 0:
                        long value = 1 + random.Next(500);
                        conjuncts.Add((r => r.Value == value, r => r.Value == value, $"Value == {value}"));
                        break;
                    case 1:
                        long least = 1 + random.Next(500);
                        conjuncts.Add((r => r.Value >= least, r => r.Value >= least, $"Value >= {least}"));
                        break;
                    case 2:
                        string again = services[random.Next(services.Length)];
                        conjuncts.Add((r => r.Service == again, r => r.Service == again, $"Service == {again}"));
                        break;
                    case 3:
                        long at = from + random.Next((int)(to - from));
                        conjuncts.Add((r => r.At == at, r => r.At == at, $"At == {at}"));
                        break;
                    case 4:
                        // Every value the measure holds: the summaries prove it, and the trees answer.
                        conjuncts.Add((r => r.Value >= 1L, r => r.Value >= 1, "Value >= 1"));
                        break;
                    default:
                        break;
                }

                Predicate Asked(Probe<Sample> r)
                {
                    Predicate all = conjuncts[0].Asked(r);
                    for (int i = 1; i < conjuncts.Count; i++)
                    {
                        all &= conjuncts[i].Asked(r);
                    }

                    return all;
                }

                string text = string.Join(" && ", conjuncts.Select(static c => c.Text));
                Dictionary<string, (long Rows, long Total, long Self)> expected = Oracle(rows.Where(r => conjuncts.All(c => c.Kept(r))));
                Vorticity.Aggregation trees = Flame(dataset, synopses: true, Asked);
                List<Frame> answered = await trees.As<Frame>().ToRecordsAsync(Ct).ToListAsync(Ct);
                AssertFrames(expected, answered, $"{text}, synopses on");
                AssertFrames(expected, await FramesAsync(dataset, synopses: false, Asked), $"{text}, synopses off");
                answeredByTrees += trees.Metrics.BlocksDecoded == 0 ? 1 : 0;
            }

            // Some filters at least are answered by the trees alone, or the draw tests the rows against themselves.
            Assert.True(answeredByTrees > 0, "No filter was answered by the trees alone.");
        }
    }

    /// <summary>
    /// An integer literal past its column's type names no emitter: cut to the column's width, 300 would name the byte 44's,
    /// and -212 too. An object that keeps no summary of the column, which nothing prunes, answers with nothing, as its rows do.
    /// </summary>
    [Fact]
    public async Task AnIntegerPastItsColumnsTypeNamesNoEmitter()
    {
        await using MemoryObjectStore store = new MemoryObjectStore();
        await using VortexDataset dataset = await VortexDataset.CreateAsync(store, Hosted.Schema, new DatasetOptions
        {
            Layout = new DatasetLayout
            {
                Partition = LayoutValue.Column(nameof(Hosted.At)).Bucket(1_000),
                SortKey = [LayoutValue.Column(nameof(Hosted.At))],
                MergeFanout = 2,
                CalmAfter = null,
            },
            ListPaths = [new ListPaths([nameof(Hosted.Stack)], ListEnd.Last, [nameof(Hosted.Host)]) { Measures = [nameof(Hosted.Value)] }],
            SummaryColumns = [nameof(Hosted.At)],
            ContentsObjectBytes = 0,
            SheetObjectBytes = 0,
            TableInFileBytes = 0,
        }, Ct);
        Random random = new Random(5);
        string[][] stacks = [["main"], ["main", "run"], ["main", "run", "read"], ["main", "write"]];
        List<Hosted> rows = [];
        for (int slice = 0; slice < 2; slice++)
        {
            Hosted[] append = new Hosted[1_000];
            for (int i = 0; i < append.Length; i++)
            {
                append[i] = new Hosted(random.Next(2) == 0 ? (byte)7 : (byte)44, (slice * 1_000) + random.Next(1_000), stacks[random.Next(stacks.Length)], 1 + random.Next(100));
            }

            foreach (Hosted[] half in (Hosted[][])[append[..500], append[500..]])
            {
                await using ObjectDraft draft = dataset.StartObject();
                await draft.Writer.WriteAsync<Hosted>(half, Ct);
                await dataset.AppendAsync(draft, Ct);
            }

            rows.AddRange(append);
        }

        while (await dataset.CompactAsync(cancellationToken: Ct) is not null)
        {
        }

        await dataset.ConsolidateAsync(Ct);
        foreach (FilterLiteral host in (FilterLiteral[])[FilterLiteral.From(300L), FilterLiteral.From(-212L), FilterLiteral.From(44UL + 256UL), FilterLiteral.From(44L)])
        {
            Predicate Asked(Probe<Hosted> r) => new Predicate(Expr.Eq(Expr.Field(nameof(Hosted.Host)), Expr.Literal(host))) & (r.At >= 0L) & (r.At < 2_000L);
            long wanted = host.Kind == FilterLiteralKind.Signed ? host.SignedValue : (long)host.UnsignedValue;
            Dictionary<string, (long Rows, long Total, long Self)> expected = [];
            foreach (Hosted row in rows.Where(r => r.Host == wanted))
            {
                for (int length = 0; length <= row.Stack.Length; length++)
                {
                    string name = Name(row.Stack[(row.Stack.Length - length)..]);
                    (long Rows, long Total, long Self) known = expected.GetValueOrDefault(name);
                    expected[name] = (known.Rows + 1, known.Total + row.Value, known.Self + (length == row.Stack.Length ? row.Value : 0));
                }
            }

            foreach (bool synopses in (bool[])[true, false])
            {
                List<Frame> frames = await dataset.Scan<Hosted>().With(new ScanOptions { UseSynopses = synopses }).Where(Asked)
                    .GroupByPrefixes(r => r.Stack, ListEnd.Last)
                    .Select(g => (g.Key, g.Count(), g.Sum(r => r.Value), g.Ending.Sum(r => r.Value)))
                    .As<Frame>().ToRecordsAsync(Ct).ToListAsync(Ct);
                AssertFrames(expected, frames, $"Host == {host}, synopses {synopses}");
            }
        }
    }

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

    /// <summary>Two declarations of the same columns are equal, whatever lists hold the names; one that differs in any part is not.</summary>
    [Fact]
    public void TwoDeclarationsOfTheSameColumnsAreEqual()
    {
        ListPaths declared = new ListPaths(["Stack"], ListEnd.Last, ["Service", "Type"]) { Measures = ["Value"], MostNodes = 100 };
        ListPaths same = new ListPaths(new List<string> { "Stack" }, ListEnd.Last, new[] { "Service", "Type" }) { Measures = new List<string> { "Value" }, MostNodes = 100 };
        Assert.Equal(declared, same);
        Assert.Equal(declared.GetHashCode(), same.GetHashCode());
        Assert.NotEqual(declared, same with { MostNodes = 101 });
        Assert.NotEqual(declared, same with { Measures = [] });
        Assert.NotEqual(declared, new ListPaths(["Stack"], ListEnd.First, ["Service", "Type"]) { Measures = ["Value"], MostNodes = 100 });
        Assert.NotEqual(declared, new ListPaths(["Stack"], ListEnd.Last, ["Type", "Service"]) { Measures = ["Value"], MostNodes = 100 });
    }

    private static Vorticity.Aggregation Flame(VortexDataset dataset, bool synopses, Func<Probe<Sample>, Predicate> filter) =>
        dataset.Scan<Sample>().With(new ScanOptions { UseSynopses = synopses }).Where(filter)
            .GroupByPrefixes(r => r.Stack, ListEnd.Last)
            .Select(g => (g.Key, g.Count(), g.Sum(r => r.Value), g.Ending.Sum(r => r.Value)));

    private static Task<List<Frame>> FramesAsync(VortexDataset dataset, bool synopses, Func<Probe<Sample>, Predicate> filter) =>
        Flame(dataset, synopses, filter).As<Frame>().ToRecordsAsync(Ct).ToListAsync(Ct).AsTask();

    private static void AssertFrames(Dictionary<string, (long Rows, long Total, long Self)> expected, List<Frame> frames, string question)
    {
        // No row kept: the root alone, of no row, or nothing at all.
        if (expected.Count == 0)
        {
            Assert.All(frames, frame => Assert.Equal((0L, 0L, 0L), (frame.Rows, frame.Total, frame.Self)));
            return;
        }

        Assert.True(expected.Count == frames.Count, $"{question}: {frames.Count} paths, the rows {expected.Count}.");
        foreach (Frame frame in frames)
        {
            Assert.True(expected.TryGetValue(Name(frame.Path), out (long Rows, long Total, long Self) known), $"{question}: no path [{Name(frame.Path)}] was written.");
            Assert.True(known == (frame.Rows, frame.Total, frame.Self), $"{question}: [{Name(frame.Path)}] is {(frame.Rows, frame.Total, frame.Self)}, the rows {known}.");
        }
    }

    [VortexRecord]
    public partial record struct Hosted(byte Host, long At, string[] Stack, long Value);

    [VortexRecord]
    public partial record struct Wide(string Service, long At, string[] Stack, ulong Value);

    [VortexRecord]
    public partial record struct WideFrame(ReadOnlyMemory<string> Path, long Rows, ulong Total, ulong Self);

    [VortexRecord]
    public partial record struct Paired(string Service, long At, string[] Stack, long[] Lines);
}
