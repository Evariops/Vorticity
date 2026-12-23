// The batches of a key-ordered read across objects whose keys interleave: the merge's short runs gathered into batches of many
// rows, its long ones handed out where they lie.
//
// THE ORACLE IS LINQ over the rows written: every column of every row, in the key's order. A batch read upward says where its
// first row is in the dataset, which the rows as an unordered read gives them check.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Dataset;
using Xunit;

namespace Vorticity.Tests.Dataset;

public sealed partial class MergedBatchesTests
{
    private const int Objects = 5;
    private const int PerObject = 6_000;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// Five objects whose keys interleave a row or two at a time, their rows of every kind of column, some deleted or none:
    /// upward and downward, the read gives the rows in order, in batches of many rows, those given while the objects open, one
    /// after the other, of a few hundred at most.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ShortRunsAreGatheredIntoLongBatches(bool descending, bool deletes)
    {
        await using MemoryObjectStore store = new MemoryObjectStore();
        (VortexDataset dataset, List<Row> rows) = await CreateAsync(store, _ => 1, sameTags: false);
        await using (dataset)
        {
            if (deletes)
            {
                await dataset.DeleteAsync<Row>(r => r.Id < 700, Ct);
                rows.RemoveAll(static row => row.Id < 700);
            }

            rows.Sort((left, right) => descending ? right.Key.CompareTo(left.Key) : left.Key.CompareTo(right.Key));
            (List<string> read, List<int> batches) = await ReadAsync(dataset, descending);
            Assert.Equal(rows.Select(static row => Text(row)), read);
            Assert.All(batches.Index().Take(5), static batch => Assert.InRange(batch.Item, 1, MergedBatches.FirstRows << batch.Index));
            Assert.True(batches.Count * 100 < rows.Count, $"{batches.Count} batches of {rows.Count} rows");
            Assert.All(batches, static count => Assert.InRange(count, 1, MergedBatches.MostRows));
        }
    }

    /// <summary>Runs of a thousand rows are handed out where they lie, and those of a row between them gathered: every row in order.</summary>
    [Fact]
    public async Task LongRunsAndShortOnesKeepTheirOrder()
    {
        // Keys that interleave a row at a time, then a thousand rows at a time, and so on.
        await using MemoryObjectStore store = new MemoryObjectStore();
        (VortexDataset dataset, List<Row> rows) = await CreateAsync(store, static at => at / 2_000 % 2 == 0 ? 1 : 1_000, sameTags: false);
        await using (dataset)
        {
            rows.Sort(static (left, right) => left.Key.CompareTo(right.Key));
            (List<string> read, List<int> batches) = await ReadAsync(dataset, descending: false);
            Assert.Equal(rows.Select(static row => Text(row)), read);
            Assert.Contains(batches, static count => count == 1_000);
        }
    }

    /// <summary>
    /// A list every row holds the same, which the rows of a batch share the elements of, is not gathered: the runs are handed
    /// out one after the other, every row in order.
    /// </summary>
    [Fact]
    public async Task RowsThatShareAListAreHandedOutRunByRun()
    {
        await using MemoryObjectStore store = new MemoryObjectStore();
        (VortexDataset dataset, List<Row> rows) = await CreateAsync(store, _ => 1, sameTags: true);
        await using (dataset)
        {
            rows.Sort(static (left, right) => left.Key.CompareTo(right.Key));
            (List<string> read, _) = await ReadAsync(dataset, descending: false);
            Assert.Equal(rows.Select(static row => Text(row)), read);
        }
    }

    /// <summary>A read of a batch size asked for gives batches of no more rows than that.</summary>
    [Fact]
    public async Task ABatchHoldsNoMoreRowsThanAskedFor()
    {
        await using MemoryObjectStore store = new MemoryObjectStore();
        (VortexDataset dataset, List<Row> rows) = await CreateAsync(store, _ => 1, sameTags: false);
        await using (dataset)
        {
            long before = long.MinValue;
            int read = 0;
            await foreach (Columns<Row> batch in dataset.Scan<Row>().OrderBy(static r => r.Key).With(ScanOptions.Default with { BatchRows = 100 }).WithCancellation(Ct))
            {
                Assert.InRange(batch.RowCount, 1, 100);
                foreach (long key in batch.Key.ToArray())
                {
                    Assert.True(key > before);
                    before = key;
                    read++;
                }
            }

            Assert.Equal(rows.Count, read);
        }
    }

    /// <summary>
    /// The objects' rows, the keys dealt to the objects in turn, <paramref name="stretch"/> of a row's place in its object rows
    /// at a time: the objects hold them in any order.
    /// </summary>
    private static async Task<(VortexDataset Dataset, List<Row> Rows)> CreateAsync(MemoryObjectStore store, Func<int, int> stretch, bool sameTags)
    {
        VortexDataset dataset = await VortexDataset.CreateAsync(
            store, Row.Schema, new DatasetOptions { Layout = new DatasetLayout { SortKey = [LayoutValue.Column(nameof(Row.Key))] } }, Ct);
        Random random = new Random(17);
        string[] cities = ["Lyon", "Nice", "a city of a name longer than a view holds", "another whose name lies in the heap too"];
        string[] same = ["one", "two"];
        List<Row>[] held = [.. Enumerable.Range(0, Objects).Select(static _ => new List<Row>())];
        long key = 0;
        for (int at = 0; at < PerObject;)
        {
            int count = Math.Min(stretch(at), PerObject - at);
            for (int o = 0; o < Objects; o++)
            {
                for (int i = 0; i < count; i++, key++)
                {
                    held[o].Add(new Row(
                        key,
                        key * 7_919 % (Objects * PerObject),
                        random.Next(5) == 0 ? null : cities[random.Next(cities.Length)],
                        sameTags ? same : [.. Enumerable.Range(0, random.Next(4)).Select(_ => $"tag-{random.Next(50)}")],
                        random.Next(-10_000, 10_000) / 100m,
                        random.Next(3) == 0 ? null : random.NextDouble()));
                }
            }

            at += count;
        }

        foreach (List<Row> rows in held)
        {
            Row[] shuffled = [.. rows];
            random.Shuffle(shuffled);
            await using ObjectDraft draft = dataset.StartObject();
            await draft.Writer.WriteAsync<Row>(shuffled, Ct);
            await dataset.AppendAsync(draft, Ct);
        }

        return (dataset, [.. held.SelectMany(static rows => rows)]);
    }

    /// <summary>Every row in the key's order, as a text, and the batches' rows; each batch's first row checked against the place it says.</summary>
    private static async Task<(List<string> Rows, List<int> Batches)> ReadAsync(VortexDataset dataset, bool descending)
    {
        List<long> places = [];
        await foreach (Columns<Row> batch in dataset.Scan<Row>().WithCancellation(Ct))
        {
            Assert.Equal(places.Count, batch.StartRow);
            places.AddRange(batch.Key.ToArray());
        }

        List<int> batches = [];
        await foreach (Columns<Row> batch in Ordered().WithCancellation(Ct))
        {
            batches.Add(batch.RowCount);
            Assert.True(descending || places[(int)batch.StartRow] == batch.Key[0], $"a batch says it starts at row {batch.StartRow}");
        }

        List<string> rows = [.. (await Ordered().ToRecordsAsync(Ct).ToListAsync(Ct)).Select(static row => Text(row))];
        Assert.Equal(rows.Count, batches.Sum());
        return (rows, batches);

        Scan<Row> Ordered() => descending ? dataset.Scan<Row>().OrderByDescending(static r => r.Key) : dataset.Scan<Row>().OrderBy(static r => r.Key);
    }

    private static string Text(Row row) =>
        $"{row.Key} {row.Id} {row.City ?? "-"} [{string.Join(",", row.Tags)}] {row.Price:0.00} {row.Score}";

    [VortexRecord]
    public partial record struct Row(long Key, long Id, string? City, string[] Tags, decimal Price, double? Score);
}
