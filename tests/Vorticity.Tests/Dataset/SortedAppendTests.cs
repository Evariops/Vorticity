// An append whose rows come in the key's order is written as they lie, with no order of its own to gather them by.
//
// THE ORACLE IS THE SAME ROWS SHUFFLED: sorted and gathered, they make the same objects, to the byte.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Dataset;
using Vorticity.IO;
using Xunit;

namespace Vorticity.Tests.Dataset;

public sealed partial class SortedAppendTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(1, false)]
    [InlineData(70_000, false)]
    [InlineData(70_000, true)]
    public async Task RowsInTheKeysOrderMakeTheObjectsTheSameRowsShuffledDo(int count, bool partitioned)
    {
        // Every other name the one before's, whose rows the second column of the key orders, a null name's last.
        Named[] sorted = [.. Enumerable.Range(0, count)
            .Select(static i => new Named(i / 9_000, i % 9_000 > 8_900 ? null : $"name-{i % 9_000 / 4:D6}", i, $"note {i * 7919 % 1_009}", i % 5 == 0 ? null : i * 0.25))];
        Named[] shuffled = [.. sorted];
        new Random(1422).Shuffle(shuffled);
        Dictionary<string, byte[]> asTheyLie = await WrittenAsync(sorted, partitioned);
        Dictionary<string, byte[]> gathered = await WrittenAsync(shuffled, partitioned);
        Assert.Equal(partitioned ? ((count - 1) / 9_000) + 1 : 1, asTheyLie.Count);
        Assert.Equal(
            gathered.Values.Select(Convert.ToHexString).Order(StringComparer.Ordinal),
            asTheyLie.Values.Select(Convert.ToHexString).Order(StringComparer.Ordinal));
    }

    /// <summary>The objects of a dataset <paramref name="rows"/> are appended to at once, sorted by day, name and sequence, or by the last two under a partition by day.</summary>
    private static async Task<Dictionary<string, byte[]>> WrittenAsync(Named[] rows, bool partitioned)
    {
        await using MemoryObjectStore store = new MemoryObjectStore();
        LayoutValue[] key = [LayoutValue.Column(nameof(Named.Name)), LayoutValue.Column(nameof(Named.Sequence))];
        await using VortexDataset dataset = await VortexDataset.CreateAsync(store, Named.Schema, new DatasetOptions
        {
            Seed = 0x5EED,
            Layout = partitioned
                ? new DatasetLayout { Partition = LayoutValue.Column(nameof(Named.Day)), SortKey = key }
                : new DatasetLayout { SortKey = [LayoutValue.Column(nameof(Named.Day)), .. key] },
        }, Ct);
        await using (ObjectDraft draft = dataset.StartObject())
        {
            await draft.Writer.WriteAsync<Named>(rows, Ct);
            await dataset.AppendAsync(draft, Ct);
        }

        Assert.Equal(
            rows.OrderBy(static r => r.Sequence),
            (await dataset.Scan<Named>().ToRecordsAsync(Ct).ToListAsync(Ct)).OrderBy(static r => r.Sequence));
        Dictionary<string, byte[]> objects = [];
        await foreach (ObjectListing held in store.ListAsync("data/", null, Ct))
        {
            byte[] bytes = new byte[held.Head.Length];
            await store.ReadAsync(held.Key, 0, bytes, null, Ct);

            // Each object carries the identity drawn for it, which names it too.
            byte[] identity = Guid.ParseExact(held.Key[CommitKey.DataPrefix.Length..^CommitKey.DataSuffix.Length], "N").ToByteArray();
            int at = bytes.AsSpan().IndexOf(identity);
            Assert.True(at >= 0, held.Key);
            bytes.AsSpan(at, identity.Length).Clear();
            objects.Add(held.Key, bytes);
        }

        return objects;
    }

    [VortexRecord]
    public partial record struct Named(int Day, string? Name, long Sequence, string Note, double? Measure);
}
