// Verify walks the tree of partition indexes as it walks the levels' and the rollups': an index object gone or cut short, or
// a torn page of that tree, is named, where a lookup of an identifier would be the first to meet it.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Dataset;
using Vorticity.IO;
using Xunit;

namespace Vorticity.Tests.Dataset;

public sealed partial class PartitionIndexVerifyTests
{
    private const int Days = 3;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// Three days consolidated, an index each: the dataset verifies, its indexes counted among its objects. One of them
    /// deleted, verify names it and nothing else, and does so of one cut short.
    /// </summary>
    [Fact]
    public async Task AnIndexObjectGoneOrCutShortIsNamed()
    {
        await using MemoryObjectStore store = new MemoryObjectStore();
        await using VortexDataset dataset = await ConsolidatedAsync(store);
        List<PartitionIndexEntry> indexes = await IndexesAsync(dataset);
        Assert.Equal(Days, indexes.Count);
        long objects = await dataset.ScanBuilder().ObjectsAsync(Ct).CountAsync(Ct);

        DatasetVerification sound = await dataset.VerifyAsync(cancellationToken: Ct);
        Assert.True(sound.Holds, string.Join('\n', sound.Problems));
        Assert.Equal(objects + Days, sound.Objects);

        PartitionIndexEntry victim = indexes[1];
        byte[] bytes = await ReadAllAsync(store, victim.ObjectKey);
        await store.DeleteAsync(victim.ObjectKey, Ct);
        string gone = Assert.Single((await dataset.VerifyAsync(cancellationToken: Ct)).Problems);
        Assert.Contains(victim.ObjectKey, gone, StringComparison.Ordinal);
        Assert.Contains("is not in the store", gone, StringComparison.Ordinal);

        Assert.Equal(PutOutcome.Created, await store.PutIfAbsentAsync(victim.ObjectKey, bytes.AsMemory(0, bytes.Length - 1), Ct));
        string cut = Assert.Single((await dataset.VerifyAsync(cancellationToken: Ct)).Problems);
        Assert.Contains(victim.ObjectKey, cut, StringComparison.Ordinal);
        Assert.Contains(FormattableString.Invariant($"holds {bytes.Length - 1} bytes"), cut, StringComparison.Ordinal);
    }

    /// <summary>A byte of the root page of the tree of partition indexes turned over in the commit that holds it: verify names the page.</summary>
    [Fact]
    public async Task ATornPageOfTheTreeOfIndexesIsNamed()
    {
        await using MemoryObjectStore store = new MemoryObjectStore();
        await using VortexDataset dataset = await ConsolidatedAsync(store);
        PageReference root = dataset.Snapshot.Levels.PartitionIndexes.Root;
        string commit = CommitKey.For(root.Version);
        byte[] bytes = await ReadAllAsync(store, commit);
        bytes[(int)(CommitObject.Open(bytes, bytes.Length).HeaderEnd + root.Offset + (root.Length / 2))] ^= 0x01;
        await store.DeleteAsync(commit, Ct);
        Assert.Equal(PutOutcome.Created, await store.PutIfAbsentAsync(commit, bytes, Ct));

        string page = FormattableString.Invariant($"the page of version {root.Version} at {root.Offset}");
        Assert.Contains(
            (await dataset.VerifyAsync(cancellationToken: Ct)).Problems, problem => problem.StartsWith(page, StringComparison.Ordinal));
    }

    /// <summary>Four appends over three days, the sequence an identifier, consolidated as they came: an index a day.</summary>
    private static async Task<VortexDataset> ConsolidatedAsync(MemoryObjectStore store)
    {
        VortexDataset dataset = await VortexDataset.CreateAsync(store, Row.Schema, new DatasetOptions
        {
            Layout = new DatasetLayout
            {
                Partition = LayoutValue.Column(nameof(Row.Day)),
                SortKey = [LayoutValue.Column(nameof(Row.Service))],
                CalmAfter = null,
            },
            Identifiers = [nameof(Row.Sequence)],
        }, Ct);
        for (int a = 0; a < 4; a++)
        {
            Row[] rows = [.. Enumerable.Range(0, 1_200).Select(i => new Row(i % Days, $"svc-{i % 40:D2}", (a * 1_200L) + i))];
            await using ObjectDraft draft = dataset.StartObject();
            await draft.Writer.WriteAsync<Row>(rows, Ct);
            await dataset.AppendAsync(draft, Ct);
        }

        await dataset.ConsolidateAsync(Ct);
        return dataset;
    }

    private static async Task<List<PartitionIndexEntry>> IndexesAsync(VortexDataset dataset)
    {
        DatasetSnapshot version = dataset.Snapshot;
        return await version.Levels.PartitionIndexes.EnumerateAsync(version.Pages, Ct)
            .Select(static entry => PartitionIndexEntry.FromBytes(entry.Key.Span, entry.Value.Span)).ToListAsync(Ct);
    }

    private static async Task<byte[]> ReadAllAsync(MemoryObjectStore store, string key)
    {
        byte[] bytes = new byte[(await store.HeadAsync(key, Ct))!.Value.Length];
        Assert.Equal(bytes.Length, (await store.ReadAsync(key, 0, bytes, null, Ct)).BytesRead);
        return bytes;
    }

    [VortexRecord]
    public partial record struct Row(int Day, string Service, long Sequence);
}
