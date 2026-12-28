using System;
using System.Collections.Generic;
using System.IO.Hashing;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Expressions;
using Vorticity.Indexes;
using Vorticity.IO;
using Vorticity.Keys;

namespace Vorticity.Dataset;

/// <summary>
/// The job that writes rollups (<see cref="RollupEntry"/>): over the deepest level of a dataset with a key or a partition,
/// the consolidated one under tiers, the runs of consecutive objects, then of rollups, rank by rank, that no rollup the
/// version holds sums yet, each summed from what its children keep, written to the store and put by a commit that checks it
/// summed what the version holds.
/// </summary>
/// <remarks>
/// <para>
/// A run is cut by its items' tree keys, as the pages of a tree are: it ends after an item whose key hashes, under the
/// dataset's seed and the rank, below 2^64 / N, N the fanout; at rank 1, it also ends where the partition changes, so that
/// a rollup of rank 1 holds one partition, or a part of one. A run is a function of the keys alone: an object put or taken away moves the
/// end of its own run and no other, and the rollups of the others stay. The last run of a rank, which no end closed yet,
/// waits.
/// </para>
/// <para>
/// A run of objects of which one has rows a delete marked, which its counts still hold, or columns of an earlier schema,
/// gets no rollup, nor do the runs above it, until a job rewrites the object.
/// </para>
/// </remarks>
internal static class DatasetRollups
{
    /// <summary>A run of a rank: its first item among the rank below's, how many, and whether an end closed it.</summary>
    private readonly record struct Run(int First, int Count, bool Closed);

    /// <summary>
    /// Writes the rollups the latest version lacks, rank by rank, a commit a rank; the rollups put. None for a dataset with
    /// no key, with a fanout of 0, or with no level past 0. An encrypted dataset's rollups are sealed as its data objects
    /// are. With <paramref name="refreshed"/>, the handle stands on the latest version already, which the first rank reads as
    /// it is: a compaction loop's turn.
    /// </summary>
    internal static async ValueTask<int> RollUpAsync(VortexDataset dataset, CancellationToken cancellationToken, bool refreshed = false)
    {
        int fanout = dataset.Options.RollupFanout;
        if (fanout < 2 || dataset.Snapshot.Schema.RollupKey is null)
        {
            return 0;
        }

        // The objects of the deepest level, in the order of their tree keys, and the runs of every rank over them, read again
        // only once the level changed: a commit of a rank's rollups changes none of its objects.
        List<PositionedObject> objects = [];
        List<List<Run>> ranks = [];
        (PageReference Root, int Level, DatasetSchema Schema)? read = null;
        int put = 0;
        for (int rank = 1; ; rank++)
        {
            if (rank > 1 || !refreshed)
            {
                await dataset.RefreshAsync(cancellationToken).ConfigureAwait(false);
            }

            DatasetSnapshot version = dataset.Snapshot;
            if (fanout < 2 || version.Schema.RollupKey is not { } key || Bottom(version.Levels) is not int bottom)
            {
                return put;
            }

            // The deepest level and the rollups as the last call left them: nothing new to sum, nothing walked.
            (PageReference, PageReference) roots = (version.Levels[bottom].Root, version.Levels.Rollups.Root);
            if (rank == 1 && dataset.RolledUp == roots)
            {
                return put;
            }

            if (read is not { } known || known.Root != roots.Item1 || known.Level != bottom || !ReferenceEquals(known.Schema, version.Schema))
            {
                objects.Clear();
                long row = 0;
                await foreach ((TreeEntry walked, ObjectEntry entry) in version.EntriesAsync(bottom, cancellationToken).ConfigureAwait(false))
                {
                    objects.Add(new PositionedObject(entry, row) { Level = bottom, TreeKey = walked.Key });
                    row += walked.Rows;
                }

                ranks = Ranks(objects, version.Schema.Cut, version.Header.Seed, fanout);
                read = (roots.Item1, bottom, version.Schema);
            }

            if (rank > ranks.Count)
            {
                return put;
            }

            // What the tree holds of this rank, and of the one below, by the first tree key each covers.
            Dictionary<string, RollupEntry> held = await RollupsAsync(version, bottom, rank, cancellationToken).ConfigureAwait(false);
            Dictionary<string, RollupEntry> below = rank > 1 ? await RollupsAsync(version, bottom, rank - 1, cancellationToken).ConfigureAwait(false) : [];
            List<DatasetOperation> operations = [];

            // Before the first of the rank's objects is put, which their commit measures their age from, and the data
            // keys the handle has sealed under by then.
            DateTimeOffset started = dataset.Options.TimeProvider.GetUtcNow();
            long generation = dataset.KeyGeneration;
            List<Run> due = [];
            foreach (Run run in ranks[rank - 1])
            {
                (int first, int last) = Span(ranks, rank, run);
                if (run.Closed
                    && !(held.TryGetValue(Convert.ToHexString(objects[first].TreeKey.Span), out RollupEntry? kept)
                        && kept.LastKey.Span.SequenceEqual(objects[last].TreeKey.Span) && kept.Children == run.Count))
                {
                    due.Add(run);
                }
            }

            // The runs of a rank side by side, a few at once, each holding its children's counts until its own is written: one
            // after the other, each waited for its reads then its write, two or three round trips a rollup.
            RollupEntry?[] written = new RollupEntry?[due.Count];
            await Execution.Waits.ForAsync(
                written.Length,
                RunsAtOnce,
                async (i, token) => written[i] = rank == 1
                    ? await FromObjectsAsync(dataset, version, key, bottom, objects, due[i], token).ConfigureAwait(false)
                    : await FromRollupsAsync(dataset, version, key, bottom, rank, objects, ranks, due[i], below, token).ConfigureAwait(false),
                cancellationToken).ConfigureAwait(false);
            foreach (RollupEntry? rollup in written)
            {
                if (rollup is not null)
                {
                    operations.Add(new DatasetOperation.PutRollup(rollup) { FirstPutAt = started, KeyGeneration = generation });
                }
            }

            if (operations.Count > 0)
            {
                CommitResult result = await dataset.CommitAsync(operations, CommitKind.Rollup, cancellationToken).ConfigureAwait(false);
                foreach (OperationOutcome outcome in result.Outcomes)
                {
                    put += outcome == OperationOutcome.Applied ? 1 : 0;
                }
            }

            if (rank == ranks.Count)
            {
                // The version this handle stands on now, past its own commits.
                DatasetSnapshot after = dataset.Snapshot;
                dataset.RolledUp = (after.Levels[bottom].Root, after.Levels.Rollups.Root);
                return put;
            }
        }
    }

    /// <summary>The runs of a rank summed at once, at most: each reads its children side by side and holds their counts.</summary>
    private const int RunsAtOnce = 8;

    /// <summary>The deepest level past 0 that holds objects, or null for none.</summary>
    private static int? Bottom(DatasetLevels levels)
    {
        for (int level = levels.Count - 1; level >= 1; level--)
        {
            if (!levels[level].IsEmpty)
            {
                return level;
            }
        }

        return null;
    }

    /// <summary>
    /// The runs of every rank: rank 1 over <paramref name="objects"/>, cut where the partition changes, which leads their
    /// tree keys, and by their keys' hashes; rank k + 1 over rank k's runs, by the keys of their first objects. The ranks go
    /// up while the one below holds two runs or more.
    /// </summary>
    private static List<List<Run>> Ranks(List<PositionedObject> objects, ValueCut? values, ulong seed, int fanout)
    {
        List<List<Run>> ranks = [];
        if (objects.Count == 0)
        {
            return ranks;
        }

        List<ReadOnlyMemory<byte>> keys = objects.ConvertAll(static held => held.TreeKey);
        ranks.Add(Cut(keys, seed, 1, fanout, i => i + 1 < keys.Count && values is not null && !values.Same(keys[i].Span, keys[i + 1].Span)));
        while (ranks[^1].Count >= 2)
        {
            List<Run> lower = ranks[^1];
            List<ReadOnlyMemory<byte>> firsts = lower.ConvertAll(run => keys[FirstObject(ranks, ranks.Count, run.First)]);
            List<Run> upper = Cut(firsts, seed, ranks.Count + 1, fanout, static _ => false);

            // A run over an open run of the rank below is open too: only the last can be.
            if (upper.Count > 0 && !lower[^1].Closed && upper[^1].Closed)
            {
                upper[^1] = upper[^1] with { Closed = false };
            }

            ranks.Add(upper);
        }

        return ranks;
    }

    /// <summary>
    /// The runs of <paramref name="keys"/>, tree keys: each ends after a key whose sort key, without the uid that ends
    /// it, hashes under the rank's seed below 2^64 / fanout, or where <paramref name="ends"/> says. An object rewritten with
    /// the same rows keeps its run's end.
    /// </summary>
    private static List<Run> Cut(List<ReadOnlyMemory<byte>> keys, ulong seed, int rank, int fanout, Func<int, bool> ends)
    {
        ulong threshold = ulong.MaxValue / (ulong)fanout;
        long ranked = unchecked((long)(seed ^ (0x9E3779B97F4A7C15UL * (ulong)rank)));
        List<Run> runs = [];
        int start = 0;
        for (int i = 0; i < keys.Count; i++)
        {
            ReadOnlySpan<byte> order = keys[i].Length > VortexDataset.UidBytes ? keys[i].Span[..^VortexDataset.UidBytes] : keys[i].Span;
            if (XxHash3.HashToUInt64(order, ranked) < threshold || ends(i))
            {
                runs.Add(new Run(start, i - start + 1, true));
                start = i + 1;
            }
        }

        if (start < keys.Count)
        {
            runs.Add(new Run(start, keys.Count - start, false));
        }

        return runs;
    }

    /// <summary>The first object of item <paramref name="item"/> of rank <paramref name="rank"/>'s items: an object at rank 1, a run of the rank below past it.</summary>
    private static int FirstObject(List<List<Run>> ranks, int rank, int item)
    {
        for (int r = rank - 1; r >= 1; r--)
        {
            item = ranks[r - 1][item].First;
        }

        return item;
    }

    /// <summary>The first and the last objects a run of rank <paramref name="rank"/> covers.</summary>
    private static (int First, int Last) Span(List<List<Run>> ranks, int rank, Run run)
    {
        int first = run.First;
        int last = run.First + run.Count - 1;
        for (int r = rank - 1; r >= 1; r--)
        {
            first = ranks[r - 1][first].First;
            Run tail = ranks[r - 1][last];
            last = tail.First + tail.Count - 1;
        }

        return (first, last);
    }

    /// <summary>The rollups of level <paramref name="level"/> and rank <paramref name="rank"/> the version holds, by the hex of the first tree key each covers.</summary>
    private static async ValueTask<Dictionary<string, RollupEntry>> RollupsAsync(DatasetSnapshot version, int level, int rank, CancellationToken cancellationToken)
    {
        Dictionary<string, RollupEntry> rollups = new Dictionary<string, RollupEntry>(StringComparer.Ordinal);
        if (version.Levels.Rollups.IsEmpty)
        {
            return rollups;
        }

        await foreach (TreeEntry entry in DatasetCommitter.RangeAsync(
            version.Levels.Rollups, RollupEntry.PrefixOf(level, rank), RollupEntry.PrefixOf(level, rank + 1), version.Pages, cancellationToken).ConfigureAwait(false))
        {
            RollupEntry rollup = RollupEntry.FromBytes(entry.Key.Span, entry.Value.Span);
            if (rollup.Level == level && rollup.Rank == rank)
            {
                rollups[Convert.ToHexString(rollup.FirstKey.Span)] = rollup;
            }
        }

        return rollups;
    }

    /// <summary>
    /// The rollup of rank 1 over <paramref name="run"/>'s objects, its object written; null when one of them keeps no counts,
    /// has rows a delete marked, or columns of an earlier schema.
    /// </summary>
    private static async ValueTask<RollupEntry?> FromObjectsAsync(
        VortexDataset dataset, DatasetSnapshot version, DatasetKey key, int level, List<PositionedObject> objects, Run run, CancellationToken cancellationToken)
    {
        // An object whose entry keeps a lean table holds the regions of its counts in its own file, and says so: its open,
        // which the read of its counts needs anyway, brings its table. Those of a run open side by side.
        List<Task>? opening = null;
        for (int i = run.First; i < run.First + run.Count; i++)
        {
            ObjectEntry entry = objects[i].Entry;
            if (entry.Contents is { InFile: true, CountsInFile: true } && !entry.HasDeletions)
            {
                (opening ??= []).Add(version.ContentsAsync(entry, cancellationToken).AsTask());
            }
        }

        if (opening is not null)
        {
            await Task.WhenAll(opening).ConfigureAwait(false);
        }

        for (int i = run.First; i < run.First + run.Count; i++)
        {
            PositionedObject held = objects[i];
            if (held.Entry.HasDeletions || held.Entry.Contents is not { Counts.Count: > 0 } || !version.Schema.Holds(held.Entry))
            {
                return null;
            }
        }

        // The run's objects' counts read side by side, and summed in the run's order: an object at a time, a round trip each,
        // a run of a day's hours waited for 24 of them in turn.
        Task<List<(int Field, ColumnCounts Counts, ColumnSketches? Sketches)>>[] reads = new Task<List<(int, ColumnCounts, ColumnSketches?)>>[run.Count];
        for (int i = 0; i < reads.Length; i++)
        {
            reads[i] = CountsOfAsync(dataset, objects[run.First + i].Entry, cancellationToken);
        }

        List<(int Field, ColumnCounts Counts, ColumnSketches? Sketches)>[] counted = await Task.WhenAll(reads).ConfigureAwait(false);

        // And the paths of the lists the handle declares, each object's read side by side too.
        int[] fields = PathFields(dataset, version);
        Task<List<(int Field, PathCounts Paths)>>[] pathReads = new Task<List<(int, PathCounts)>>[run.Count];
        for (int i = 0; i < pathReads.Length; i++)
        {
            pathReads[i] = PathsOfAsync(dataset, objects[run.First + i].Entry, fields, cancellationToken);
        }

        List<(int Field, PathCounts Paths)>[] paths = await Task.WhenAll(pathReads).ConfigureAwait(false);
        // A run of objects ends where the partition changes (Ranks): it holds one value, whose counts its totals are.
        RollupBuilder builder = new RollupBuilder(level, 1, key, version.Schema.Cut, maxBuckets: 1);
        for (int i = 0; i < counted.Length; i++)
        {
            builder.AddObject(objects[run.First + i], counted[i], paths[i]);
        }

        return await WriteAsync(dataset, builder, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The first columns of the lists whose paths the handle declares (<see cref="DatasetOptions.ListPaths"/>), those the version's schema holds.</summary>
    private static int[] PathFields(VortexDataset dataset, DatasetSnapshot version)
    {
        List<int> fields = [];
        foreach (ListPaths declared in dataset.Options.ListPaths ?? [])
        {
            int field = version.Schema.DType.IndexOfField(declared.Lists[0]);
            if (field >= 0 && !fields.Contains(field))
            {
                fields.Add(field);
            }
        }

        return [.. fields];
    }

    /// <summary>The paths the object <paramref name="entry"/> keeps of each of <paramref name="fields"/>, those it keeps.</summary>
    private static async Task<List<(int Field, PathCounts Paths)>> PathsOfAsync(
        VortexDataset dataset, ObjectEntry entry, int[] fields, CancellationToken cancellationToken)
    {
        List<(int Field, PathCounts Paths)> kept = [];
        foreach (int field in fields)
        {
            if (await dataset.ReadPathCountsAsync(entry, field, cancellationToken).ConfigureAwait(false) is { } paths)
            {
                kept.Add((field, paths));
            }
        }

        return kept;
    }

    /// <summary>The counts the object <paramref name="entry"/> names keeps, with their sketches, by column: every column's in one round trip.</summary>
    private static async Task<List<(int Field, ColumnCounts Counts, ColumnSketches? Sketches)>> CountsOfAsync(
        VortexDataset dataset, ObjectEntry entry, CancellationToken cancellationToken) =>
        await dataset.ReadCountsWithSketchesAsync(entry, cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// The rollup of rank <paramref name="rank"/> over <paramref name="run"/>'s runs of the rank below, from their rollups'
    /// objects, its own written; null when one of them has no rollup the version holds.
    /// </summary>
    private static async ValueTask<RollupEntry?> FromRollupsAsync(
        VortexDataset dataset, DatasetSnapshot version, DatasetKey key, int level, int rank, List<PositionedObject> objects, List<List<Run>> ranks, Run run,
        Dictionary<string, RollupEntry> below, CancellationToken cancellationToken)
    {
        // The children's rollups, by the first object each run covers, over as many children as its run; their objects read
        // side by side, where each was a round trip in turn.
        RollupEntry[] children = new RollupEntry[run.Count];
        for (int i = run.First; i < run.First + run.Count; i++)
        {
            ReadOnlyMemory<byte> first = objects[FirstObject(ranks, rank, i)].TreeKey;
            if (!below.TryGetValue(Convert.ToHexString(first.Span), out RollupEntry? child) || child.Children != ranks[rank - 2][i].Count)
            {
                return null;
            }

            children[i - run.First] = child;
        }

        Task<byte[]?>[] reads = new Task<byte[]?>[children.Length];
        for (int c = 0; c < children.Length; c++)
        {
            reads[c] = PlaintextAsync(dataset, children[c], cancellationToken);
        }

        byte[]?[] objectBytes = await Task.WhenAll(reads).ConfigureAwait(false);
        RollupBuilder builder = new RollupBuilder(level, rank, key, version.Schema.Cut);
        for (int c = 0; c < children.Length; c++)
        {
            RollupEntry child = children[c];
            if (objectBytes[c] is not { } bytes)
            {
                return null;
            }

            List<(int, ColumnCounts, ColumnSketches?, ColumnCounts?, ColumnSketches?)> columns = [];
            foreach (RollupColumn column in child.Columns)
            {
                if (Region(bytes, column.Counts) is not { } totals)
                {
                    return null;
                }

                columns.Add((
                    column.Field,
                    ColumnCounts.From(totals),
                    column.Sketches is { } sketches && Region(bytes, sketches) is { } sketchBytes ? ColumnSketches.From(sketchBytes) : null,
                    column.BucketCounts is { } bucketed && Region(bytes, bucketed) is { } bucketBytes ? ColumnCounts.From(bucketBytes) : null,
                    column.BucketSketches is { } bucketSketches && Region(bytes, bucketSketches) is { } bucketSketchBytes ? ColumnSketches.From(bucketSketchBytes) : null));
            }

            // Its paths, each list's region read from its object, which a checksum that fails leaves out.
            List<(int, PathCounts)> paths = [];
            foreach (RollupPaths kept in child.Paths)
            {
                if (Region(bytes, kept.Region) is { } pathBytes)
                {
                    paths.Add((kept.Field, PathCounts.From(pathBytes)));
                }
            }

            builder.AddRollup(child, columns, paths);
        }

        return await WriteAsync(dataset, builder, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>A region's bytes, or null when they fail their checksum.</summary>
    /// <remarks>Compared without the sum, which an offset near 2^64 wrapped under the length.</remarks>
    private static byte[]? Region(byte[] bytes, IndexSegment region) =>
        region.Offset <= (ulong)bytes.Length && region.Length <= (ulong)bytes.Length - region.Offset
        && region.Holds(bytes.AsSpan((int)region.Offset, (int)region.Length))
            ? bytes.AsSpan((int)region.Offset, (int)region.Length).ToArray()
            : null;

    /// <summary>
    /// The plaintext of the rollup <paramref name="rollup"/>'s object, read whole through the reader of a data object, sealed
    /// or plain as the dataset is; null when the store holds fewer bytes than the reader says.
    /// </summary>
    private static async Task<byte[]?> PlaintextAsync(VortexDataset dataset, RollupEntry rollup, CancellationToken cancellationToken)
    {
        // Through the session, which bounds the reads in flight of every run summed at once.
        ISegmentReader reader = SessionReader.Wrap(
            await SealedObjectStore.OpenDataAsync(dataset.Store, rollup.Key, rollup.Uid, rollup.Bytes, cancellationToken).ConfigureAwait(false),
            dataset.Session);
        await using (reader.ConfigureAwait(false))
        {
            long length = await reader.GetLengthAsync(cancellationToken).ConfigureAwait(false);
            if (length is <= 0 or > int.MaxValue)
            {
                return null;
            }

            using Buffers.SegmentOwner whole = await reader.ReadRangeAsync(0, (int)length, 1, cancellationToken).ConfigureAwait(false);
            return whole.Length == length ? whole.Buffer.Span.ToArray() : null;
        }
    }

    /// <summary>
    /// The rollup <paramref name="builder"/> summed, its object written under a new key: sealed, as a data object is, on an
    /// encrypted dataset, whose entry then records the bytes the store holds, as a data object's does.
    /// </summary>
    private static async ValueTask<RollupEntry?> WriteAsync(VortexDataset dataset, RollupBuilder builder, CancellationToken cancellationToken)
    {
        Span<byte> random = stackalloc byte[16];
        System.Security.Cryptography.RandomNumberGenerator.Fill(random);
        UInt128 uid = System.Buffers.Binary.BinaryPrimitives.ReadUInt128BigEndian(random);
        if (builder.Finish(CommitKey.ForRollup(uid), uid) is not ({ } bytes, { } entry))
        {
            return null;
        }

        if (dataset.Store is SealedObjectStore { Seals: true } sealedStore)
        {
            (_, long stored) = await sealedStore
                .PutSealedAsync(entry.Key, new System.Buffers.ReadOnlySequence<byte>(bytes), PutCondition.IfAbsent, cancellationToken).ConfigureAwait(false);
            return entry with { Bytes = stored };
        }

        await dataset.Store.PutIfAbsentAsync(entry.Key, bytes, cancellationToken).ConfigureAwait(false);
        return entry;
    }
}
