// What a commit that replaces objects does to the indexes of their partitions, and what it reads to know: nothing for the
// objects of level 0, which no index covers, and one path down the tree of indexes for each partition it takes objects from,
// however many partitions the dataset holds.
//
// THE ORACLE IS A MODEL IN MEMORY: each partition's index and the objects it covers, in order, kept beside the commits.
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Dataset;
using Vorticity.IO;
using Xunit;

namespace Vorticity.Tests.Dataset;

public sealed class PartitionIndexCommitTests
{
    private const ulong Seed = 0x1DE5_0F_9A87;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// Four hundred partitions of an index each, on pages of a few entries: a merge of objects of level 0 reads no page of
    /// the tree of indexes, and a replacement of eighteen objects at two levels of six partitions reads the paths to the six,
    /// where the whole tree is near a hundred pages.
    /// </summary>
    [Fact]
    public async Task ACommitReadsTheIndexesOfItsPartitionsAlone()
    {
        await using MemoryObjectStore memory = new MemoryObjectStore();
        LoggingStore store = new LoggingStore(memory);
        Model model = new Model();
        for (int partition = 0; partition < 400; partition++)
        {
            Held[] objects = [.. Enumerable.Range(0, 4).Select(i => model.New(partition, level: 1 + (i % 2)))];
            await model.CommitAsync(store, [model.Consolidation(partition, [], objects)], apart: partition < 399);
        }

        await model.CheckAsync(store);
        Held[] small = [.. Enumerable.Range(0, 8).Select(partition => model.New(partition, level: 0))];
        await model.CommitAsync(store, [model.Replacement([], small)]);
        (HashSet<(string, long, long)> pages, int depth) = await IndexPagesAsync(memory);
        Assert.True(pages.Count > 60 && depth >= 3, $"{pages.Count} pages of indexes, {depth} deep");

        store.Reads.Clear();
        await model.CommitAsync(store, [model.Replacement(small, [model.New(0, level: 0)])]);
        Assert.Equal(0, IndexReads(store, pages));

        // Six partitions apart from one another, three objects of four taken from each, in the order the levels hold them.
        Held[] gone = [.. model.Objects.Where(held => held.Partition % 70 == 5 && held.Level > 0 && held.Rank % 4 != 0).OrderBy(held => held.Level)];
        Assert.Equal(18, gone.Length);
        store.Reads.Clear();
        await model.CommitAsync(store, [model.Replacement(gone, [model.New(5, level: 1)])]);
        int read = IndexReads(store, pages);
        Assert.True(read > 0 && read <= 6 * depth, $"{read} pages of indexes read for six partitions, {depth} deep, of {pages.Count}");
        await model.CheckAsync(store);
    }

    /// <summary>
    /// Commits drawn at random over partitions with and without an index: replacements of objects of every level, some of
    /// which take all an index covers, and consolidations that bring an index, one of either beside a replacement in the
    /// same partitions in one commit. The indexes the version names are the model's after each.
    /// </summary>
    [Theory]
    [InlineData(11)]
    [InlineData(4_242)]
    [InlineData(90_210)]
    public async Task TheIndexesCoverWhatTheCommitsLeft(int seed)
    {
        Random random = new Random(seed);
        await using MemoryObjectStore store = new MemoryObjectStore();
        Model model = new Model();
        List<DatasetOperation> first = [];
        for (int partition = 0; partition < 60; partition++)
        {
            Held[] objects = [.. Enumerable.Range(0, 1 + random.Next(5)).Select(_ => model.New(partition, level: random.Next(3)))];
            first.Add(partition % 3 == 0 ? model.Replacement([], objects) : model.Consolidation(partition, [], objects));
        }

        await model.CommitAsync(store, first);
        await model.CheckAsync(store);
        for (int commit = 0; commit < 60; commit++)
        {
            List<DatasetOperation> operations = [];

            // An operation names the objects of the version before, never the outputs of another of its commit.
            HashSet<Held> before = [.. model.Objects];
            for (int i = random.Next(2); i >= 0; i--)
            {
                int partition = random.Next(60);
                Held[] of = [.. model.Objects.Where(held => held.Partition == partition)];
                if (i > 0 && of.Length > 0)
                {
                    Held[] consumed = [.. of.Where(_ => random.Next(2) == 0)];
                    operations.Add(model.Consolidation(partition, consumed, [model.New(partition, level: 1), model.New(partition, level: 1)]));
                    continue;
                }

                // A run of partitions, so that several replaced in one commit share an index or lie between two.
                Held[] gone = [.. model.Objects.Where(held => before.Contains(held) && Math.Abs(held.Partition - partition) < 6 && random.Next(3) > 0).OrderBy(held => held.Level)];
                operations.Add(model.Replacement(gone, [.. gone.Where(_ => random.Next(3) == 0).Select(held => model.New(held.Partition, level: 1))]));
            }

            await model.CommitAsync(store, operations);
            await model.CheckAsync(store);
        }

        Assert.True(model.Emptied > 0 && model.Uncovered > 0, $"{model.Uncovered} objects uncovered, {model.Emptied} indexes gone");
    }

    /// <summary>The places of the pages of the latest version's tree of indexes, each a commit object's key, an offset and a length; and its depth.</summary>
    private static async Task<(HashSet<(string Key, long Offset, long Length)> Pages, int Depth)> IndexPagesAsync(IObjectStore store)
    {
        (ulong version, CommitObject? commit) = await DatasetCommitter.LatestAsync(store, Ct);
        CommitPageSource source = new CommitPageSource(store);
        source.Open(version, commit!);
        DatasetTree tree = DatasetLevels.Of(commit!.Header).PartitionIndexes;
        HashSet<(string, long, long)> pages = [];
        List<(PageReference Reference, int Height)> left = [(tree.Root, tree.Depth)];
        while (left.Count > 0)
        {
            (PageReference reference, int height) = left[^1];
            left.RemoveAt(left.Count - 1);
            ReadOnlyMemory<byte> page = await source.ReadPageAsync(reference, Ct);
            string key = CommitKey.For(reference.Version);
            pages.Add((key, await CommitObject.PagesStartAsync(store, key, Ct) + reference.Offset, reference.Length));
            if (height > 1)
            {
                left.AddRange(TreePage.ReadInternal(page).Select(child => (child.Child, height - 1)));
            }
        }

        return (pages, tree.Depth);
    }

    private static int IndexReads(LoggingStore store, HashSet<(string Key, long Offset, long Length)> pages) =>
        store.Reads.Count(read => pages.Contains((read.Key, read.Offset, read.Length)));

    /// <summary>An object of the model: its level, its partition, its rank among those made, and what the tree holds of it.</summary>
    private sealed record Held(int Level, int Partition, int Rank, ReadOnlyMemory<byte> Key, ObjectEntry Entry);

    /// <summary>The objects a dataset holds and the index of each partition, as the operations leave them.</summary>
    private sealed class Model
    {
        private readonly SortedDictionary<int, (string Key, List<UInt128> Covered)> _indexes = [];
        private readonly ManualClock _clock = new ManualClock(new DateTimeOffset(2026, 11, 15, 8, 0, 0, TimeSpan.Zero));
        private readonly List<DatasetOperation> _apart = [];
        private int _made;

        internal List<Held> Objects { get; } = [];

        /// <summary>The objects taken out of an index's coverage.</summary>
        internal int Uncovered { get; private set; }

        /// <summary>The indexes that covered nothing any more.</summary>
        internal int Emptied { get; private set; }

        /// <summary>An object no operation put yet, its tree key its partition, its rank and its uid.</summary>
        internal Held New(int partition, int level)
        {
            int rank = _made++;
            UInt128 uid = ((UInt128)0xAB << 64) | (uint)rank;
            byte[] key = new byte[24];
            BinaryPrimitives.WriteInt32BigEndian(key, partition);
            BinaryPrimitives.WriteInt32BigEndian(key.AsSpan(4), rank);
            BinaryPrimitives.WriteUInt128BigEndian(key.AsSpan(8), uid);
            return new Held(level, partition, rank, key, new ObjectEntry(CommitKey.ForData($"{rank:x8}"), uid, 100, 4_096, (UInt128)rank));
        }

        /// <summary>The operation that puts <paramref name="outputs"/> in the place of <paramref name="inputs"/>, bringing no index.</summary>
        internal DatasetOperation Replacement(IReadOnlyList<Held> inputs, IReadOnlyList<Held> outputs) => Replaced(inputs, outputs, except: -1);

        /// <summary>
        /// The operation that puts <paramref name="outputs"/> in the place of <paramref name="inputs"/>, all of
        /// <paramref name="partition"/>, with an index of them and of what the one before covers still.
        /// </summary>
        internal DatasetOperation Consolidation(int partition, IReadOnlyList<Held> inputs, IReadOnlyList<Held> outputs)
        {
            string? previous = _indexes.TryGetValue(partition, out (string Key, List<UInt128> Covered) before) ? before.Key : null;
            HashSet<UInt128> consumed = [.. inputs.Select(held => held.Entry.Uid)];
            List<UInt128> covered = [.. (before.Covered ?? []).Where(uid => !consumed.Contains(uid)), .. outputs.Select(held => held.Entry.Uid)];
            int rank = _made++;
            byte[] encoded = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(encoded, partition);
            PartitionIndexEntry index = new PartitionIndexEntry(encoded, CommitKey.ForData($"{rank:x8}"), (UInt128)rank, 1_000, 0, [.. covered]);
            DatasetOperation.ReplaceObjects operation = Replaced(inputs, outputs, except: partition) with
            {
                PartitionIndex = new DatasetOperation.PartitionIndexChange(index, previous),
            };
            _indexes[partition] = (index.ObjectKey, covered);
            return operation;
        }

        private DatasetOperation.ReplaceObjects Replaced(IReadOnlyList<Held> inputs, IReadOnlyList<Held> outputs, int except)
        {
            foreach (Held input in inputs)
            {
                Objects.Remove(input);
                if (input.Level > 0 && input.Partition != except
                    && _indexes.TryGetValue(input.Partition, out (string Key, List<UInt128> Covered) index) && index.Covered.Remove(input.Entry.Uid))
                {
                    Uncovered++;
                }
            }

            Objects.AddRange(outputs);
            return new DatasetOperation.ReplaceObjects(
                [.. inputs.Select(held => (held.Level, held.Key))], [.. outputs.Select(held => (held.Level, held.Key, held.Entry))]);
        }

        /// <summary>Commits <paramref name="operations"/>, or keeps them for the next commit when <paramref name="apart"/>; every one applies.</summary>
        internal async Task CommitAsync(IObjectStore store, IReadOnlyList<DatasetOperation> operations, bool apart = false)
        {
            _apart.AddRange(operations);
            if (apart)
            {
                return;
            }

            _clock.Advance(TimeSpan.FromSeconds(1));
            CommitResult result = await DatasetCommitter.CommitAsync(store, [.. _apart], new CommitOptions
            {
                Seed = Seed,
                Rule = new ProllyBoundaryRule(Seed, minBytes: 256, maxBytes: 1_024),
                TimeProvider = _clock,
            }, Ct);
            Assert.All(result.Outcomes, static outcome => Assert.Equal(OperationOutcome.Applied, outcome));
            _apart.Clear();
            foreach (int partition in _indexes.Where(static index => index.Value.Covered.Count == 0).Select(static index => index.Key).ToArray())
            {
                _indexes.Remove(partition);
                Emptied++;
            }
        }

        /// <summary>The latest version's tree of indexes holds the model's, each with the objects it covers in the model's order.</summary>
        internal async Task CheckAsync(IObjectStore store)
        {
            (ulong version, CommitObject? commit) = await DatasetCommitter.LatestAsync(store, Ct);
            CommitPageSource pages = new CommitPageSource(store);
            pages.Open(version, commit!);
            List<(int, string, string)> held = [];
            await foreach (TreeEntry entry in DatasetLevels.Of(commit!.Header).PartitionIndexes.EnumerateAsync(pages, Ct))
            {
                PartitionIndexEntry index = PartitionIndexEntry.FromBytes(entry.Key.Span, entry.Value.Span);
                Assert.Equal(index.Covered.Count, entry.Rows);
                held.Add((BinaryPrimitives.ReadInt32BigEndian(index.Partition.Span), index.ObjectKey, string.Join(' ', index.Covered)));
            }

            Assert.Equal(_indexes.Select(static index => (index.Key, index.Value.Key, string.Join(' ', index.Value.Covered))), held);
        }
    }
}
