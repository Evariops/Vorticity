// The questions the trees of a version answer with no object opened.
//
// WHAT IS HELD: a count with no filter, of every row or of a range of them, is the header's, with no page read; the extreme
// of a column over every row reads the pages whose bounds beat the best so far and are no value of a row, and no other, its
// answer the one its entries give, over two levels whose keys interleave, a text, a float and an integer; and an object
// whose bounds are no value of a row and lose is not opened. The entries name objects the store does not hold: opening one
// fails the test.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Dataset;
using Vorticity.Expressions;
using Vorticity.IO;
using Vorticity.Scanning;
using Xunit;

namespace Vorticity.Tests.Dataset;

public sealed partial class TreeAnswersTests
{
    private const int Objects = 6_000;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ACountOfEveryRowOrOfARangeReadsNothing()
    {
        await using MemoryObjectStore memory = new MemoryObjectStore();
        List<ColumnSummary[]> all = await MadeAsync(memory);
        await using CountingObjectStore store = new CountingObjectStore(memory);
        await using VortexDataset dataset = await VortexDataset.OpenAsync(store, null, Ct);
        long rows = all.Count * 1_000L;
        store.Reset();
        Assert.Equal(rows, await dataset.Scan<Row>().CountAsync(Ct));
        Assert.Equal(rows, await dataset.ScanBuilder().CountAsync(Ct));
        Assert.Equal(rows - 1_500, await dataset.ScanBuilder().Rows(1_500, long.MaxValue).CountAsync(Ct));
        Assert.Equal(7, await dataset.ScanBuilder().Rows(rows - 7, rows + 9).CountAsync(Ct));
        Assert.Equal(0, await dataset.ScanBuilder().Rows(rows, rows + 9).CountAsync(Ct));
        Assert.True(await dataset.ScanBuilder().Rows(rows - 1, rows + 9).AnyAsync(Ct));
        Assert.False(await dataset.ScanBuilder().Rows(rows, rows + 9).AnyAsync(Ct));
        Assert.Equal(0, store.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnExtremeReadsThePagesThatMayHoldItAlone(bool loose)
    {
        await using MemoryObjectStore memory = new MemoryObjectStore();
        List<ColumnSummary[]> all = await MadeAsync(memory, loose);
        await using CountingObjectStore store = new CountingObjectStore(memory);
        foreach ((string path, int column) in new[] { ("Amount", 0), ("Id", 1), ("Region", 2) })
        {
            foreach (bool min in new[] { false, true })
            {
                await using VortexDataset dataset = await VortexDataset.OpenAsync(store, null, Ct);
                store.Reset();
                DatasetScanCounters metrics = new DatasetScanCounters();
                DatasetScanBuilder scan = dataset.ScanBuilder().WithMetrics(metrics);
                FilterLiteral found = min ? await scan.MinAsync(path, Ct) : await scan.MaxAsync(path, Ct);

                IEnumerable<ColumnSummary> exact = all.Select(held => held[column]).Where(held => held.IsExact);
                Assert.Equal(
                    min ? Text(exact.Select(held => held.Min).Aggregate((a, b) => Vorticity.Keys.KeyCursor.Compare(a, b) <= 0 ? a : b))
                        : Text(exact.Select(held => held.Max).Aggregate((a, b) => Vorticity.Keys.KeyCursor.Compare(a, b) >= 0 ? a : b)),
                    Text(found));

                // The levels' tops, and with an object whose bounds are no value of a row, the pages down to it, three at most.
                Assert.InRange(store.Requests, 0, loose ? 8 : 2);
                (int leaves, int held, int entries) = await LoosePagesAsync(dataset, path);
                Assert.True(metrics.ObjectsConsidered <= entries, $"{metrics.ObjectsConsidered} entries read for {path}, {entries} beside loose ones");
                Assert.Equal(0, metrics.ObjectsOpened);
                Assert.True(metrics.SubtreesSkipped >= leaves - held, $"{metrics.SubtreesSkipped} pages passed over of {leaves}, {held} with a loose object");
            }
        }
    }

    /// <summary>
    /// The leaves of the trees of <paramref name="dataset"/>, those that hold an object whose bounds of <paramref name="path"/>
    /// are no value of a row, and the objects these hold in all: where the trees cut their pages is not the same twice.
    /// </summary>
    private static async Task<(int Leaves, int Held, int Entries)> LoosePagesAsync(VortexDataset dataset, string path)
    {
        (int leaves, int held, int entries) = (0, 0, 0);
        await foreach (ParsedPage page in LeavesAsync(dataset))
        {
            leaves++;
            if (Enumerable.Range(0, page.Count).Any(i => page.ObjectAt(i).Summaries.TryGet(path, out ColumnSummary column) && !column.IsExact))
            {
                held++;
                entries += page.Count;
            }
        }

        return (leaves, held, entries);
    }

    /// <summary>The leaves of the trees of <paramref name="dataset"/>, level by level.</summary>
    private static async IAsyncEnumerable<ParsedPage> LeavesAsync(VortexDataset dataset)
    {
        foreach ((int level, _) in dataset.Snapshot.Levels.Occupied())
        {
            Queue<ParsedPage> pages = new Queue<ParsedPage>([(await dataset.Snapshot.RootAsync(level, Ct))!]);
            while (pages.TryDequeue(out ParsedPage? page))
            {
                if (page.IsLeaf)
                {
                    yield return page;
                    continue;
                }

                for (int i = 0; i < page.Count; i++)
                {
                    pages.Enqueue(await page.ChildAsync(i, dataset.Snapshot.Pages, Ct));
                }
            }
        }
    }

    /// <summary>A seek by key and a scan read the same entries of the same pages: each is parsed once, whichever asked first.</summary>
    [Fact]
    public async Task ASeekAndAScanShareTheEntriesTheyParse()
    {
        await using MemoryObjectStore store = new MemoryObjectStore();
        await MadeAsync(store);
        await using VortexDataset dataset = await VortexDataset.OpenAsync(store, null, Ct);
        Dictionary<UInt128, ObjectEntry> scanned = [];
        await foreach (PositionedObject held in dataset.ScanBuilder().ObjectsAsync(Ct))
        {
            scanned.Add(held.Entry.Uid, held.Entry);
        }

        int shared = 0;
        await foreach (ParsedPage page in LeavesAsync(dataset))
        {
            for (int i = 0; i < page.Count; i++)
            {
                Assert.Same(scanned[page.ObjectAt(i).Uid], page.ObjectAt(i));
                shared++;
            }
        }

        Assert.Equal(Objects, shared);
    }

    private static string Text(FilterLiteral value) => value.Kind == FilterLiteralKind.Bytes ? Encoding.UTF8.GetString(value.BytesValue) : value.ToString()!;

    /// <summary>
    /// A dataset of entries alone, two thirds at level 1 and the rest at level 0 between their keys, each of a thousand rows and
    /// of exact bounds, but, when <paramref name="loose"/>, those of three objects, inside the others': the bounds of each.
    /// </summary>
    private static async Task<List<ColumnSummary[]>> MadeAsync(MemoryObjectStore store, bool loose = false)
    {
        await using VortexDataset dataset = await VortexDataset.CreateAsync(store, Row.Schema, null, Ct);
        Random random = new Random(5);
        List<ColumnSummary[]> all = [];
        List<DatasetOperation> operations = [];
        List<(int, ReadOnlyMemory<byte>)> lower = [];
        List<(int, ReadOnlyMemory<byte>, ObjectEntry)> upper = [];
        for (int i = 0; i < Objects; i++)
        {
            bool exact = !loose || i is not (77 or 3_001 or 5_950);
            double amount = Math.Round((random.NextDouble() * 1_000) + 10, 3);
            long id = random.NextInt64(1_000, 1L << 40);
            int region = random.Next(100, 900);
            ColumnSummary[] columns = exact
                ? [
                    new ColumnSummary("Amount", FilterLiteral.From(amount), true, FilterLiteral.From(amount * 1.5), true, true, 0, true),
                    new ColumnSummary("Id", FilterLiteral.From(id), true, FilterLiteral.From(id + 999), true, true, 0, true),
                    new ColumnSummary("Region", FilterLiteral.From($"region-{region}"), true, FilterLiteral.From($"region-{region}-z"), true, true, 0, true),
                ]
                : [
                    new ColumnSummary("Amount", FilterLiteral.From(400.0), true, FilterLiteral.From(500.0), true, false, 0, true),
                    new ColumnSummary("Id", FilterLiteral.From(1L << 30), true, FilterLiteral.From(1L << 31), true, false, 0, true),
                    new ColumnSummary("Region", FilterLiteral.From("region-400"), true, FilterLiteral.From("region-500"), true, false, 0, true),
                ];
            all.Add(columns);
            byte[] key = Encoding.UTF8.GetBytes($"k{i:D9}");
            ObjectEntry entry = new ObjectEntry(CommitKey.ForData($"{i:x8}"), (UInt128)(uint)i + 1, 1_000, 1 << 20, (UInt128)(uint)i, ObjectSummaries.From(columns));
            operations.Add(new DatasetOperation.AddObject(key, entry));
            if (i % 3 != 0)
            {
                lower.Add((0, key));
                upper.Add((1, key, entry));
            }
        }

        await dataset.CommitAsync(operations, Ct);
        await dataset.CommitAsync([new DatasetOperation.ReplaceObjects(lower, upper)], Ct);
        Assert.Equal(2, dataset.Snapshot.Levels.Occupied().Count());
        return all;
    }

    [VortexRecord]
    public partial record struct Row(double Amount, long Id, string Region);
}
