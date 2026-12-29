using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Buffers;
using Vorticity.Compute;
using Vorticity.IO;
using Vorticity.Indexes;
using Vorticity.Layouts;
using Vorticity.RowEncoding;
using Vorticity.Scanning;

namespace Vorticity.Dataset;

/// <summary>What a delete or an update did.</summary>
public sealed record RowChangeResult
{
    /// <summary>The version the commit created; the one the handle held when no row matched and nothing was committed.</summary>
    public ulong Version { get; init; }

    /// <summary>
    /// <see cref="OperationOutcome.Applied"/>, or <see cref="OperationOutcome.AlreadyThere"/> when no
    /// row matched, in which case no version was created.
    /// </summary>
    public OperationOutcome Outcome { get; init; }

    /// <summary>The rows deleted, or updated.</summary>
    public long Rows { get; init; }

    /// <summary>The objects taken out of the version: those rewritten without the rows, and those every row of which went.</summary>
    public long ObjectsIn { get; init; }

    /// <summary>The objects put in: the rewritten ones and, for an update, the ones holding the changed rows.</summary>
    public long ObjectsOut { get; init; }

    /// <summary>
    /// The objects the rows were taken from without a rewrite: their entries name the rows deleted,
    /// and their files, unchanged, are read without them until a compaction rewrites them.
    /// </summary>
    public long ObjectsMarked { get; init; }

    /// <summary>The bytes of the objects taken out, the denominator of the write amplification.</summary>
    public long BytesIn { get; init; }

    /// <summary>The bytes written.</summary>
    public long BytesOut { get; init; }

    /// <summary>
    /// How many times the change was worked out: once, and once more for each concurrent commit that
    /// took one of its objects first; none when its filter could match no row.
    /// </summary>
    public int Attempts { get; init; }
}

/// <summary>
/// Deletes or updates rows by marking them in the objects that hold them, or by rewriting those
/// objects. A mark costs the rows' positions, a few bytes in the object's entry, whatever the
/// object's size; a rewrite costs the object, and is taken where it is cheap or where the marks
/// would weigh: a small object, or one whose deleted rows would pass an eighth of its rows.
/// </summary>
/// <remarks>
/// <para>
/// An object whose summaries refute the filter is not opened, and one whose own count finds no row
/// is not touched; one every live row of which goes is removed without a read. The rows the filter
/// is not true for -- false, or unknown under a null, since a delete takes only what the filter
/// selects -- stay: in the marked object, whose entry takes its place under the same key, or in the
/// rewritten one, which takes the old one's place in its level. Either way a level above 0 stays
/// key-disjoint, and without a sort key the order holds.
/// </para>
/// <para>
/// An update reads the rows it selects as records, changes them and writes them into new objects
/// of level 0, as an append would, since a changed row may carry another key: without a sort
/// key they follow every other row. One commit replaces everything, so a reader sees all of the
/// change or none of it; when a concurrent commit has taken one of the objects first, the change is
/// worked out again on the version that won, and what the lost attempt wrote is left for vacuum.
/// </para>
/// </remarks>
internal static class DatasetRowChanges
{
    /// <summary>
    /// Takes the rows <paramref name="filter"/> is true for out of the dataset, every row when it is
    /// null, and hands them to the sink <paramref name="start"/> makes, when there is one; commits,
    /// and moves the handle to the version created.
    /// </summary>
    /// <param name="dataset">The dataset.</param>
    /// <param name="filter">The rows to take, checked against the schema; null for all of them.</param>
    /// <param name="start">Makes, for one attempt, the sink the taken rows go to, given the schema they are read as and the position of a row that follows every other; null for a delete.</param>
    /// <param name="cancellationToken">Cancels the reads, the writes and the commit.</param>
    /// <exception cref="ObjectStoreException">Concurrent commits took an object first on every attempt.</exception>
    internal static ValueTask<RowChangeResult> RunAsync(
        VortexDataset dataset, VortexExpr? filter, Func<DatasetSchema, long, ChangedRows>? start, CancellationToken cancellationToken) =>
        RunAsync(dataset, filter, start, null, cancellationToken);

    /// <summary>
    /// Whether <paramref name="pruner"/>'s filter selects every row of <paramref name="held"/>: by its summaries, or by its
    /// partition, whose column's values there it selects whole.
    /// </summary>
    private static bool Covers(SummaryPruner pruner, DatasetSchema schema, in PositionedObject held) =>
        pruner.MustMatch(held.Entry.Summaries.Columns, held.Entry.PhysicalRows)
        || (schema.Cut is { } cut && held.TreeKey.Length > VortexDataset.UidBytes
            && cut.Bounds(VortexDataset.OrderOf(held.TreeKey).Span) is { } partition
            && pruner.MustMatch(partition, held.Entry.PhysicalRows));

    /// <summary>
    /// Takes out of the dataset every object whose rows <paramref name="filter"/> is true for, as the bounds its entry
    /// states prove, and no other: an expiry, which opens no object and rewrites none. The rows of an object it does
    /// not cover whole stay.
    /// </summary>
    /// <param name="dataset">The dataset.</param>
    /// <param name="filter">The rows to take, checked against the schema; null for all of them.</param>
    /// <param name="cancellationToken">Cancels the walk and the commit.</param>
    /// <exception cref="ObjectStoreException">Concurrent commits took an object first on every attempt.</exception>
    internal static ValueTask<RowChangeResult> ExpireAsync(VortexDataset dataset, VortexExpr? filter, CancellationToken cancellationToken) =>
        RunAsync(dataset, filter, null, null, cancellationToken, whole: true);

    /// <summary>
    /// <see cref="RunAsync(VortexDataset, VortexExpr?, Func{DatasetSchema, long, ChangedRows}?, CancellationToken)"/>,
    /// for a change that takes the source ranges <paramref name="consumed"/> into account: committed
    /// even when it takes no row, so that the ranges are counted, and given up when another commit
    /// counted them first.
    /// </summary>
    /// <remarks>With <paramref name="whole"/>, an expiry's: the objects the filter covers whole alone, none opened.</remarks>
    /// <exception cref="SourceOffsetConflictException">A range does not start where the dataset counts its source up to.</exception>
    internal static async ValueTask<RowChangeResult> RunAsync(
        VortexDataset dataset,
        VortexExpr? filter,
        Func<DatasetSchema, long, ChangedRows>? start,
        IReadOnlyList<SourceRange>? consumed,
        CancellationToken cancellationToken,
        bool whole = false)
    {
        CommitKind kind = start is null ? CommitKind.Delete : CommitKind.Update;
        int attempts = Math.Max(dataset.Options.MaxAttempts, 1);
        int doublings = 0;
        for (int attempt = 1; attempt <= attempts; attempt++)
        {
            DatasetSnapshot version = dataset.Snapshot;

            // A read of the version until the attempt ends: the objects a commit retires meanwhile stay open for it.
            using VortexDataset.ReadScope reading = dataset.Reading(version.Version);
            ChangedRows? changed = start?.Invoke(version.Schema, await dataset.EndAsync(cancellationToken).ConfigureAwait(false));
            List<(int Level, ReadOnlyMemory<byte> Key)> inputs = [];
            List<ObjectEntry> expected = [];
            List<(int Level, ReadOnlyMemory<byte> Key, ObjectEntry Entry)> outputs = [];
            DateTimeOffset? firstPut = null;
            long? generation = null;
            long rows = 0;
            long bytesIn = 0;
            long bytesOut = 0;
            long marked = 0;
            try
            {
                SummaryPruner? pruner = filter is null ? null : new SummaryPruner(filter);
                List<PositionedObject> touched = [];

                // The objects a read of the filter would open: judged by their keys and by where the values it asks lie too, which
                // tell of an identifier what no bound does. An expiry takes objects by their bounds alone, and reads nothing.
                DatasetScanBuilder? finds = filter is null || whole
                    ? null
                    : new DatasetScanBuilder(dataset, version).Where(filter).Project(changed is null ? FieldMask.Empty : FieldMask.All);
                await foreach (PositionedObject held in (finds is null
                    ? version.WalkAsync(pruner, 0, long.MaxValue, null, cancellationToken)
                    : finds.MayHoldAsync(cancellationToken)).ConfigureAwait(false))
                {
                    touched.Add(held);
                }

                Change[] changes = await ChangesAsync(dataset, version, touched, pruner, filter, finds, changed, whole, doublings, cancellationToken)
                    .ConfigureAwait(false);
                for (int o = 0; o < touched.Count; o++)
                {
                    PositionedObject held = touched[o];
                    Change change = changes[o];
                    if (change.Taken == 0)
                    {
                        continue;
                    }

                    rows += change.Taken;
                    ReadOnlyMemory<byte> key = held.TreeKey.ToArray();
                    inputs.Add((held.Level, key));
                    expected.Add(held.Entry);
                    if (change.Marked is { } entry)
                    {
                        // The same object under the same key, its entry naming the rows gone.
                        outputs.Add((held.Level, key, entry));
                        marked++;
                        continue;
                    }

                    bytesIn += held.Entry.Bytes;
                    if (change.Rewritten is { } kept)
                    {
                        outputs.Add((held.Level, kept.Key, kept.Entry));
                        bytesOut += kept.Entry.Bytes;
                        firstPut = DatasetOperation.Earlier(firstPut, kept.StartedAt);
                        generation = DatasetOperation.Lower(generation, kept.KeyGeneration);
                    }
                }

                if (changed is not null)
                {
                    foreach (WrittenObject written in await changed.FinishAsync(cancellationToken).ConfigureAwait(false))
                    {
                        outputs.Add((0, written.Key, written.Entry));
                        bytesOut += written.Entry.Bytes;
                        firstPut = DatasetOperation.Earlier(firstPut, written.StartedAt);
                        generation = DatasetOperation.Lower(generation, written.KeyGeneration);
                    }
                }
            }
            catch (ObjectPastBoundException) when (doublings < ObjectBound.MostDoublings)
            {
                // An object kept ran past the bound its put announced: the change starts again under one twice
                // as large, which no other writer caused, so it takes no attempt. What it wrote is left for vacuum.
                if (changed is not null)
                {
                    await changed.AbandonAsync().ConfigureAwait(false);
                }

                doublings++;
                attempt--;
                continue;
            }
            catch
            {
                if (changed is not null)
                {
                    await changed.AbandonAsync().ConfigureAwait(false);
                }

                throw;
            }

            if (inputs.Count == 0 && consumed is null)
            {
                return new RowChangeResult { Version = version.Version, Outcome = OperationOutcome.AlreadyThere, Attempts = attempt };
            }

            if (inputs.Count == 0)
            {
                // No row to take, and ranges to count all the same.
                CommitResult counting = await dataset.CommitAsync([], kind, consumed, null, cancellationToken).ConfigureAwait(false);
                return new RowChangeResult
                {
                    Version = counting.Version,
                    Outcome = counting.Counted ? OperationOutcome.AlreadyThere : OperationOutcome.Applied,
                    Attempts = attempt,
                };
            }

            CommitResult commit = await dataset
                .CommitAsync(
                    [new DatasetOperation.ReplaceObjects(inputs, outputs) { Expected = expected, FirstPutAt = firstPut, KeyGeneration = generation }],
                    kind,
                    consumed,
                    null,
                    cancellationToken)
                .ConfigureAwait(false);
            if (commit.Counted)
            {
                // Another commit counted the ranges first: this change is not to be applied, and what
                // it wrote is left for vacuum.
                return new RowChangeResult { Version = commit.Version, Outcome = OperationOutcome.AlreadyThere, Attempts = attempt };
            }

            if (commit.Outcomes[0] == OperationOutcome.Applied)
            {
                if (outputs.Count > marked)
                {
                    await dataset.CompactInlineAsync(cancellationToken).ConfigureAwait(false);
                }

                return new RowChangeResult
                {
                    Version = commit.Version,
                    Outcome = OperationOutcome.Applied,
                    Rows = rows,
                    ObjectsIn = inputs.Count - marked,
                    ObjectsOut = outputs.Count - marked,
                    ObjectsMarked = marked,
                    BytesIn = bytesIn,
                    BytesOut = bytesOut,
                    Attempts = attempt,
                };
            }
        }

        throw new ObjectStoreException(
            $"The change lost {attempts} times to commits that rewrote the objects it read; a coordinator " +
            "that serialises the dataset's writers is the answer to contention, not more attempts.");
    }

    /// <summary>
    /// The change of each object of <paramref name="touched"/>, in its order. An object whose summaries prove every row
    /// selected goes whole, unopened, when no sink wants its rows: bounds only loosen under marks, so its live rows are
    /// selected too. So does an object whose partition the filter covers whole, every value its column takes there
    /// selected: the days before an instant under a partition by day, whatever the object holds. The others are read,
    /// marked or rewritten (<see cref="RewriteAsync"/>): one after another when a sink takes their rows, in the order it
    /// writes them, their matching rows counted side by side ahead of it; otherwise side by side. Either way as many at once
    /// as the session's lanes and the jobs' memory admit, a lane reckoned at an object's bytes held while it is rewritten,
    /// where a delete over eight objects rewrote them one by one.
    /// The objects are opened ahead of their turn, as many at once as the session reads (<see cref="ObjectOpener"/>):
    /// most of them hold no row of an identifier no index tells of, and cost their open.
    /// </summary>
    private static async ValueTask<Change[]> ChangesAsync(
        VortexDataset dataset,
        DatasetSnapshot version,
        List<PositionedObject> touched,
        SummaryPruner? pruner,
        VortexExpr? filter,
        DatasetScanBuilder? finds,
        ChangedRows? changed,
        bool whole,
        int doublings,
        CancellationToken cancellationToken)
    {
        Change[] changes = new Change[touched.Count];
        List<int> read = [];
        for (int o = 0; o < touched.Count; o++)
        {
            PositionedObject held = touched[o];
            if (changed is null && (pruner is null ? whole : Covers(pruner, version.Schema, held)))
            {
                changes[o] = new Change(held.Entry.Rows, null, null);
            }
            else if (whole)
            {
                changes[o] = new Change(0, null, null);
            }
            else
            {
                read.Add(o);
            }
        }

        if (read.Count <= 1)
        {
            foreach (int o in read)
            {
                changes[o] = await RewriteAsync(dataset, version, touched[o], null, filter, finds, changed, null, doublings, cancellationToken).ConfigureAwait(false);
            }

            return changes;
        }

        // A lane holds the object it rewrites, at most as much as the store takes in one request, a window of its rows
        // decoded besides; the first is admitted whatever the budget grants.
        using Aggregating.QueryMemory memory = new Aggregating.QueryMemory(Vorticity.QueryMemoryBudget.JobsOf(dataset.Session));
        List<PlannedOpen> order = new List<PlannedOpen>(read.Count);
        long largest = 0;
        foreach (int o in read)
        {
            order.Add(new PlannedOpen(touched[o], Rows: true, Reads: false));
            largest = Math.Max(largest, touched[o].Entry.Bytes);
        }

        long perLane = Math.Min(largest, dataset.Options.StreamedObjectBytes) + Math.Min(largest, File.VortexReadOptions.DefaultVariantSliceBytes);
        memory.TryGrow(perLane);
        ObjectOpener? opener = ObjectOpener.Start(dataset, version, memory, null, cancellationToken);
        try
        {
            opener?.Plan(order);
            int most = Math.Min(dataset.Session.Degree, read.Count);
            int admitted = 1;
            while (admitted < most && memory.TryGrow(perLane))
            {
                admitted++;
            }

            if (changed is not null)
            {
                await InOrderAsync(admitted).ConfigureAwait(false);
                return changes;
            }

            // The caller and lanes of the session's free, as many as the memory admitted at most.
            await Execution.Lanes.ForAsync(
                dataset.Session.Lanes, read.Count, admitted,
                async (i, token) =>
                {
                    int o = read[i];
                    changes[o] = await RewriteAsync(dataset, version, touched[o], opener, filter, finds, null, null, doublings, token).ConfigureAwait(false);
                },
                cancellationToken).ConfigureAwait(false);
            return changes;
        }
        finally
        {
            if (opener is not null)
            {
                await opener.DisposeAsync().ConfigureAwait(false);
            }
        }

        // The objects whose rows a sink takes, in their order, their matching rows counted ahead, a lane each: most objects of
        // a filter no index tells of hold none, and each was opened, counted and closed before the next one's turn.
        async ValueTask InOrderAsync(int atOnce)
        {
            Ahead<int, long> counting = new Ahead<int, long>(atOnce, "dataset.update", cancellationToken);
            await using (counting.ConfigureAwait(false))
            {
                for (int next = 0; next < read.Count || counting.Count > 0;)
                {
                    while (next < read.Count && counting.HasRoom)
                    {
                        PositionedObject held = touched[read[next]];
                        counting.Begin(read[next++], new ValueTask<long>(MatchedAsync(held, counting.Token)));
                    }

                    (int o, long matched) = await counting.NextAsync().ConfigureAwait(false);
                    changes[o] = matched == 0
                        ? new Change(0, null, null)
                        : await RewriteAsync(dataset, version, touched[o], null, filter, finds, changed, matched, doublings, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        async Task<long> MatchedAsync(PositionedObject held, CancellationToken token)
        {
            long matched = 0;
            ObjectLease lease = await RentAsync(version, held, opener, token).ConfigureAwait(false);
            await using (lease.ConfigureAwait(false))
            {
                await Execution.Lanes.RunHeldAsync(
                    dataset.Session.Lanes,
                    async () => (matched, _, _) = await MatchedInAsync(version, held, lease.File, filter, finds, null, token).ConfigureAwait(false),
                    token).ConfigureAwait(false);
            }

            return matched;
        }
    }

    /// <summary>The object <paramref name="held"/>, opened ahead of its turn by <paramref name="opener"/> or here.</summary>
    private static async ValueTask<ObjectLease> RentAsync(
        DatasetSnapshot version, PositionedObject held, ObjectOpener? opener, CancellationToken cancellationToken)
    {
        Task<ObjectLease>? opened = opener?.TakeAsync(held.Entry);
        return opened is not null
            ? await opened.ConfigureAwait(false)
            : await version.RentAsync(held.Entry, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The rows of an object the filter takes, with what tells them: the object's columns when they are not the version's, and
    /// the blocks the indexes the walk read leave. Those <paramref name="known"/> says when they are counted already.
    /// </summary>
    private static async ValueTask<(long Matched, ObjectColumns? Columns, Granules? Granules)> MatchedInAsync(
        DatasetSnapshot version, PositionedObject held, VortexFile file, VortexExpr? filter, DatasetScanBuilder? finds, long? known, CancellationToken cancellationToken)
    {
        ObjectColumns? columns = version.Schema.ColumnsOf(file.DType, held.Entry.Key);

        // The blocks the indexes the walk read leave, of an object of the version's own columns, which they name by place.
        Granules? granules = columns is null && finds?.GranulesOf(file, held.Entry) is { } blocks
            ? new Granules(blocks, await finds.EveryChunkAsync(file, held, cancellationToken).ConfigureAwait(false))
            : null;
        long matched = known ?? (granules is null
            ? await CountAsync(file, held, columns, filter, cancellationToken).ConfigureAwait(false)
            : await CountInAsync(file, held, filter, granules, cancellationToken).ConfigureAwait(false));
        return (matched, columns, granules);
    }

    /// <summary>
    /// Takes an object's matching rows: none when its count finds none; the whole object without a
    /// read when every live row matches and no sink wants them; the rows marked in its entry when
    /// marks are what the object can take; and otherwise one pass over its live rows that writes the
    /// others into a new object. The matching rows go to the sink either way. Those <paramref name="known"/> says are not
    /// counted again.
    /// </summary>
    private static async ValueTask<Change> RewriteAsync(
        VortexDataset dataset,
        DatasetSnapshot version,
        PositionedObject held,
        ObjectOpener? opener,
        VortexExpr? filter,
        DatasetScanBuilder? finds,
        ChangedRows? changed,
        long? known,
        int doublings,
        CancellationToken cancellationToken)
    {
        ObjectLease lease = await RentAsync(version, held, opener, cancellationToken).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            return await Execution.HeldLane.StepAsync(
                dataset.Session.Lanes,
                () => RewriteOnLaneAsync(dataset, version, held, lease.File, filter, finds, changed, known, doublings, cancellationToken),
                cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary><see cref="RewriteAsync"/> once the object is open, its count, its marks or its new object made on the flow's lane.</summary>
    private static async ValueTask<Change> RewriteOnLaneAsync(
        VortexDataset dataset,
        DatasetSnapshot version,
        PositionedObject held,
        VortexFile file,
        VortexExpr? filter,
        DatasetScanBuilder? finds,
        ChangedRows? changed,
        long? known,
        int doublings,
        CancellationToken cancellationToken)
    {
        (long matched, ObjectColumns? columns, Granules? granules) = await MatchedInAsync(version, held, file, filter, finds, known, cancellationToken).ConfigureAwait(false);
        if (matched == 0 || (matched == held.Entry.Rows && changed is null))
        {
            return new Change(matched, null, null);
        }

        if (matched < held.Entry.Rows && MayMark(dataset.Options, held.Entry, matched))
        {
            // Marked at once when the rows fit the vector's bound even as a run each; otherwise
            // their positions are found first, since rows a range takes lie in a few runs, and
            // only then handed to the sink, which a rewrite would hand them to instead.
            // The rows marked are counted too, by the columns the object counts, for an object whose counts answer for
            // the version's columns and whose rows deleted before are counted already: a question subtracts them.
            bool fits = FitsAtWorst(dataset.Options, held.Entry, matched);
            IReadOnlyList<(int Field, ColumnCounts Counts)>? counted = columns is null && (!held.Entry.HasDeletions || held.Entry.HasNegatives)
                ? await dataset.ReadEveryCountsAsync(held.Entry, cancellationToken).ConfigureAwait(false)
                : null;
            (DeletionVector deletions, DeletedCounts? negatives) = await MarkAsync(
                file, held, columns, filter, granules, fits ? changed : null, fits || changed is null ? counted : null, cancellationToken).ConfigureAwait(false);
            if (fits || deletions.EncodedBytes <= dataset.Options.MarkedVectorBytesOf(held.Entry.Bytes))
            {
                if (!fits && changed is not null)
                {
                    (deletions, negatives) = await MarkAsync(file, held, columns, filter, granules, changed, counted, cancellationToken).ConfigureAwait(false);
                }

                if (deletions.Count - held.Entry.Deletions.Count != matched)
                {
                    throw new DatasetIntegrityException(
                        $"'{held.Entry.Key}' marked {deletions.Count - held.Entry.Deletions.Count} rows where its count took {matched}: " +
                        "a delete that loses or doubles rows is the one failure it must not have.");
                }

                // Under an erasure delay the entry says when its oldest mark was made, which the
                // planner purges it by.
                ObjectEntry marked = held.Entry.WithDeletions(deletions);
                if (negatives is not null && held.Entry.HasNegatives)
                {
                    negatives = await held.Entry.NegativesAsync(version.Pages, cancellationToken).ConfigureAwait(false) is { } earlier
                        ? DeletedCounts.Merge(earlier, negatives)
                        : null;
                }

                if (negatives is not null)
                {
                    marked = marked.WithNegatives(negatives);
                }

                return new Change(
                    matched,
                    null,
                    dataset.Options.ErasureDelay is null ? marked : marked.WithMarkedAt(dataset.Options.TimeProvider.GetUtcNow().ToUnixTimeSeconds()));
            }
        }

        // Written in the version's schema, which an object of an earlier one is read as. The rows
        // kept are the object's own in its own order, the key's, so that the object keeps a sparse
        // index and blocks over them. They are some of its rows, which bound what the store sizes
        // the parts of the object from.
        DatasetSchema schema = version.Schema;
        SortKey? key = schema.Keyed ? schema.Tree : null;
        ObjectOutput? draft = matched < held.Entry.Rows
            ? dataset.StartObjectUnder(
                schema, inKeyOrder: true, contents: key is not null,
                byteBound: ObjectBound.Of(held.Entry.Bytes, doublings, dataset.Options.BoundOutPerIn))
            : null;
        SortedRows? sorted = key is null || draft is null
            ? null
            : new SortedRows(key, Math.Min(schema.Layout!.Layout.Prefix, schema.Layout.Components.Count), skip: schema.Partitioned ? 1 : 0);
        try
        {
            long kept = await SplitAsync(file, held.Entry, columns, filter, draft?.Writer, key, sorted, changed, cancellationToken).ConfigureAwait(false);
            if (draft is null)
            {
                return new Change(matched, null, null);
            }

            if (kept != held.Entry.Rows - matched)
            {
                throw new DatasetIntegrityException(
                    $"'{held.Entry.Key}' kept {kept} of its {held.Entry.Rows} rows where its count took {matched}: " +
                    "a rewrite that loses or doubles rows is the one failure it must not have.");
            }

            // The object keeps the keys of its first and last kept rows, or, without a key, the old one's partition and
            // position, so that it is read where the old one was; and when the old one's rows arrived.
            ObjectOutput sealing = draft;
            draft = null;
            sealing.Keys = sorted?.Bounds;
            sealing.Partition = !schema.Keyed && schema.Partitioned ? held.TreeKey.Span[..^(VortexDataset.UidBytes + sizeof(long))].ToArray() : null;
            sealing.Arrival = held.Entry.Arrival;
            await using (sealing.Writer.ConfigureAwait(false))
            {
                sorted?.Finish(sealing.Writer);
                await sealing.Writer.CompleteAsync(cancellationToken).ConfigureAwait(false);
            }

            long position = !schema.Keyed ? VortexDataset.PositionAt(held.TreeKey.Span) : held.FirstRow;
            return new Change(matched, await dataset.SealAsync(sealing, kept, position, cancellationToken).ConfigureAwait(false), null);
        }
        catch
        {
            if (draft is not null)
            {
                await draft.DisposeAsync().ConfigureAwait(false);
            }

            throw;
        }
    }

    /// <summary>
    /// Whether an object may take <paramref name="matched"/> more deleted rows as marks rather than a
    /// rewrite: it is large enough for a rewrite to cost more than the marks' reads, and its deleted
    /// rows stay under a share of its rows, which a read skips over and the store keeps. Its vector
    /// has a bound too, which <see cref="FitsAtWorst"/> or the vector itself settles.
    /// </summary>
    private static bool MayMark(DatasetOptions options, ObjectEntry entry, long matched) =>
        entry.Bytes >= options.MarkedObjectBytes
        && (entry.DeletedRows + matched) * Math.Max(options.MarkedShare, 1) <= entry.PhysicalRows;

    /// <summary>
    /// Whether an object's marks stay under the bound that keeps its entry a small part of a tree page
    /// even when each of the <paramref name="matched"/> rows is a run of its own: settled before a
    /// position is read.
    /// </summary>
    private static bool FitsAtWorst(DatasetOptions options, ObjectEntry entry, long matched)
    {
        int varint = TreePage.VarintBytes((ulong)entry.PhysicalRows);
        long held = entry.VectorBytes;
        return held + (matched * 2 * varint) <= options.MarkedVectorBytesOf(entry.Bytes);
    }

    /// <summary>
    /// The object's deletion vector with its matching live rows added, found by the object's own
    /// scan under the filter and read at their positions; the matching rows go to the sink too.
    /// </summary>
    /// <remarks>
    /// A batch's matching rows are its selection less the rows deleted already, both taken a word at
    /// a time, and are added as the runs they form, which carry on from one batch to the next: the
    /// cost is the batches' words and the runs, not the rows.
    /// </remarks>
    private static async ValueTask<(DeletionVector Deletions, DeletedCounts? Negatives)> MarkAsync(
        VortexFile file,
        PositionedObject held,
        ObjectColumns? columns,
        VortexExpr? filter,
        Granules? granules,
        ChangedRows? changed,
        IReadOnlyList<(int Field, ColumnCounts Counts)>? counted,
        CancellationToken cancellationToken)
    {
        DeletionVector deletions = held.Entry.Deletions;
        List<long> starts = [];
        List<long> ends = [];
        Block<ulong> live = default;

        // Read whole for a sink, else the columns the counts of the rows marked count by and sum.
        int[]? read = changed is null && counted is not null ? DeletedCounts.Builder.ColumnsRead(counted) : null;
        DeletedCounts.Builder? negatives = counted is null ? null : new DeletedCounts.Builder(file.DType, counted, read);
        try
        {
            await foreach (RecordBatch batch in MatchingAsync(file, columns, filter, granules, whole: changed is not null, read, cancellationToken)
                .WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                int count = batch.RowCount;
                if (count == 0)
                {
                    continue;
                }

                // The rows the filter kept that no earlier delete took.
                int words = (count + 63) >> 6;
                Blocks.Ensure(ref live, words);
                Span<ulong> taken = live.AsSpan(0, words);
                deletions.Live(batch.StartRow, count, taken);
                ReadOnlySpan<ulong> selection = batch.SelectionWords;
                int matching = 0;
                for (int word = 0; word < words; word++)
                {
                    if (!selection.IsEmpty)
                    {
                        taken[word] &= selection[word];
                    }

                    matching += BitOperations.PopCount(taken[word]);
                }

                if (matching == 0)
                {
                    continue;
                }

                Runs(taken, count, batch.StartRow, starts, ends);
                negatives?.Add(batch, taken);
                if (changed is not null)
                {
                    VortexBuffer buffer = batch.Arena.AllocateUninitialized(words * sizeof(ulong), 64, out Span<byte> raw);
                    taken.CopyTo(MemoryMarshal.Cast<byte, ulong>(raw));
                    batch.Select(buffer, matching);
                    await changed.TakeAsync(batch, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            Blocks.Return(live);
        }

        return (deletions.WithRuns(CollectionsMarshal.AsSpan(starts), CollectionsMarshal.AsSpan(ends)), negatives?.Finish());
    }

    /// <summary>
    /// The runs of set bits among the first <paramref name="rows"/> of <paramref name="bits"/>, as
    /// rows from <paramref name="start"/>, added to <paramref name="starts"/> and
    /// <paramref name="ends"/>: one that starts where the last added ends extends it.
    /// </summary>
    private static void Runs(ReadOnlySpan<ulong> bits, int rows, long start, List<long> starts, List<long> ends)
    {
        int row = 0;
        while (row < rows)
        {
            int first = NextBit(bits, row, set: true, rows);
            if (first >= rows)
            {
                return;
            }

            int past = NextBit(bits, first, set: false, rows);
            if (ends.Count > 0 && ends[^1] == start + first)
            {
                ends[^1] = start + past;
            }
            else
            {
                starts.Add(start + first);
                ends.Add(start + past);
            }

            row = past;
        }
    }

    /// <summary>The first bit at or after <paramref name="from"/> that is set, or clear without <paramref name="set"/>; <paramref name="rows"/> when none is.</summary>
    private static int NextBit(ReadOnlySpan<ulong> bits, int from, bool set, int rows)
    {
        for (int word = from >> 6; word < bits.Length; word++)
        {
            ulong value = (set ? bits[word] : ~bits[word]) & (word == from >> 6 ? ulong.MaxValue << (from & 63) : ulong.MaxValue);
            if (value != 0)
            {
                return Math.Min((word << 6) + BitOperations.TrailingZeroCount(value), rows);
            }
        }

        return rows;
    }

    /// <summary>
    /// An object's rows under the filter, at their positions: its own scan without compaction, each
    /// batch selecting what the filter keeps, reshaped when it was written under another schema.
    /// With <paramref name="whole"/> every column is read, for a sink that writes the rows again;
    /// otherwise only what the filter needs, and of an object of the version's columns those
    /// <paramref name="fields"/> names. Of an object of the version's columns, the blocks of <paramref name="granules"/>
    /// are read alone, when there are some to leave.
    /// </summary>
    private static IAsyncEnumerable<RecordBatch> MatchingAsync(
        VortexFile file, ObjectColumns? columns, VortexExpr? filter, Granules? granules, bool whole, int[]? fields, CancellationToken cancellationToken)
    {
        if (columns is null)
        {
            ScanBuilder scan = file.ScanBuilder().WithCompaction(false).WithEncodings(false, false).WithGranuleMask(granules?.Kept).WithGranules(granules?.Chunks);
            if (filter is not null)
            {
                scan.Where(filter);
            }

            if (!whole && file.DType.Kind == Types.DTypeKind.Struct && file.DType.FieldCount > 0)
            {
                scan.ProjectFields(fields ?? [0]);
            }

            return scan.ExecuteAsync();
        }

        ObjectReadPlan read = columns.Read(filter, whole ? FieldMask.All : FieldMask.Empty);
        ScanBuilder adapted = file.ScanBuilder().ProjectMask(read.Shape.Source).WithEncodings(false, false).WithCompaction(false);
        if (read.Pushed is { } pushed)
        {
            adapted.Where(pushed);
        }

        return read.Fate == FilterFate.None
            ? System.Linq.AsyncEnumerable.Empty<RecordBatch>()
            : ObjectColumns.ReshapeAsync(adapted.ExecuteAsync(), read.Shape, read.Evaluated, 0, compact: false, cancellationToken);
    }

    /// <summary>The blocks of an object its matching rows may lie in, and what its chunks are read by the granule by, when they are.</summary>
    private sealed record Granules(Compute.BlockMask Kept, GranuleGeometry? Chunks);

    /// <summary>What a change did to one object: the rows it took, and the object rewritten without them or the entry marking them.</summary>
    private readonly record struct Change(long Taken, WrittenObject? Rewritten, ObjectEntry? Marked);

    /// <summary>
    /// One pass over an object's rows: the rows the filter is not true for go to
    /// <paramref name="writer"/> and the others to <paramref name="changed"/>, each batch selected
    /// rather than copied. The kept rows' keys under <paramref name="key"/> go to
    /// <paramref name="sorted"/>, the object's sparse index and blocks, when there is one.
    /// </summary>
    /// <returns>The rows written to <paramref name="writer"/>.</returns>
    private static async ValueTask<long> SplitAsync(
        VortexFile file,
        ObjectEntry entry,
        ObjectColumns? columns,
        VortexExpr? filter,
        VortexFileWriter? writer,
        SortKey? key,
        SortedRows? sorted,
        ChangedRows? changed,
        CancellationToken cancellationToken)
    {
        FilterEvaluator? evaluator = filter is null ? null : new FilterEvaluator(filter);
        Block<byte> states = default;
        long kept = 0;
        try
        {
            await foreach (RecordBatch batch in RowsOfAsync(file, entry, columns, cancellationToken)
                .WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                int rows = batch.RowCount;
                if (rows == 0)
                {
                    continue;
                }

                if (evaluator is null)
                {
                    await changed!.TakeAsync(batch, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                Blocks.Ensure(ref states, rows);

                evaluator.Evaluate(batch.Arena, batch.RootIndex, rows, states.AsSpan(0, rows));
                (VortexBuffer keptWords, int keeping) = Words(batch.Arena, states.AsSpan(0, rows), matching: false);
                if (keeping > 0 && writer is not null)
                {
                    if (sorted is not null)
                    {
                        Index(batch, keeping < rows ? keptWords.Span : default, keeping, key!, sorted, writer);
                    }

                    if (keeping < rows)
                    {
                        batch.Select(keptWords, keeping);
                    }

                    await writer.WriteAsync(batch, cancellationToken).ConfigureAwait(false);
                    kept += keeping;
                }

                if (keeping < rows && changed is not null)
                {
                    (VortexBuffer matchedWords, int matching) = Words(batch.Arena, states.AsSpan(0, rows), matching: true);
                    batch.Select(matchedWords, matching);
                    await changed.TakeAsync(batch, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            Blocks.Return(states);
        }

        return kept;
    }

    /// <summary>
    /// Gives <paramref name="sorted"/> the keys of the rows of <paramref name="batch"/> it keeps, every one when
    /// <paramref name="words"/> selects none, and declares the blocks they close before the rows are written.
    /// </summary>
    private static void Index(RecordBatch batch, ReadOnlySpan<byte> words, int keeping, SortKey key, SortedRows sorted, VortexFileWriter writer)
    {
        using RowKeys keys = key.Encode(batch);
        if (words.IsEmpty)
        {
            sorted.Take(new OrderedRows(keys, default, 0), 0, keeping, writer.BlockRows);
        }
        else
        {
            Block<int> kept = Blocks.Rent<int>(keeping);
            try
            {
                Span<int> rows = kept;
                int at = 0;
                ReadOnlySpan<ulong> bits = MemoryMarshal.Cast<byte, ulong>(words);
                for (int word = 0; word < bits.Length && at < keeping; word++)
                {
                    for (ulong w = bits[word]; w != 0 && at < keeping; w &= w - 1)
                    {
                        rows[at++] = (word << 6) + BitOperations.TrailingZeroCount(w);
                    }
                }

                sorted.Take(new OrderedRows(keys, kept, 0), 0, keeping, writer.BlockRows);
            }
            finally
            {
                Blocks.Return(kept);
            }
        }

    }

    /// <summary>
    /// How many of an object's rows the filter takes, every one when there is none: the object's
    /// own count, answered from its statistics when they settle it, or for an object of an earlier
    /// schema the count of what the filter comes to over its columns.
    /// </summary>
    private static async ValueTask<long> CountAsync(
        VortexFile file, PositionedObject held, ObjectColumns? columns, VortexExpr? filter, CancellationToken cancellationToken)
    {
        if (filter is null)
        {
            return held.Entry.Rows;
        }

        VortexExpr counted = filter;
        if (columns is not null)
        {
            ObjectReadPlan read = columns.Read(filter, FieldMask.Empty);
            switch (read.Fate)
            {
                case FilterFate.None:
                    return 0;
                case FilterFate.Every:
                    return held.Entry.Rows;
                case FilterFate.Pushed:
                    counted = read.Pushed!;
                    break;
                default:
                    long rows = 0;
                    ScanBuilder scan = file.ScanBuilder().ProjectMask(read.Shape.Source).WithEncodings(false, false);
                    IAsyncEnumerable<RecordBatch> source = held.Entry.HasDeletions
                        ? LiveRows.WithoutDeletedAsync(scan.WithCompaction(false).ExecuteAsync(), held.Entry.Deletions, compact: true, 0, cancellationToken)
                        : scan.ExecuteAsync();
                    await foreach (RecordBatch batch in ObjectColumns.ReshapeAsync(source, read.Shape, read.Evaluated, 0, compact: false, cancellationToken)
                        .ConfigureAwait(false))
                    {
                        rows += batch.SelectedRows;
                    }

                    return rows;
            }
        }

        // The file's own count, cheapest proof first, the rows already deleted left out.
        ScanBuilder counting = file.ScanBuilder().Where(counted);
        return held.Entry.HasDeletions
            ? await counting.CountExcludingAsync(held.Entry.Deletions, cancellationToken).ConfigureAwait(false)
            : await counting.CountAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// <see cref="CountAsync"/> of an object of the version's columns whose matching rows lie in the blocks of
    /// <paramref name="granules"/>: those alone are read, as the marks of the rows are found.
    /// </summary>
    private static async ValueTask<long> CountInAsync(
        VortexFile file, PositionedObject held, VortexExpr? filter, Granules? granules, CancellationToken cancellationToken)
    {
        (DeletionVector deletions, _) = await MarkAsync(file, held, null, filter, granules, null, null, cancellationToken).ConfigureAwait(false);
        return deletions.Count - held.Entry.Deletions.Count;
    }

    /// <summary>An object's live rows, whole and in order, as the version's columns.</summary>
    private static IAsyncEnumerable<RecordBatch> RowsOfAsync(VortexFile file, ObjectEntry entry, ObjectColumns? columns, CancellationToken cancellationToken)
    {
        if (columns is null)
        {
            return entry.HasDeletions
                ? LiveRows.WithoutDeletedAsync(
                    file.ScanBuilder().WithCompaction(false).WithEncodings(false, false).ExecuteAsync(), entry.Deletions, compact: true, 0, cancellationToken)
                : file.ScanBuilder().ExecuteAsync();
        }

        ObjectReadPlan read = columns.Read(null, FieldMask.All);
        ScanBuilder scan = file.ScanBuilder().ProjectMask(read.Shape.Source).WithEncodings(false, false);
        IAsyncEnumerable<RecordBatch> rows = entry.HasDeletions
            ? LiveRows.WithoutDeletedAsync(scan.WithCompaction(false).ExecuteAsync(), entry.Deletions, compact: true, 0, cancellationToken)
            : scan.ExecuteAsync();
        return ObjectColumns.ReshapeAsync(rows, read.Shape, null, 0, compact: true, cancellationToken);
    }

    /// <summary>
    /// The rows whose state is <see cref="Trilean.True"/>, or with <paramref name="matching"/> false
    /// the others, as selection words in the batch's arena, and how many there are.
    /// </summary>
    private static (VortexBuffer Words, int Count) Words(Arrays.CanonicalArena arena, ReadOnlySpan<byte> states, bool matching)
    {
        VortexBuffer buffer = arena.AllocateUninitialized(((states.Length + 63) >> 6) * sizeof(ulong), 64, out Span<byte> raw);
        int count = Trilean.ToWords(states, Trilean.True, equal: matching, MemoryMarshal.Cast<byte, ulong>(raw));
        return (buffer, count);
    }
}

/// <summary>Where the rows a change takes go, for an update: written again, changed, into new objects.</summary>
internal abstract class ChangedRows
{
    /// <summary>Takes the selected rows of <paramref name="batch"/>, every row when it selects none.</summary>
    internal abstract ValueTask TakeAsync(RecordBatch batch, CancellationToken cancellationToken);

    /// <summary>Seals what is left and returns every object written, each bound for level 0.</summary>
    internal abstract ValueTask<IReadOnlyList<WrittenObject>> FinishAsync(CancellationToken cancellationToken);

    /// <summary>Drops the object being written; what was sealed already is left for vacuum.</summary>
    internal abstract ValueTask AbandonAsync();
}

/// <summary>
/// The rows an update selects, read out of each batch as records, changed, and written as an append
/// writes its rows (<see cref="DatasetWriter"/>): by partition, sorted by the key. A changed row may
/// carry another key or another partition, which is why they go to level 0, as appended rows do.
/// </summary>
/// <typeparam name="TRecord">The record the change is written against; its members cover every column.</typeparam>
internal sealed class ChangedRecords<TRecord> : ChangedRows
    where TRecord : IVortexRecord<TRecord>
{
    private readonly VortexDataset _dataset;
    private readonly DatasetSchema _schema;
    private readonly Func<TRecord, TRecord> _update;
    private readonly RecordBinding _binding;
    private readonly long _firstRow;
    private TRecord[] _rows = [];
    private DatasetWriter? _writer;

    /// <param name="dataset">The dataset the objects are written for.</param>
    /// <param name="schema">The schema the rows are read as and written in.</param>
    /// <param name="update">The change, applied to every row once.</param>
    /// <param name="firstRow">Where the first object's rows go when the dataset has no sort key: after every other row.</param>
    internal ChangedRecords(VortexDataset dataset, DatasetSchema schema, Func<TRecord, TRecord> update, long firstRow)
    {
        _dataset = dataset;
        _schema = schema;
        _update = update;
        _binding = RecordBinding.For<TRecord>(schema.Columns, dataset.Session.Options.Extensions);
        _firstRow = firstRow;
    }

    internal override async ValueTask TakeAsync(RecordBatch batch, CancellationToken cancellationToken)
    {
        (int root, int count) = SelectedRecords.Gather(batch);
        SelectedRecords.Fill(batch, root, 0, count, _binding, ref _rows, projected: false, scratch: null);
        for (int i = 0; i < count; i++)
        {
            _rows[i] = _update(_rows[i]);
        }

        _writer ??= new DatasetWriter(_dataset, _schema, shredded: null);
        await _writer.WriteAsync<TRecord>(_rows.AsSpan(0, count), cancellationToken).ConfigureAwait(false);
    }

    internal override async ValueTask<IReadOnlyList<WrittenObject>> FinishAsync(CancellationToken cancellationToken)
    {
        Release();
        if (_writer is not { } writer)
        {
            return [];
        }

        _writer = null;
        return await writer.FinishAsync(_firstRow, cancellationToken).ConfigureAwait(false);
    }

    internal override async ValueTask AbandonAsync()
    {
        Release();
        if (_writer is { } writer)
        {
            _writer = null;
            await writer.AbandonAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Lets the records go to the collector, with the array they lie in.</summary>
    private void Release() => _rows = [];
}
