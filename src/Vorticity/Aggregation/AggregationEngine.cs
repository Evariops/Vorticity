using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Compute;
using Vorticity.Execution;
using Vorticity.Expressions;
using Vorticity.Layouts;
using Vorticity.Paging;
using Vorticity.Scanning;
using Vorticity.Types;

namespace Vorticity.Aggregating;

/// <summary>
/// Runs the pass of an aggregation: the file statistics when they are the answer, then one pass over the blocks in their
/// encoded form, split into chunk-aligned ranges aggregated concurrently when the scan's degree of parallelism allows. What it
/// folded is then joined and read (<see cref="AggregationPass"/>).
/// </summary>
internal static class AggregationEngine
{
    /// <summary>
    /// Folds the rows of <paramref name="source"/> the scan keeps into the tables of as many lanes as they are worth and the
    /// memory of <paramref name="work"/> has room for; or reads none, when the statistics or the structures have the answer.
    /// </summary>
    /// <param name="source">The rows.</param>
    /// <param name="spec">The scan of them.</param>
    /// <param name="metrics">What the scan counts.</param>
    /// <param name="plan">What to compute.</param>
    /// <param name="work">The query's memory.</param>
    /// <param name="top">The first groups of an order, which each lane keeps alone; null to keep every group.</param>
    /// <param name="exports">Whether the run gives its states rather than its answers.</param>
    /// <param name="cancellationToken">Cancels the pass.</param>
    /// <exception cref="VortexMemoryException">The memory does not hold what never leaves it: the groups of a top, the states of an aggregate that is not written.</exception>
    internal static async ValueTask<AggregationPass> FoldAsync(
        ScanSource source, ScanSpec spec, ScanCounters metrics, AggregationPlan plan, Work work, KeyTop? top, bool exports, CancellationToken cancellationToken)
    {
        IAggregateNode[] aggregates = plan.Aggregates;
        AggregateSlot?[] settled = new AggregateSlot?[aggregates.Length];
        plan.ReadNothingAgain();

        // A run that gives its states rather than its answers (AggregationQuery.Exports) takes none from the file statistics,
        // an answer they give being no state; a count of rows from the structures is one.
        if (!exports && !plan.Grouped && StatisticsView.For(source, spec) is { } statistics)
        {
            for (int i = 0; i < aggregates.Length; i++)
            {
                settled[i] = aggregates[i].Settle(statistics);
            }
        }

        if (!plan.Grouped && OnlyCountsLeft(aggregates, settled))
        {
            // A count reads no column: the terminal answers it from the structures, a pass would
            // decode. A count or an any of filtered rows is the scan's, its filter joined.
            long count = -1;
            AggregateSlot[] answers = new AggregateSlot[aggregates.Length];
            for (int i = 0; i < aggregates.Length; i++)
            {
                if (settled[i] is { } answer)
                {
                    answers[i] = answer;
                    continue;
                }

                RowFilter? filter = aggregates[i].Filter;
                if (filter is null)
                {
                    count = count >= 0 ? count : (await source.Rows.AnswerAsync(spec, LogicalShape.Count, metrics, cancellationToken).ConfigureAwait(false)).Rows;
                    answers[i] = new SettledSlot<long>(count) { CountsRows = true };
                    continue;
                }

                ScanSpec rows = filter.IsNothing ? spec with { MatchesNothing = true } : spec with { Filter = Joined(spec.Filter, filter) };
                answers[i] = aggregates[i].Kind == AggregateKind.Any
                    ? new SettledSlot<bool>((await source.Rows.AnswerAsync(rows, LogicalShape.Any, metrics, cancellationToken).ConfigureAwait(false)).Rows > 0)
                    : new SettledSlot<long>((await source.Rows.AnswerAsync(rows, LogicalShape.Count, metrics, cancellationToken).ConfigureAwait(false)).Rows);
            }

            return new AggregationPass(new AggregationOutcome(plan, answers, null, Blocks.Allocate<int>(1)), source.Session, work);
        }

        (ColumnShape[] columns, int[] inputs) = Columns(plan, settled);
        bool sorted = plan.Keys.Length == 1 && IsSorted(source, plan.Keys[0]);
        KeyFacts? facts = plan.Grouped ? await FactsAsync(source, plan.Keys, cancellationToken).ConfigureAwait(false) : null;
        ScanSpec pass = PassSpec(spec, columns, plan, source.Schema);

        // The blocks the zone maps answer are not read: the pass's mask has them dead, and each
        // partition folds them as its rows reach them.
        ZoneSettling? settling = await ZoneSettling.PlanAsync(source, pass, plan, metrics, cancellationToken).ConfigureAwait(false);
        if (settling is null && source.Rows.SettlesBlocks && ZoneSettling.Applies(pass, plan))
        {
            // A dataset settles each object's blocks as it reads it, those no delete marked a row of, and the rows of the
            // others as before, states or rows: the pass names the aggregation, and its mask is the dataset's.
            pass = pass with { Answering = new StatesAsked(Settles: plan) };
        }

        if (settling is not null)
        {
            pass = settling.Pass(pass);
        }

        // A source that keeps states of some of its rows, a dataset's synopses, answers those as states,
        // for a pass whose every aggregate and key a state answers whole: asked before the rows are cut, so
        // that the cut leaves whole what states answer. The blocks a dataset settles stay asked beside them,
        // for the objects it reads as rows.
        else if (pass.Options.UseSynopses && source.States is not null && StateRequest.Of(plan, settled, top) is { } states)
        {
            pass = pass with { Answering = new StatesAsked(states, Settles: pass.Answering?.Settles) };
        }

        // On several lanes the structures are read once, before the rows are cut, so that the cut
        // shares the live blocks, not the file's: a filter that keeps a few contiguous blocks keeps
        // every lane busy, rather than the one whose rows hold them. The settling read them already.
        int degree = Degree(source, pass);
        if (settling is null && degree > 1 && pass.Take is null && pass.Filter is { } kept && pass.Options.UseStatistics && source is FileScanSource file)
        {
            BlockMask? live = await ZonePruningPlan
                .RefineAsync(file.File, file.File.LayoutTree, FunctionFieldExpr.Ranges(kept), cancellationToken, steps: null, metrics, pass.Options.UseIndexes, Degree(source, pass))
                .ConfigureAwait(false);
            pass = pass with { Analysis = new ScanAnalysis(live) };
        }

        // A file's rows are cut here, at its chunks; another source cuts its own, a dataset at its objects.
        // The first groups met are asked for in the order of the rows, a range after the other.
        bool isFirst = top is { EndsRead: true };
        RowRange[]? ranges = isFirst ? StreamingRanges(source, pass, degree) : Ranges(source, pass, top is { Bounds: true } ? Math.Max(degree, BoundedCuts) : degree)
            ?? (degree > 1 && pass.Take is null && !pass.MatchesNothing && source is not FileScanSource
                ? source.Tasks is { } tasks ? await tasks.PiecesAsync(pass, degree, cancellationToken).ConfigureAwait(false) : null
                : null);

        // Groups that each lie in one section of the rows are folded there, by one lane, and merged with none.
        RowRange[][]? sections = top is null && plan.Grouped && !exports && settling is null && pass is { Answering: null, Take: null, MatchesNothing: false } && !plan.KeepsFrequent && source.Tasks is { } cut
            ? await cut.SectionsAsync(pass, plan.Keys, degree, cancellationToken).ConfigureAwait(false)
            : null;
        int asked = sections is not null ? Math.Min(degree, sections.Length) : ranges is null ? 1 : Math.Min(degree, ranges.Length);
        if (top is { Closed: true, Kept: > KeyTop.MostClosedAlone } && asked == 1)
        {
            top = null;
        }

        int lanes = work.Lanes(asked);
        pass = Batched(pass, work, lanes);

        // Lanes read ahead over a source that copies its reads, the largest split of the layout so many times a lane. A pass on
        // one lane reads ahead too over a store whose read is a round trip, its decode then the caller's, as many splits as the
        // lanes of a wide pass read together: each of its reads waited on the one before.
        bool roundTrips = source.Cost?.ReadsRoundTrips == true;
        bool readsAhead = ranges is not null || roundTrips;
        int ahead = readsAhead ? AheadUnder(work, lanes, source.Cost?.ReadAheadBytes(pass) ?? 0, roundTrips) : 0;

        // A lane's table reads its slots ahead once past its share of a cache: one lane alone has a cache of its own.
        plan.ReadAheadBytes = lanes > 1 ? AggregationPlan.LaneCacheBytes : AggregationPlan.AloneReadAheadBytes;
        long denseRows = plan.NumberWhole && pass is { Filter: null, Rows: null, Take: null, MatchesNothing: false } ? source.Statistics?.RowBound ?? -1 : -1;

        // What the memory does not hold goes to the same packets from every lane, whose groups are then merged a packet at a
        // time; an aggregation without a key has one group, whose distinct values are what is cut.
        PassPackets packets = new PassPackets(work);
        AggregationPartition NewTable() => new AggregationPartition(plan, settled, columns, inputs, sorted, source: source, facts: facts, work: work)
        {
            Top = lanes > 1 && top is { FirstMet: true, EndsRead: false } ? null : top,
            NumbersWhole = plan.NumberWhole && !isFirst,
            Lanes = lanes,
            DenseRows = isFirst ? -1 : denseRows,
            Shared = packets,
        };
        AggregationPartition[] tables = new AggregationPartition[isFirst ? 1 : lanes];
        bool folded = false;
        try
        {
            for (int lane = 0; lane < tables.Length; lane++)
            {
                tables[lane] = NewTable();
                if (top is null && plan.Grouped)
                {
                    tables[lane].MayLay();
                }
            }

            plan.Watch?.Invoke(tables);
            if (sections is not null)
            {
                await RunSectionsAsync(source, pass, metrics, packets.FoldApart(tables[0], sections.Length), sections, lanes, ahead, work, cancellationToken).ConfigureAwait(false);
            }
            else if (ranges is null)
            {
                AggregationPartition only = tables[0];
                if (settling is not null)
                {
                    only.Settle(settling, pass.Rows ?? new RowRange(0, long.MaxValue));
                }

                await RunPartitionAsync(source, readsAhead ? pass with { ReadAhead = ahead } : pass, metrics, only, cancellationToken).ConfigureAwait(false);
            }
            else if (isFirst)
            {
                await RunFirstAsync(source, pass, metrics, tables[0], NewTable, ranges, lanes, settling, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await RunQueueAsync(source, pass, metrics, tables, ranges, settling, ahead, cancellationToken).ConfigureAwait(false);
            }

            foreach (AggregationPartition table in tables)
            {
                await table.FoldsNoMoreAsync(cancellationToken).ConfigureAwait(false);
            }

            folded = true;
            return new AggregationPass(plan, tables, packets, source.Session, work);
        }
        finally
        {
            if (!folded)
            {
                foreach (AggregationPartition? table in tables)
                {
                    table?.Dispose();
                }
            }
        }
    }

    /// <summary>
    /// The splits the lanes of a pass read ahead together, over a store whose read is a round trip: sixteen, what
    /// eight lanes reading two each keep in flight, where fourteen lanes read no faster at four each than at two. One
    /// lane alone, two splits in flight, took 50 s to read 4.6 GB from a store of 5 ms over a link of 10 Gb/s, its
    /// decode 15 s of them; at sixteen, 9.7 s.
    /// </summary>
    internal const int ReadAheadTotal = 16;

    /// <summary>
    /// The bytes the lanes of a pass keep in flight together over a store whose read is a round trip: a link's bandwidth
    /// times its latency, with a margin, 10 Gb/s by 5 ms being 6.25 MB. Splits of 120 KB then keep sixty-four reads in
    /// flight where sixteen leave the latency to bound a scan of rows: the rows holding a flag of the logs, over a store
    /// 5 ms away, waited 2.4 s on 5,472 reads at sixteen; a percentile over 540 M rows took 5.5 s at sixteen and 1.9 s
    /// at sixty-four, with as many reads let in flight, against 1.6 s for the link alone
    /// (<c>vortex-queries --micro paths --design --profile s3</c>).
    /// </summary>
    internal const long ReadAheadTarget = 16L << 20;

    /// <summary>The most splits the lanes of a pass read ahead together, whatever their size.</summary>
    internal const int ReadAheadMost = 64;

    /// <summary>
    /// The splits the lanes of a pass read ahead together over a store whose read is a round trip, each of
    /// <paramref name="splitBytes"/> bytes at most: as many as hold <see cref="ReadAheadTarget"/>, between
    /// <see cref="ReadAheadTotal"/> and <see cref="ReadAheadMost"/>.
    /// </summary>
    internal static int TotalAhead(long splitBytes) =>
        splitBytes <= 0 ? ReadAheadTotal : (int)Math.Clamp(ReadAheadTarget / splitBytes, ReadAheadTotal, ReadAheadMost);

    /// <summary>
    /// The lanes' cuts the rows of a top are read in at least, on fewer lanes too: a range takes the bound those before it set, and
    /// the first is a thirty-second of the rows.
    /// </summary>
    private const int BoundedCuts = 8;

    /// <summary>The splits each of <paramref name="lanes"/> lanes reads ahead: its share of <paramref name="total"/>, two at least.</summary>
    private static int AheadOf(int lanes, int total) => Math.Max(BatchAsyncEnumerator.ReadAheadSplits, total / Math.Max(lanes, 1));

    /// <summary>
    /// The splits of <paramref name="splitBytes"/> bytes each of <paramref name="lanes"/> lanes reads ahead: fewer when they
    /// would hold more than a quarter of the memory together, none at the least, a lane then waiting on each of its reads.
    /// </summary>
    private static int AheadUnder(Work work, int lanes, long splitBytes, bool roundTrips)
    {
        int ahead = AheadOf(lanes, roundTrips ? TotalAhead(splitBytes) : ReadAheadTotal);
        return splitBytes <= 0 ? ahead : (int)Math.Min(ahead, work.Limit / 4 / splitBytes / lanes);
    }

    /// <summary>
    /// The bytes a row of a lane's batch may come to take at once, whatever its table: its scratch, its values decoded, the
    /// states of the group it makes.
    /// </summary>
    private const int RowBytes = 72;

    /// <summary>
    /// The pass under the memory of <paramref name="work"/>, its batches cut so that those of <paramref name="lanes"/> lanes
    /// hold a quarter of it at most: a power of two of rows from 1,024; the scan's own when the memory leaves them room.
    /// </summary>
    internal static ScanSpec Batched(ScanSpec pass, Work work, int lanes)
    {
        pass = pass.Work is null ? pass.Under(work) : pass;
        int asked = pass.Options.BatchRows > 0 ? pass.Options.BatchRows : GroupBatches.Rows;
        long room = work.Limit / 4 / Math.Max(1, lanes) / RowBytes;
        if (room >= asked)
        {
            return pass;
        }

        int rows = (int)Math.Max(1_024, BitOperations.RoundUpToPowerOf2((ulong)Math.Max(1, room)) / 2);
        return rows >= asked ? pass : pass with { Options = pass.Options with { BatchRows = rows } };
    }

    /// <summary>Awaits <paramref name="tasks"/>, cancelling the others through <paramref name="failed"/> once one fails.</summary>
    internal static async Task GuardedAsync(Task[] tasks, CancellationTokenSource failed)
    {
        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch
        {
            await failed.CancelAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// The spec of the pass: the columns it reads, their encoded forms kept and counted as decoded
    /// only when an aggregate expands them, whole blocks with their selection, no key order, and no
    /// row's place read.
    /// </summary>
    internal static ScanSpec PassSpec(ScanSpec spec, ColumnShape[] columns, AggregationPlan plan, VortexSchema schema)
    {
        FieldMaskBuilder mask = new FieldMaskBuilder();
        foreach (ColumnShape column in columns)
        {
            mask.Include(column.Column.FieldPath);
        }

        // The columns the filters of filtered groups read, evaluated on each batch of the pass.
        List<FieldExpr> uses = new List<FieldExpr>(columns.Length);
        foreach (FieldExpr field in plan.Filters.Fields())
        {
            mask.Include(ToolPaths.Resolve(schema, field.Segments ?? field.Path.Split('.'), field.Path));
            uses.Add(field);
        }

        // A variant column every key, input and filter reads through one top-level key is read by
        // those keys alone.
        foreach (ColumnShape column in columns)
        {
            uses.Add(column.Field);
        }

        return spec with
        {
            VariantKeys = Indexes.VariantKeyReads.Of(uses, spec.Filter),

            // A column the keys read through functions alone, which a split whose zones give each function one value
            // takes from them; none for a chosen row, which reads its columns whole.
            ZoneKeys = plan.Chosen.Length == 0 ? Scanning.ZoneKeyReads.Of(uses, spec.Filter) : null,
            Projection = mask.Build(),
            KeepEncodings = true,
            SinkDecodes = true,

            // A chosen row is kept as its place in the source, and so is a run of points, which the batches then have to number.
            PositionsUnread = plan.Chosen.Length == 0 && !plan.Ordered,
            OrderPath = null,
            Descending = false,
            Options = spec.Options with { Compact = false },
        };
    }

    /// <summary>The columns an aggregation reads: the key's, then the inputs of the aggregates left after the statistics.</summary>
    internal static (ColumnShape[] Columns, int[] Inputs) Columns(AggregationPlan plan, AggregateSlot?[] settled)
    {
        List<ColumnShape> columns = [.. plan.Keys];
        int[] inputs = new int[plan.Aggregates.Length];
        for (int i = 0; i < inputs.Length; i++)
        {
            if (settled[i] is not null)
            {
                inputs[i] = AggregationPartition.Settled;
                continue;
            }

            ColumnShape? input = plan.Aggregates[i].Input;
            if (input is null)
            {
                inputs[i] = -1;
                continue;
            }

            int found = columns.FindIndex(known => known.Is(input));
            if (found < 0)
            {
                found = columns.Count;
                columns.Add(input);
            }

            inputs[i] = found;

            // The column an aggregate takes its points in the order of is read beside its input (OrderOf).
            if (plan.Aggregates[i].Order is { } order && !columns.Exists(known => known.Is(order)))
            {
                columns.Add(order);
            }
        }

        return ([.. columns], inputs);
    }

    /// <summary>The column each aggregate takes its points in the order of, among <paramref name="columns"/>; -1 for one of no order.</summary>
    internal static int[] OrderOf(AggregationPlan plan, ColumnShape[] columns)
    {
        int[] orders = new int[plan.Aggregates.Length];
        for (int i = 0; i < orders.Length; i++)
        {
            orders[i] = plan.Aggregates[i].Order is { } order ? Array.FindIndex(columns, known => known.Is(order)) : -1;
        }

        return orders;
    }

    /// <summary>
    /// Whether every answer left is a count the scan's structures give: of every row, and of the rows
    /// of one filter, a count or an any whose conditions are each a predicate true. Several filters
    /// are one pass, rather than a scan each.
    /// </summary>
    private static bool OnlyCountsLeft(IAggregateNode[] aggregates, AggregateSlot?[] settled)
    {
        string? filtered = null;
        for (int i = 0; i < aggregates.Length; i++)
        {
            if (settled[i] is not null)
            {
                continue;
            }

            IAggregateNode aggregate = aggregates[i];
            RowFilter? filter = aggregate.Filter;
            if (filter is null ? aggregate.Kind != AggregateKind.Count : aggregate.Kind is not (AggregateKind.Count or AggregateKind.Any))
            {
                return false;
            }

            if (filter is null || filter.IsNothing)
            {
                continue;
            }

            if (Array.Exists(filter.Conditions, condition => !condition.Holds) || (filtered is not null && !string.Equals(filtered, filter.Key, StringComparison.Ordinal)))
            {
                return false;
            }

            filtered = filter.Key;
        }

        return true;
    }

    /// <summary>The scan's filter and the conditions of a filter that are each a predicate true, joined.</summary>
    private static VortexExpr Joined(VortexExpr? scan, RowFilter filter)
    {
        VortexExpr? joined = scan;
        foreach (RowCondition condition in filter.Conditions)
        {
            joined = joined is null ? condition.Predicate : Expr.Logical(true, joined, condition.Predicate);
        }

        return joined!;
    }

    /// <summary>Whether the statistics say the key column is sorted, so that its rows come in runs of one key.</summary>
    internal static bool IsSorted(ScanSource source, ColumnShape key)
    {
        if (source is not FileScanSource file || !file.File.HasFileStatistics || key.Column.FieldPath.Length != 1 || !file.File.Schema.RootIsStruct
            || key.Field is VariantFieldExpr)
        {
            return false;
        }

        int index = key.Column.FieldPath[0];
        VortexFileStatistics statistics = file.File.Statistics;
        return index < statistics.Count && statistics[index].TryGetIsSorted(out bool sorted) && sorted;
    }

    /// <summary><see cref="Facts"/>, the bounds of a source that reads its structures first, a dataset's.</summary>
    internal static async ValueTask<KeyFacts> FactsAsync(ScanSource source, ColumnShape[] keys, CancellationToken cancellationToken)
    {
        bool[] sorted = new bool[keys.Length];
        KeyBounds?[] bounds = new KeyBounds?[keys.Length];
        for (int k = 0; k < keys.Length; k++)
        {
            sorted[k] = IsSorted(source, keys[k]);
            ColumnShape key = keys[k];
            bounds[k] = !key.Integral || key.Column.FieldPath.Length != 1 || key.Field is VariantFieldExpr
                ? null
                : source.Statistics is { } known ? await known.BoundsAsync(key, cancellationToken).ConfigureAwait(false) : null;
        }

        return new KeyFacts(sorted, bounds, source.Statistics?.RowBound ?? -1);
    }

    /// <summary>What the statistics say of each column of a key: whether it is sorted, and what bounds it.</summary>
    internal static KeyFacts Facts(ScanSource source, ColumnShape[] keys)
    {
        bool[] sorted = new bool[keys.Length];
        KeyBounds?[] bounds = new KeyBounds?[keys.Length];
        for (int k = 0; k < keys.Length; k++)
        {
            sorted[k] = IsSorted(source, keys[k]);
            bounds[k] = Bounds(source, keys[k]);
        }

        return new KeyFacts(sorted, bounds, source.Statistics?.RowBound ?? -1);
    }

    /// <summary>
    /// The smallest and the largest value of an integer column of a key, or of a decimal one read as its
    /// unscaled integers, as the source bounds them without a read: a file's statistics, a dataset's
    /// summaries in hand; what bounds a table of its groups (<see cref="FixedKeys{TValue}"/>).
    /// </summary>
    /// <remarks>A variant's path has none: the variant column's statistics describe the column, not a path in it.</remarks>
    internal static KeyBounds? Bounds(ScanSource source, ColumnShape key) =>
        !key.Integral || key.Column.FieldPath.Length != 1 || key.Field is VariantFieldExpr ? null : source.Statistics?.Bounds(key);

    /// <summary>The smallest and the largest value of an integer column of a key, when <paramref name="file"/>'s statistics hold them exactly.</summary>
    internal static KeyBounds? FileBounds(VortexFile file, ColumnShape key)
    {
        if (key.Kind != StorageKind.Primitive || !key.PType.IsInteger() || !file.HasFileStatistics || key.Field is VariantFieldExpr
            || key.Column.FieldPath.Length != 1 || !file.Schema.RootIsStruct || key.Column.FieldPath[0] >= file.Statistics.Count)
        {
            return null;
        }

        FieldStatistics statistics = file.Statistics[key.Column.FieldPath[0]];
        return key.PType switch
        {
            PType.I8 => Bounds<sbyte>(statistics),
            PType.I16 => Bounds<short>(statistics),
            PType.I32 => Bounds<int>(statistics),
            PType.I64 => Bounds<long>(statistics),
            PType.U8 => Bounds<byte>(statistics),
            PType.U16 => Bounds<ushort>(statistics),
            PType.U32 => Bounds<uint>(statistics),
            _ => Bounds<ulong>(statistics),
        };
    }

    /// <summary>The statistics' extremes, read as the column's own type and widened; an unsigned one past the longs saturated, which no table takes.</summary>
    private static KeyBounds? Bounds<T>(FieldStatistics statistics)
        where T : System.Numerics.IBinaryInteger<T> =>
        statistics.TryGetMin(out T min) && statistics.TryGetMax(out T max) ? new KeyBounds(long.CreateSaturating(min), long.CreateSaturating(max)) : null;

    /// <summary>The lanes a pass may take: the scan's own degree, or its session's.</summary>
    private static int Degree(ScanSource source, ScanSpec spec) =>
        source.Session.DegreeOf(spec.Options.DegreeOfParallelism);

    /// <summary>
    /// The ranges of rows a queue hands its lanes, the largest first: a quarter of a lane's share of
    /// the live rows each, then, once half of them are handed out, a share of what is left that
    /// shrinks down to a block, each cut at the plan's boundaries, a dead block joining the range
    /// before it. Null when the pass runs as one range: a degree of one, a take by position, a
    /// source that is not a file, or live rows too few for two blocks.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The shares are <see cref="LaneCuts"/>'s, which every source cuts its rows by.
    /// </para>
    /// <para>
    /// A range ends where a chunk does, so that no chunk is read twice, and the last ranges shrink
    /// down to a chunk. Cut at a block's end instead, a file read in place balanced its lanes to
    /// within 2 to 15 %, but each range a lane took cost it 0.1 to 0.6 ms more than its rows at
    /// fourteen lanes, for reasons not isolated: no faster on a group by of a million keys, slower
    /// by up to a fifth at a thousand.
    /// </para>
    /// <para>
    /// The live rows are the mask's when the pass has one, so that a filter keeping a few contiguous
    /// blocks shares them among the lanes rather than leaving them to the one whose rows hold them.
    /// </para>
    /// </remarks>
    internal static RowRange[]? Ranges(ScanSource source, ScanSpec spec, int degree)
    {
        if (degree <= 1 || spec.Take is not null || spec.MatchesNothing || source is not FileScanSource file)
        {
            return null;
        }

        LayoutTree tree = file.File.LayoutTree;
        RowRange whole = new RowRange(0, tree.Root.RowCount);
        RowRange rows = spec.Rows is { } asked ? asked.Intersect(whole) : whole;
        long blockRows = SplitPlan.NaturalBatchRows(tree);
        if (rows.IsEmpty || blockRows <= 0)
        {
            return null;
        }

        FieldMask mask = spec.Projection ?? FieldMask.All;
        SplitPlan plan = SplitPlan.Compute(tree, rows, in mask, blockRows);
        BlockMask? live = spec.Analysis?.Live;
        long alive = Live(live, rows);
        if (alive < 2 * blockRows)
        {
            return null;
        }

        LaneCuts cuts = new LaneCuts(rows, alive, degree, blockRows);
        long previous = rows.Start;
        for (int b = 0; b < plan.BoundaryCount; b++)
        {
            long at = plan.BoundaryAt(b);
            if (at <= previous || at >= rows.End)
            {
                continue;
            }

            cuts.Boundary(at, Live(live, new RowRange(previous, at)));
            previous = at;
        }

        return cuts.Finish(Live(live, new RowRange(previous, rows.End)));
    }

    /// <summary>The live rows of <paramref name="rows"/>: every one without a mask.</summary>
    private static long Live(BlockMask? live, RowRange rows)
    {
        if (live is null)
        {
            return rows.Length;
        }

        long count = 0;
        int first = (int)(rows.Start / live.BlockRows);
        int last = (int)((rows.End - 1) / live.BlockRows);
        for (int block = first; block <= last && block < live.BlockCount; block++)
        {
            if (live.IsLive(block))
            {
                count += live.BlockRange(block).Intersect(rows).Length;
            }
        }

        return count;
    }

    /// <summary>
    /// The rows of a pass that streams cut at the plan's boundaries into ranges that double from a
    /// block up to a quarter of a lane's share, or null when it runs as one stream: a degree of
    /// one, a take by position, a source that is not a file, rows of one range. The first range
    /// answers after a block; the later ones are long enough for their merge to cost little against
    /// their rows.
    /// </summary>
    internal static RowRange[]? StreamingRanges(ScanSource source, ScanSpec spec, int degree)
    {
        if (degree <= 1 || spec.Take is not null || spec.MatchesNothing || source is not FileScanSource file)
        {
            return null;
        }

        LayoutTree tree = file.File.LayoutTree;
        RowRange whole = new RowRange(0, tree.Root.RowCount);
        RowRange rows = spec.Rows is { } asked ? asked.Intersect(whole) : whole;
        long blockRows = SplitPlan.NaturalBatchRows(tree);
        if (rows.IsEmpty || blockRows <= 0)
        {
            return null;
        }

        FieldMask mask = spec.Projection ?? FieldMask.All;
        SplitPlan plan = SplitPlan.Compute(tree, rows, in mask, blockRows);
        long most = Math.Max(blockRows, rows.Length / (degree * 4L));
        List<RowRange> parts = [];
        long start = rows.Start;
        long target = blockRows;
        for (int b = 0; b < plan.BoundaryCount; b++)
        {
            long at = plan.BoundaryAt(b);
            if (at > start && at < rows.End && at - start >= target)
            {
                parts.Add(new RowRange(start, at));
                start = at;
                target = Math.Min(target * 2, most);
            }
        }

        parts.Add(new RowRange(start, rows.End));
        return parts.Count > 1 ? [.. parts] : null;
    }

    /// <summary>Folds the rows <paramref name="spec"/> reads into <paramref name="partition"/>.</summary>
    internal static async Task RunPartitionAsync(ScanSource source, ScanSpec spec, ScanCounters metrics, AggregationPartition partition, CancellationToken cancellationToken)
    {
        long started = Stopwatch.GetTimestamp();
        await foreach (RecordBatch batch in source.Rows.BatchesAsync(spec, metrics).WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            await partition.ProcessAsync(batch, cancellationToken).ConfigureAwait(false);
            partition.Crew?.Grow();
            if (partition.IsFull || partition.IsLost)
            {
                break;
            }
        }

        await partition.EndRangeAsync(started, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Folds each of <paramref name="sections"/>, the largest first, into its own table of <paramref name="tables"/>, by one lane from
    /// its first range to its last: a group has no row in another, and is held once.
    /// </summary>
    private static async Task RunSectionsAsync(
        ScanSource source, ScanSpec spec, ScanCounters metrics, RunTables tables, RowRange[][] sections, int lanes, int ahead, Work work, CancellationToken cancellationToken)
    {
        ScanSpec lane = spec with { Options = spec.Options with { DegreeOfParallelism = 1, Prefetch = 0 }, ReadAhead = ahead };
        IAsyncDisposable? opened = source.Tasks?.OpenAhead(spec, Array.FindAll(Array.ConvertAll(sections, static ranges => ranges[0]), static range => !range.IsEmpty), metrics, cancellationToken);
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable openedEnds = (opened ?? NoneOpened.Instance).ConfigureAwait(false);
        await Lanes.ForAsync(
            source.Session.Lanes, sections.Length, lanes,
            async (section, token) =>
            {
                AggregationPartition table = tables.Of(section);
                foreach (RowRange range in sections[section])
                {
                    await RunPartitionAsync(source, lane with { Rows = range }, metrics, table, token).ConfigureAwait(false);
                }

                await table.FoldsNoMoreAsync(token).ConfigureAwait(false);
            },
            cancellationToken,
            work).ConfigureAwait(false);
        metrics.NoteLanes(lanes);
    }

    /// <summary>
    /// Fills <paramref name="table"/> with the groups first met, as many as its query takes: the ranges read side by side, each
    /// into a table of its own, and those tables taken in one after the other, in the order of the rows, until there are as many.
    /// </summary>
    private static async Task RunFirstAsync(
        ScanSource source, ScanSpec spec, ScanCounters metrics, AggregationPartition table, Func<AggregationPartition> newTable, RowRange[] ranges, int lanes,
        ZoneSettling? settling, CancellationToken cancellationToken)
    {
        ScanSpec lane = spec with { Options = spec.Options with { DegreeOfParallelism = 1, Prefetch = 0 } };
        StreamingRanges<AggregationPartition> read = new StreamingRanges<AggregationPartition>(
            ranges,
            lanes,
            source.Session.Lanes,
            async (rows, token) =>
            {
                AggregationPartition range = newTable();
                try
                {
                    if (settling is not null)
                    {
                        range.Settle(settling, rows);
                    }

                    await RunPartitionAsync(source, lane with { Rows = rows }, metrics, range, token).ConfigureAwait(false);
                    return range;
                }
                catch
                {
                    range.Dispose();
                    throw;
                }
            },
            static range => range.Dispose(),
            reads: null,
            cancellationToken);
        await using (read.ConfigureAwait(false))
        {
            while (!table.IsFull && await read.NextAsync().ConfigureAwait(false) is { } range)
            {
                await range.PinAsync(cancellationToken).ConfigureAwait(false);
                table.SharesAside(range);
                await table.MergeAsync(range, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Runs the ranges on a worker per partition, each taking the next range of the queue as it
    /// finishes one and folding it into its partition: a lane on a slow core takes fewer, and no
    /// lane waits on the others while ranges are left.
    /// </summary>
    private static async Task RunQueueAsync(
        ScanSource source, ScanSpec spec, ScanCounters metrics, AggregationPartition[] partitions, RowRange[] ranges, ZoneSettling? settling,
        int ahead, CancellationToken cancellationToken)
    {
        using CancellationTokenSource failed = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        CancellationToken token = failed.Token;

        // The degree is the parallelism: a partition already runs on the pool, and decoding ahead
        // inside each one would put twice the degree's lanes on it. Its reads go ahead of its decode
        // instead, on a source whose read is a round trip: the splits its admission granted.
        // The splits the lanes were granted together go to those that read rows: lanes that answer a dataset's objects
        // from their synopses read none, and two lanes left reading rows among sixteen waited on each of their reads.
        // As many in flight as the lanes were granted, ReadAheadTotal a lane at most.
        // A lane whose ranges are all read gives its share to those still reading: the last long range of a pass read two
        // splits at a time while the others' lay idle.
        int readers = Math.Clamp(ranges.Length, 1, partitions.Length);
        int shared = ahead > 0 ? Math.Max(ahead, Math.Min(ReadAheadTotal, ahead * partitions.Length / readers)) : ahead;
        using ReadAheadPool? pool = shared > 0 && partitions.Length > 1 ? ReadAheadPool.Lend(partitions.Length) : null;
        ScanSpec lane = spec with { Options = spec.Options with { DegreeOfParallelism = 1, Prefetch = 0 }, ReadAhead = ReadAheadPool.Carry(shared, pool) };
        int[] next = [-1];

        // The partitions that read: the first on the caller's flow, which is one of the degree, and each other on a lane of the
        // session's it holds while it reads: as many as are free now, and one more as another work gives its own back, while
        // ranges are left to take. A question and a job together never compute past the session's
        // degree: each partition ran on a task of the pool the degree did not count. A partition no lane came for stays empty.
        GrowingLanes? crew = null;
        int running = 1;
        using GrowingLanes lanes = crew = new GrowingLanes(
            source.Session.Lanes, partitions.Length, ReadAsync,
            () => Volatile.Read(ref next[0]) + 1 < ranges.Length, partitions[0].Work);
        running = lanes.Enter();
        metrics.NoteLanes(running);

        // What the ranges read, opened ahead by the source in the order the lanes take them: the
        // lanes' opens were as many at once as the lanes, each an object's round trips one after the other.
        IAsyncDisposable? opened = source.Tasks?.OpenAhead(spec, ranges, metrics, token);
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable openedEnds = (opened ?? NoneOpened.Instance).ConfigureAwait(false);

        // The segments of one file's ranges, read ahead for all the lanes together: as many windows of rows as the splits they
        // were granted, wherever the lanes come to next.
        SegmentsAhead? reads = pool is null ? null : ReadsAhead(source, spec, ranges, running, ahead * partitions.Length, token);
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable readsEnd = ((IAsyncDisposable?)reads ?? NoneOpened.Instance).ConfigureAwait(false);
        if (pool is not null)
        {
            pool.Reads = reads;
            for (int p = running; p < partitions.Length; p++)
            {
                pool.Finished(shared);
            }
        }

        async Task ReadAsync(int p)
        {
            AggregationPartition partition = partitions[p];
            partition.Crew = crew;
            if (p >= running)
            {
                pool?.Began(shared);
                metrics.NoteLanes(p + 1);
            }

            try
            {
                int at;
                while ((at = Interlocked.Increment(ref next[0])) < ranges.Length)
                {
                    if (settling is not null)
                    {
                        partition.Settle(settling, ranges[at]);
                    }

                    partition.Piece = at;

                    // Past what the ranges before it hold, a row changes nothing of the top.
                    ScanSpec range = partition.Top is { Bounds: true } top && settling is null && lane.Answering is null ? lane with { Filter = top.Bounded(lane.Filter) } : lane;
                    await RunPartitionAsync(source, range with { Rows = ranges[at] }, metrics, partition, token).ConfigureAwait(false);
                }

                pool?.Finished(shared);
            }
            catch
            {
                // One lane's failure stops the others rather than letting them read to the end.
                await failed.CancelAsync().ConfigureAwait(false);
                throw;
            }
        }

        // The caller's lane first, then the others': what it held goes to other work while it waits for them.
        await lanes.BeginAsync().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await Execution.HeldLane.AwaitAsync(new ValueTask(lanes.EndedAsync())).ConfigureAwait(false);
    }

    /// <summary>
    /// The segments <paramref name="lanes"/> lanes at once ask for as they read <paramref name="ranges"/> of
    /// <paramref name="spec"/>, in that order, read ahead for all of them, <paramref name="places"/> windows of rows at most
    /// (<see cref="SegmentsAhead"/>); null for a source of several files, which opens each as its rows come, for a source whose
    /// read is no round trip, and while the blocks the filter leaves are not known, which each lane then finds for its own rows.
    /// </summary>
    internal static SegmentsAhead? ReadsAhead(ScanSource source, ScanSpec spec, RowRange[] ranges, int lanes, int places, CancellationToken cancellationToken) =>
        places > 0 && source is FileScanSource file && spec is { MatchesNothing: false, Take: null, OrderPath: null, Backward: false }
            && (spec.Filter is null || spec.Analysis is not null || !spec.Options.UseStatistics)
            ? file.Builder(spec, new ScanCounters()).ReadsAhead(ranges, lanes, places, spec.Analysis?.Live, pool: null, cancellationToken)
            : null;

    /// <summary>The opens ahead of a source that opens none.</summary>
    private sealed class NoneOpened : IAsyncDisposable
    {
        internal static readonly NoneOpened Instance = new NoneOpened();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
