using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Compute;
using Vorticity.Execution;
using Vorticity.Expressions;
using Vorticity.Keys;
using Vorticity.Layouts;
using Vorticity.Serialization.Schemas;
using Vorticity.Types;
using Vorticity.Types.Numerics;

namespace Vorticity.Scanning;

/// <summary>
/// The terminals of one scan - any, count, smallest, largest - answered without ever building a
/// record batch and within one batch of memory, whatever the file's size.
/// </summary>
/// <remarks>
/// <para>
/// The answer is pushed into the structures, split by split, cheapest proof first: a split the
/// projection mask killed reads nothing, a split the zone maps decide answers from bounds already
/// in memory, and only what is left is decoded, filtered and counted. An exactly covering source is
/// the same loop with the first step already done.
/// </para>
/// <para>
/// One context, one split at a time a lane: a count over the scan's degree of parallelism decodes the
/// splits the zone maps leave undecided on that many lanes, which share the segments they read, and
/// its memory bound is a split a lane; the other terminals run on one lane. Over a source whose read is
/// a round trip, the splits they decode are read ahead of them, beside the lanes (<see cref="ReadsAhead"/>).
/// It reads and decodes exactly as the batch enumerator does, take push-down included, so it cannot count
/// a row the materialized scan would not return.
/// </para>
/// </remarks>
internal sealed partial class TerminalScan
{
    /// <summary>
    /// Whom the pass's blocks are counted for: the question it serves, or its session's budget, whose own account the work
    /// that gives its blocks back itself counts under, since the pass gives every context back before it returns and
    /// delivers a value, not a batch.
    /// </summary>
    internal required Buffers.MemoryAccount Account { get; init; }

    private readonly VortexFile _file;
    private readonly LayoutTree _tree;
    private readonly VortexExpr? _filter;

    /// <summary>Holds what the filter is worth preparing once rather than once per batch.</summary>
    private readonly FilterEvaluator? _evaluator;
    private readonly RowRange _rows;
    private readonly bool _wholeFile;
    private readonly long _cap;
    private readonly FieldMask _mask;
    private readonly RowSelection? _take;
    private readonly bool _prune;
    private readonly bool _indexes;
    private readonly TerminalTiers _tiers;
    private readonly ScanCounters? _metrics;

    /// <summary>The rows a count leaves out whatever the filter says; null for none. Never with a take.</summary>
    private readonly IRowExclusion? _excluded;

    /// <summary>The variant columns a count's filter reads through top-level keys alone, with those keys; null for none.</summary>
    private readonly IReadOnlyDictionary<string, string[]>? _variantKeys;

    /// <summary>The geometry of the chunks the count may read a part of by their granules; null for none.</summary>
    private readonly Indexes.GranuleGeometry? _granules;

    /// <summary>The lanes a count decodes its undecided splits on.</summary>
    private readonly int _degree;

    internal TerminalScan(
        VortexFile file,
        LayoutTree tree,
        VortexExpr? filter,
        RowRange rows,
        bool wholeFile,
        long cap,
        ScanProjection read,
        RowSelection? take,
        bool prune,
        TerminalTiers tiers,
        ScanCounters? metrics,
        bool indexes = true,
        IRowExclusion? excluded = null,
        IReadOnlyDictionary<string, string[]>? variantKeys = null,
        Indexes.GranuleGeometry? granules = null,
        int degree = 1)
    {
        _degree = Math.Max(degree, 1);
        _excluded = excluded;
        _variantKeys = variantKeys;
        _granules = granules;
        _indexes = indexes;
        _file = file;
        _tree = tree;
        _filter = filter;
        _evaluator = filter is null ? null : new FilterEvaluator(filter);
        _rows = rows;
        _wholeFile = wholeFile;
        _cap = cap;
        _mask = read.RootMask;
        _take = take;
        _prune = prune;
        _tiers = tiers;
        _metrics = metrics;
    }

    /// <summary>How many rows the scan would return.</summary>
    /// <param name="cancellationToken">Cancels the reads.</param>
    internal ValueTask<long> CountAsync(CancellationToken cancellationToken) =>
        RunAsync(stopAtFirst: false, cancellationToken);

    /// <summary>Whether the scan would return at least one row.</summary>
    /// <param name="cancellationToken">Cancels the reads.</param>
    internal async ValueTask<bool> AnyAsync(CancellationToken cancellationToken) =>
        await RunAsync(stopAtFirst: true, cancellationToken).ConfigureAwait(false) > 0;

    /// <summary>
    /// What the scan keeps of the file's rows, range by range, as a count plans it and before any data is read: none of a
    /// range outside its rows or whose blocks the structures prune, every row of one inside them that the zone maps prove the
    /// filter true on and no row left out of, some of any other. The plan it holds counts the rows kept later, of every range
    /// (<see cref="CountedAsync"/>) or of some (<see cref="KeptByGroupAsync"/>).
    /// </summary>
    /// <param name="cancellationToken">Cancels the reads.</param>
    /// <exception cref="InvalidOperationException">The scan takes rows by their places, which no range says.</exception>
    internal async ValueTask<KeptRows> JudgeAsync(CancellationToken cancellationToken)
    {
        if (_take is not null)
        {
            throw new InvalidOperationException("A scan that takes rows by their places keeps no range of them.");
        }

        if (_filter is null || _rows.IsEmpty)
        {
            return new KeptRows(_rows, null, null, _excluded, filtered: _filter is not null, kept: _filter is null ? null : 0);
        }

        ZonePruningPlan.PruningPlan pruning = _prune
            ? await ZonePruningPlan
                .PlanAsync(_file, _tree, _filter, cancellationToken, steps: null, _metrics, _indexes, proofs: true)
                .ConfigureAwait(false)
            : default;
        return new KeptRows(_rows, pruning.Live, pruning.Zones, _excluded, filtered: true) { Plan = pruning };
    }

    /// <summary>
    /// <paramref name="judged"/>, a judgment of this scan (<see cref="JudgeAsync"/>), with the rows it keeps counted under the
    /// plan it was judged by, which says the share of the rows of the ranges kept in part it keeps; itself when they are.
    /// </summary>
    /// <param name="judged">The judgment.</param>
    /// <param name="cancellationToken">Cancels the reads.</param>
    internal async ValueTask<KeptRows> CountedAsync(KeptRows judged, CancellationToken cancellationToken) =>
        judged.Counted || !judged.Filtered
            ? judged
            : judged.WithKept(await RunAsync(stopAtFirst: false, cancellationToken, judged.Plan).ConfigureAwait(false));

    /// <summary>
    /// The rows the scan keeps of each group of <paramref name="groupRows"/> rows <paramref name="part"/> names, added to
    /// <paramref name="kept"/>: a count's work under the plan <paramref name="judged"/> was judged by, its splits no wider than
    /// a group, over those groups alone. A split that straddles groups and keeps some of its rows, not all, which no group
    /// can be told its own of, marks each of them -1.
    /// </summary>
    /// <param name="judged">A judgment of this scan (<see cref="JudgeAsync"/>).</param>
    /// <param name="groupRows">The rows of a group.</param>
    /// <param name="part">Whether a group is one whose kept rows are asked.</param>
    /// <param name="kept">A count a group, added to.</param>
    /// <param name="cancellationToken">Cancels the reads.</param>
    internal async ValueTask KeptByGroupAsync(KeptRows judged, long groupRows, Func<int, bool> part, long[] kept, CancellationToken cancellationToken)
    {
        if (_filter is not null && !_rows.IsEmpty)
        {
            await RunAsync(stopAtFirst: false, cancellationToken, judged.Plan, new GroupCounts(groupRows, part, kept, this)).ConfigureAwait(false);
        }
    }

    /// <summary>Where a count by group (<see cref="KeptByGroupAsync"/>) puts each split's rows.</summary>
    private sealed class GroupCounts(long groupRows, Func<int, bool> part, long[] kept, TerminalScan scan)
    {
        internal long GroupRows => groupRows;

        /// <summary>Whether <paramref name="split"/> holds a row of a group asked for.</summary>
        internal bool Wants(RowRange split)
        {
            for (long g = split.Start / groupRows; g * groupRows < split.End; g++)
            {
                if (part((int)g))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// The <paramref name="rows"/> kept of <paramref name="split"/> put to its group, or its groups when it keeps all or
        /// none; a group marked -1 stays so. The lanes of a count call it side by side.
        /// </summary>
        internal void Counted(RowRange split, long rows)
        {
            long first = split.Start / groupRows;
            long last = (split.End - 1) / groupRows;
            long all = first == last ? 0 : split.Length - scan.ExcludedIn(split);
            lock (kept)
            {
                for (long g = first; g <= last; g++)
                {
                    if (rows == 0 || kept[g] < 0)
                    {
                        continue;
                    }

                    RowRange overlap = split.Intersect(new RowRange(g * groupRows, (g + 1) * groupRows));
                    kept[g] = first == last ? kept[g] + rows : rows == all ? kept[g] + overlap.Length - scan.ExcludedIn(overlap) : -1;
                }
            }
        }
    }

    private async ValueTask<long> RunAsync(
        bool stopAtFirst, CancellationToken cancellationToken, ZonePruningPlan.PruningPlan? planned = null, GroupCounts? groups = null)
    {
        if (_filter is null)
        {
            // Without a filter the count is arithmetic: the rows, or the taken rows, which Take
            // already checked against the file and collapsed, less the rows left out.
            return _take is not null ? _take.Count : _rows.Length - ExcludedIn(_rows);
        }

        if (_rows.IsEmpty)
        {
            return 0;
        }

        if (groups is null && await TryExactCountAsync(cancellationToken).ConfigureAwait(false) is long exact)
        {
            return exact;
        }

        SplitPlan plan = SplitPlan.Compute(_tree, _rows, in _mask, groups is null ? _cap : Math.Min(_cap, groups.GroupRows));
        ZonePruningPlan.PruningPlan pruning = planned ?? (_prune
            ? await ZonePruningPlan
                .PlanAsync(_file, _tree, _filter, cancellationToken, steps: null, _metrics, _indexes, proofs: !stopAtFirst)
                .ConfigureAwait(false)
            : default);
        BlockMask? live = pruning.Live;
        ZonePruner? zones = (_tiers & TerminalTiers.FullBlock) != 0 ? pruning.Zones : null;
        _file.AnticipateReads(plan.ShareOf(_file.RowCount, live, _take));

        long total = 0;
        long blockRows = Math.Max(live?.BlockRows ?? SplitPlan.NaturalBatchRows(_tree), 1);
        if (_degree > 1 || !_file.Source.CostsNoRoundTrip)
        {
            return await LanesAsync(plan, live, zones, blockRows, stopAtFirst, groups, cancellationToken).ConfigureAwait(false);
        }

        using LentContext lent = new LentContext(Rent(live));
        ScanContext context = lent.Context;
        // The count reads a chunk by its granules as the batches would: those of the rows it counts that hold a live block.
        context.Granules = _granules is { } geometry ? new Indexes.GranulePlans(geometry, _file, _take, live, _rows, context.GranuleScratch) : null;

        // The filter's variant columns read as a scan reads them: through their shredded keys, or their residuals.
        if (_variantKeys is not null)
        {
            context.VariantKeys = await Indexes.VariantKeyReads.LoadAsync(_file, _variantKeys, cancellationToken).ConfigureAwait(false);
        }

        using ScanSegments held = new ScanSegments(1);
        Decodes decodes = new Decodes(plan, held, blockRows, live);

        // One evaluation window for the whole count, sized for the largest split the plan
        // produces: rented once, so a block costs no allocation.
        int capacity = (int)Math.Min(plan.MaxRows, int.MaxValue);
        Block<byte> states = Blocks.Rent<byte>(Math.Max(capacity, 1));
        try
        {
            SplitCursor cursor = plan.CreateCursor();
            while (cursor.TryNext(out RowRange split))
            {
                if ((_take is not null && !_take.Touches(split)) || groups?.Wants(split) == false)
                {
                    continue;
                }

                _metrics?.AddBlocksPruned(decodes.Pruned.Add(split, _take, live, alive: false));
                if (live is not null && !live.AnyLive(split))
                {
                    continue;
                }

                long blocks = (split.Length + blockRows - 1) / blockRows;
                long rows;
                if (zones is not null && TryProve(zones, split, out long proven))
                {
                    rows = proven;
                    Diagnostics.VortexEventSource.Counted(blocks, 0);
                }
                else
                {
                    Diagnostics.VortexEventSource.Counted(0, blocks);
                    cancellationToken.ThrowIfCancellationRequested();
                    rows = await DecodeAndCountAsync(context, decodes, split, states, cancellationToken)
                        .ConfigureAwait(false);
                }

                total += rows;
                groups?.Counted(split, rows);

                if (stopAtFirst && total > 0)
                {
                    break;
                }
            }
        }
        finally
        {
            Blocks.Return(states);
        }

        return total;
    }

    /// <summary>
    /// The count's loop on <see cref="_degree"/> lanes. The splits the zone maps decide are counted here, as the plan's walk
    /// meets them; those they leave undecided are decoded and counted by lanes of their own, each with its own context, which
    /// take the next window's run of splits in turn and share the segments they read: a segment another lane is reading is
    /// waited for, not read again. The memory bound is a window a lane. A count on one lane decoded every split of a large
    /// file one after the other, whatever the scan's degree.
    /// </summary>
    private async ValueTask<long> LanesAsync(
        SplitPlan plan, BlockMask? live, ZonePruner? zones, long blockRows, bool stopAtFirst, GroupCounts? groups, CancellationToken cancellationToken)
    {
        long total = 0;
        using ScanSegments held = new ScanSegments(Math.Max(_degree, 2));
        Decodes decodes = new Decodes(plan, held, blockRows, live);

        // The undecided splits, their runs of one window, and which of them are counted: blocks of the pool counted in the
        // pass's account, since their number grows with the file's splits (132 000 in a day's object), where a list of
        // them, its runs and its marks were allocated past the governor at every count on lanes.
        Block<RowRange> undecided = default;
        Block<int> runs = default;
        Block<bool> done = default;
        int splits = 0;
        try
        {
            SplitCursor cursor = plan.CreateCursor();
            while (cursor.TryNext(out RowRange split))
            {
                if ((_take is not null && !_take.Touches(split)) || groups?.Wants(split) == false)
                {
                    continue;
                }

                _metrics?.AddBlocksPruned(decodes.Pruned.Add(split, _take, live, alive: false));
                if (live is not null && !live.AnyLive(split))
                {
                    continue;
                }

                long blocks = (split.Length + blockRows - 1) / blockRows;
                if (zones is not null && TryProve(zones, split, out long proven))
                {
                    Diagnostics.VortexEventSource.Counted(blocks, 0);
                    total += proven;
                    groups?.Counted(split, proven);
                    if (stopAtFirst && total > 0)
                    {
                        return total;
                    }

                    continue;
                }

                Diagnostics.VortexEventSource.Counted(0, blocks);
                Append(ref undecided, splits++, split);
            }

            if (splits == 0)
            {
                return total;
            }

            // The filter's variant columns read as a scan reads them, the keys' reads loaded once for every lane.
            Indexes.VariantKeyReads? keys = _variantKeys is null
                ? null
                : await Indexes.VariantKeyReads.LoadAsync(_file, _variantKeys, cancellationToken).ConfigureAwait(false);
            int capacity = (int)Math.Min(plan.MaxRows, int.MaxValue);

            // The undecided splits in runs of one window each: a chunk larger than a split is decoded a window at a time, so a
            // lane takes a whole run and decodes its window once, where lanes taking splits in turn waited for one of them to
            // decode the window they all wanted, then decoded the next one each. The last entry is one past the last split.
            int runCount = 0;
            long window = -1;
            for (int i = 0; i < splits; i++)
            {
                plan.WindowOf(undecided[i].Start, out int lead, out _);
                if (undecided[i].Start - lead != window)
                {
                    window = undecided[i].Start - lead;
                    Append(ref runs, runCount++, i);
                }
            }

            Append(ref runs, runCount, splits);
            done = Blocks.Rent<bool>(Account, splits);
            done.Clear();
            LaneWork work = new LaneWork(runCount, done, stopAtFirst);
            using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            using ReadsAhead? ahead = await ReadsAhead.StartAsync(
                this, held, plan, undecided, splits, grows: stopAtFirst, live, keys, stop.Token).ConfigureAwait(false);

            // The caller's lane and lanes of the session's free, the degree at most, each holding its lane until it ends. No
            // lane throws: each keeps its failure in the work's state, the first of them thrown here.
            Task[] running = Execution.Lanes.Start(_file.Session.Lanes, Math.Min(_degree, runCount) - 1, _ => new ValueTask(LaneAsync()));
            await LaneAsync().ConfigureAwait(false);
            await Execution.HeldLane.AwaitAsync(new ValueTask(Task.WhenAll(running))).ConfigureAwait(false);
            await ReadsAhead.EndAsync(ahead).ConfigureAwait(false);
            if (work.Failure is { } failed && !work.Found)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failed);
            }

            return total + work.Counted;

            async Task LaneAsync()
            {
                // Rented inside the guard, so that a lane short of its context or its block fails into the work's state, as
                // its decode does, and never out of the lane.
                ScanContext? context = null;
                Block<byte> states = default;
                try
                {
                    context = Rent(live);
                    context.Granules = _granules is { } geometry ? new Indexes.GranulePlans(geometry, _file, _take, live, _rows, context.GranuleScratch) : null;
                    context.VariantKeys = keys;
                    Lane lane = new Lane();
                    states = Blocks.Rent<byte>(Math.Max(capacity, 1));
                    for (int run = work.Take(); run >= 0; run = work.Take())
                    {
                        for (int i = runs[run]; i < runs[run + 1]; i++)
                        {
                            lane.Start(i);
                            ahead?.Begun(i);
                            long rows = await DecodeAndCountAsync(context, decodes, undecided[i], states, stop.Token, lane).ConfigureAwait(false);
                            groups?.Counted(undecided[i], rows);

                            // The segments no split from the last one counted before the first still uncounted asked for,
                            // dropped: the splits finish out of order, so the floor is there, never this one, whose own may
                            // serve a lane behind it. That last one's stay, since the split after it asks for its chunk when
                            // the chunk is larger than a split, and has not claimed it yet.
                            if (work.Done(i) is int floor and > 0)
                            {
                                held.Release(Lane.FirstBatch(floor - 1));
                            }

                            if (work.Add(rows))
                            {
                                await stop.CancelAsync().ConfigureAwait(false);
                                return;
                            }

                            if (work.Ended)
                            {
                                return;
                            }

                            if (ahead is not null)
                            {
                                await ahead.DoneAsync().ConfigureAwait(false);
                            }
                        }
                    }
                }
                catch (Exception failure)
                {
                    if (work.Fail(failure))
                    {
                        await stop.CancelAsync().ConfigureAwait(false);
                    }
                }
                finally
                {
                    Blocks.Return(states);
                    if (context is not null)
                    {
                        ScanContexts.Shared.Return(context);
                    }
                }
            }
        }
        finally
        {
            Blocks.Return(Account, undecided);
            Blocks.Return(Account, runs);
            Blocks.Return(Account, done);
        }
    }

    /// <summary>Puts <paramref name="value"/> at <paramref name="at"/>, the block doubled in the pass's account when full.</summary>
    private void Append<T>(ref Block<T> block, int at, T value)
        where T : unmanaged
    {
        if (at >= block.Length)
        {
            Blocks.Grow(Account, ref block, (int)Math.Min(Math.Max(64L, 2L * block.Length), Array.MaxLength));
        }

        block[at] = value;
    }

    /// <summary>
    /// The runs of splits the lanes of a count take in turn, the rows they counted, the first split not counted yet, and how
    /// the count ended.
    /// </summary>
    private sealed class LaneWork(int runs, Block<bool> done, bool stopAtFirst)
    {
        // One mark a split, cleared; the pass's block, given back by the pass once every lane ended.
        private readonly Block<bool> _done = done;
        private readonly Lock _gate = new Lock();
        private int _floor;
        private int _next = -1;
        private long _counted;
        private int _ended;

        /// <summary>Marks split <paramref name="split"/> counted; the first split not counted yet when that moved it, else -1.</summary>
        internal int Done(int split)
        {
            lock (_gate)
            {
                _done[split] = true;
                int before = _floor;
                while (_floor < _done.Length && _done[_floor])
                {
                    _floor++;
                }

                return _floor != before ? _floor : -1;
            }
        }

        /// <summary>The rows the lanes counted.</summary>
        internal long Counted => Atomic.Read(ref _counted);

        /// <summary>Whether a lane found a row a count that stops at the first asked for.</summary>
        internal bool Found => Volatile.Read(ref _ended) == 1;

        /// <summary>The first failure of a lane, unless a row was found first.</summary>
        internal Exception? Failure { get; private set; }

        /// <summary>Whether a lane found the row a count that stops at its first asked for, or failed.</summary>
        internal bool Ended => Volatile.Read(ref _ended) != 0;

        /// <summary>The next run to count, or -1 once none is left or the count has ended.</summary>
        internal int Take()
        {
            if (Ended)
            {
                return -1;
            }

            int next = Interlocked.Increment(ref _next);
            return next < runs ? next : -1;
        }

        /// <summary>Adds a split's rows; true when that ends a count that stops at its first row.</summary>
        internal bool Add(long rows)
        {
            if (rows == 0)
            {
                return false;
            }

            Atomic.Add(ref _counted, rows);
            return stopAtFirst && Interlocked.CompareExchange(ref _ended, 1, 0) == 0;
        }

        /// <summary>Records a lane's failure; false when the count had already ended, the failure then being for nothing.</summary>
        internal bool Fail(Exception failure)
        {
            if (Interlocked.CompareExchange(ref _ended, 2, 0) != 0)
            {
                return false;
            }

            Failure = failure;
            return true;
        }
    }

    /// <summary>
    /// A context the process's pool lends (<see cref="ScanContexts"/>), given back as the terminal ends: a terminal made a
    /// context of its own, 23 KB, at every count, which a dataset's count paid at every object it opened.
    /// </summary>
    private readonly struct LentContext(ScanContext context) : IDisposable
    {
        internal ScanContext Context { get; } = context;

        public void Dispose() => ScanContexts.Shared.Return(Context);
    }

    /// <summary>
    /// One lane of a terminal: the split it decodes, whose reads are numbered in the order of the plan's walk, three for each
    /// split, the one made ahead of the lane (<see cref="ReadsAhead"/>), the encoding's and the decode's; and the waiter it
    /// parks while another reads a segment it needs.
    /// </summary>
    private sealed class Lane : SegmentWaiter
    {
        private long _batch;

        /// <summary>The number of the first read of the <paramref name="split"/>-th split of the walk, made ahead of the lane.</summary>
        internal static long FirstBatch(int split) => (long)split * 3;

        /// <summary>Starts the <paramref name="split"/>-th split of the walk.</summary>
        internal void Start(int split) => _batch = FirstBatch(split) + 1;

        /// <summary>The number of the lane's next read of its split.</summary>
        internal long NextBatch() => _batch++;
    }

    /// <summary>
    /// The cheapest tier: an exact source covers the predicate, and the count is the sum of its
    /// slices -- or, under <c>Rows</c> or <c>Take</c>, the slices' rows walked and intersected, up
    /// to a batch of them. Null when no source covers it.
    /// </summary>
    private async ValueTask<long?> TryExactCountAsync(CancellationToken cancellationToken)
    {
        if ((_tiers & TerminalTiers.ExactCover) == 0 || !_prune || _filter is null)
        {
            return null;
        }

        ExactCover? cover = await ExactCover
            .TryCreateAsync(_file, _filter, _indexes, cancellationToken, zones: null, _metrics)
            .ConfigureAwait(false);
        if (cover is null)
        {
            return null;
        }

        long[]? rows;
        try
        {
            if (_excluded is not null && cover.KeptCount(_excluded, _rows) is long kept)
            {
                return kept;
            }

            if (_wholeFile && _excluded is null)
            {
                return cover.Count;
            }

            // An index's ranks are not rows, so which of its rows are left out takes its rows: a
            // batch of them at most, past which the zone maps and the decode answer instead.
            rows = await cover
                .RowsAsync(_rows, SplitPlan.NaturalBatchRows(_tree), cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            await cover.DisposeAsync().ConfigureAwait(false);
        }

        if (rows is null)
        {
            return null;
        }

        if (_excluded is not null)
        {
            long live = 0;
            foreach (long row in rows)
            {
                live += _excluded.Excludes(row) ? 0 : 1;
            }

            return live;
        }

        if (_take is null)
        {
            return rows.Length;
        }

        // The cover's rows come in file order, as the take's are kept.
        return _take.CountAmong(rows);
    }

    /// <summary>
    /// The full-block proof: what the zone maps decide of the split without a read. Under a take
    /// the maps say how many rows of the split match and never which, so only a whole answer
    /// serves -- every row, and therefore every taken row, or none.
    /// </summary>
    private bool TryProve(ZonePruner zones, RowRange split, out long count)
    {
        long excluded = ExcludedIn(split);
        if (_take is null && excluded == 0)
        {
            return zones.TryCount(split, out count);
        }

        // Rows left out are the same as a take: the maps say how many rows match, not which ones
        // are left out, so only a whole answer serves.
        RangeVerdict verdict = zones.Verdict(split);
        if (verdict.IsAllTrue)
        {
            count = _take is not null ? _take.CountIn(split) : split.Length - excluded;
            return true;
        }

        count = 0;
        return verdict.IsNoneTrue;
    }

    /// <summary>
    /// The third tier: the filter offered to its column's encoding, which answers with the rows it keeps, as a scan offers it;
    /// else one decode, one evaluation, one count, no copy.
    /// </summary>
    private async ValueTask<long> DecodeAndCountAsync(
        ScanContext context, Decodes decodes, RowRange split, Block<byte> states, CancellationToken cancellationToken, Lane? lane = null)
    {
        if (Pushable() is { } pushable && await PushedCountAsync(context, decodes, split, pushable, cancellationToken, lane).ConfigureAwait(false) is long pushed)
        {
            return pushed;
        }

        try
        {
            int root = await ReadAndExecuteAsync(context, decodes, split, _mask, cancellationToken, lane: lane).ConfigureAwait(false);
            return CountTrue(context, root, states, split.Start);
        }
        finally
        {
            // The split is counted and its arenas are free for the next one: the memory bound.
            context.ResetBatch();
        }
    }

    /// <summary>
    /// The predicate the count offers its column's encoding, as a scan's batches do (<see cref="BatchAsyncEnumerator.PlanPush"/>):
    /// none under a take, whose own selection owns the row space, nor with rows left out, nor once an encoding declined.
    /// </summary>
    private BatchAsyncEnumerator.PushPlan? Pushable()
    {
        if ((_tiers & TerminalTiers.Encoded) == 0 || _take is not null || _excluded is not null || _pushDeclined)
        {
            return null;
        }

        BatchAsyncEnumerator.PushPlan plan = _pushPlan ??= BatchAsyncEnumerator.PlanPush(_evaluator?.Filter);
        return ReferenceEquals(plan, BatchAsyncEnumerator.NoPush) ? null : plan;
    }

    // The predicate offered to an encoding, worked out at the first split; whether an encoding declined it, after which no
    // split offers it again, the one column it decoded for nothing read once.
    private BatchAsyncEnumerator.PushPlan? _pushPlan;
    private bool _pushDeclined;

    /// <summary>
    /// The rows of <paramref name="split"/> the filter keeps, as its column's encoding answers them over its own values, the
    /// column read alone and not decoded: a filtered count decoded its columns, then evaluated the filter over them. Null
    /// when the encoding declined, which no split asks again.
    /// </summary>
    private async ValueTask<long?> PushedCountAsync(
        ScanContext context, Decodes decodes, RowRange split, BatchAsyncEnumerator.PushPlan pushable, CancellationToken cancellationToken, Lane? lane = null)
    {
        byte[] name = pushable.Field.SegmentsUtf8[0];
        DType root = _tree.Root.DType;
        int field = root.Kind == DTypeKind.Struct ? root.IndexOfField(name) : -1;
        if (field < 0 || !_mask.Includes(field) || (pushable.Key is not null && context.VariantKeys is null))
        {
            _pushDeclined = true;
            return null;
        }

        FieldMask only = FieldMask.Single(field);
        (byte[]? Field, EncodedPredicate? Predicate) saved = context.ExchangePushedPredicate(name, pushable.Predicate);
        PushedVariantKey? savedKey = context.ExchangePushedKey(pushable.Key);
        try
        {
            int answer = await ReadAndExecuteAsync(context, decodes, split, only, cancellationToken, answered: true, lane).ConfigureAwait(false);
            if (!context.PredicateAnswered)
            {
                _pushDeclined = true;
                return null;
            }

            context.PredicateAnswered = false;
            return Kept(context, answer);
        }
        finally
        {
            context.ExchangePushedPredicate(saved.Field, saved.Predicate);
            context.ExchangePushedKey(savedKey);
            context.ResetBatch();
        }
    }

    /// <summary>
    /// How many rows an encoding's answer keeps: its true bits, counted a word at a time when every row is known; the rows
    /// selected by their own bit, true and valid, otherwise.
    /// </summary>
    private static long Kept(ScanContext context, int answer)
    {
        CanonicalArena arena = context.Canonical;
        CanonicalNode node = arena.GetNode(answer);
        if (node.Kind == CanonicalKind.Struct)
        {
            node = arena.GetNode(node.GetFieldIndex(0));
        }

        Arrays.Decoders.Canonical.ValidityMask valid = Arrays.Decoders.Canonical.ValidityMask.From(arena, node.Validity);
        if (valid.AllInvalid)
        {
            return 0;
        }

        if (valid.AllValid)
        {
            return Arrays.Decoders.Canonical.BitmapKernels.CountSet(node.Bits.Span, node.BitOffset, node.Length);
        }

        Block<int> kept = Blocks.Rent<int>(node.Length);
        try
        {
            return BatchAsyncEnumerator.Selected(context, answer, kept);
        }
        finally
        {
            Blocks.Return(kept);
        }
    }

    /// <summary>
    /// Reads a split, the segments an earlier split read already served from what the terminal
    /// holds, and executes it over the columns of <paramref name="mask"/>; its blocks count as decoded when a column of it is
    /// in canonical form, unless its column's encoding <paramref name="answered"/> a predicate offered it.
    /// </summary>
    private async ValueTask<int> ReadAndExecuteAsync(
        ScanContext context, Decodes decodes, RowRange split, FieldMask mask, CancellationToken cancellationToken, bool answered = false,
        Lane? lane = null)
    {
        long batch = lane is null ? decodes.Next++ : lane.NextBatch();
        SplitExecution.Window(context, decodes.Plan, split);
        context.Reads(decodes.Plan.Rows, _take, alone: false);
        SplitExecution.Register(context, _tree, in mask, split, _take);
        VortexFile.FillFromTail(_file.Segments, context.Segments);
        try
        {
            // A lane that needs a segment another lane is reading reads what it claimed itself, then waits for the rest.
            while (decodes.Held.Claim(context.Segments, batch, lane))
            {
                await Execution.HeldLane.ReturnAsync(decodes.Held.ReadOwnAsync(context.Segments, batch, _file.Segments, context.OwnSegments(), _metrics, cancellationToken))
                    .ConfigureAwait(false);
                await Execution.HeldLane.AwaitAsync(lane!.ReadByOthersAsync()).ConfigureAwait(false);
            }

            if (ScanCounters.Note(_metrics, context.Segments))
            {
                await Execution.HeldLane.ReturnAsync(_file.Segments.ReadManyAsync(context.Segments, cancellationToken)).ConfigureAwait(false);
            }
            else
            {
                context.Segments.Complete();
            }
        }
        catch
        {
            decodes.Held.Abandon(batch);
            throw;
        }

        decodes.Held.Publish(context.Segments, batch);
        if (lane is null)
        {
            // Lanes release at their floor (LanesAsync), past which every split is counted; an extreme past the split it decoded.
            decodes.Held.Release(batch);
        }

        ScanCounters.Served(_metrics, context.Segments);
        int root = SplitExecution.Execute(context, _tree, in mask, split, _take);
        if (_metrics is not null && !(answered && context.PredicateAnswered) && ScanCounters.Decoded(context.Canonical, root))
        {
            // The lanes of a count tally the blocks they decode in one tally.
            lock (decodes)
            {
                _metrics.AddBlocksDecoded(decodes.Decoded.Add(split, _take, decodes.Live));
            }
        }

        return root;
    }

    /// <summary>What the decodes of one terminal share: the plan, the segments held between splits, and the blocks counted.</summary>
    /// <param name="plan">The plan that cut the splits, which says the window each belongs to.</param>
    /// <param name="held">The segments held between splits.</param>
    /// <param name="blockRows">The rows of a block of <paramref name="live"/>.</param>
    /// <param name="live">The filter's mask of live blocks, which says which blocks of a split count as decoded; null for all.</param>
    private sealed class Decodes(SplitPlan plan, ScanSegments held, long blockRows, BlockMask? live)
    {
        internal SplitPlan Plan { get; } = plan;

        internal ScanSegments Held { get; } = held;

        internal BlockMask? Live { get; } = live;

        /// <summary>The number of the next split decoded.</summary>
        internal long Next;

        internal BlockTally Decoded = new BlockTally(blockRows);

        internal BlockTally Pruned = new BlockTally(blockRows);
    }

    /// <summary>The rows of a decoded split the filter keeps; without a take, row <c>i</c> of the split is file row <paramref name="start"/> + <c>i</c>.</summary>
    private long CountTrue(ScanContext context, int root, Block<byte> states, long start)
    {
        int rows = context.Canonical.GetNode(root).Length;
        if (rows == 0)
        {
            return 0;
        }

        // The window is sized for the plan's largest split; a decoder cannot produce more rows
        // than the split has, but a rent covers the day one does.
        Block<byte> buffer = states.Length >= rows ? states : Blocks.Rent<byte>(rows);
        try
        {
            Span<byte> window = buffer.AsSpan(0, rows);
            _evaluator!.Evaluate(context.Canonical, root, rows, window);
            if (_excluded is { } excluded)
            {
                for (int run = excluded.FirstEndingAfter(start); run < excluded.Runs && excluded.StartOf(run) < start + rows; run++)
                {
                    int from = (int)(Math.Max(excluded.StartOf(run), start) - start);
                    int to = (int)(Math.Min(excluded.EndOf(run), start + rows) - start);
                    window[from..to].Fill(Trilean.False);
                }
            }

            return Trilean.CountTrue(window);
        }
        finally
        {
            if (!buffer.SameBytes(states))
            {
                Blocks.Return(buffer);
            }
        }
    }

    /// <summary>
    /// A context to decode splits in, over the blocks <paramref name="live"/> holds. No column leaves the terminal, so each
    /// stays as it is encoded, and a filter judges a dictionary's distinct values once: a count of two conditions over texts
    /// of a thousand values takes a third of the time it does on the texts put back a row each.
    /// </summary>
    private ScanContext Rent(BlockMask? live)
    {
        ScanContext context = ScanContexts.Shared.Rent(_file, Account);
        context.KeepEncodings = true;
        context.LiveBlocks = live;
        context.Metrics = _metrics;
        return context;
    }

    /// <summary>How many rows of <paramref name="range"/> the count leaves out.</summary>
    private long ExcludedIn(RowRange range) =>
        _excluded is null || range.IsEmpty ? 0 : _excluded.ExcludedBefore(range.End) - _excluded.ExcludedBefore(range.Start);

    // ------------------------------------------------------------------------------ extremes

    /// <summary>
    /// The smallest or largest non-null value of <paramref name="path"/> among the scan's rows,
    /// <see cref="FilterLiteral.Null"/> when there is none.
    /// </summary>
    /// <param name="path">The column.</param>
    /// <param name="wantMin">Whether the smallest value is wanted, else the largest.</param>
    /// <param name="cancellationToken">Cancels the reads.</param>
    /// <remarks>
    /// The resolutions, cheapest first. The file statistic, when the scan is the whole file and the
    /// statistic is <c>Exact</c>: no read. An ordered source on the same column that covers the
    /// whole predicate: a seek to either end of its slices. The zone bounds, for every split that
    /// is whole zones of the column's map and whose rows all qualify (no filter, or one the zone
    /// maps prove for the split): an <c>Exact</c> bound is the split's answer, an <c>Inexact</c>
    /// one a candidate -- the true extreme is at or beyond it -- decoded only when it could still
    /// beat the best, cheapest first, which is usually one decode. Everything else is decoded: the
    /// filter evaluated, the extreme found among the rows it keeps, one split of memory at a time.
    /// </remarks>
    internal async ValueTask<FilterLiteral> ExtremeAsync(
        string path, bool wantMin, CancellationToken cancellationToken)
    {
        if (_rows.IsEmpty)
        {
            return FilterLiteral.Null;
        }

        // A decimal's literals order as the numbers they scale to, which is not the order a
        // literal of eight bytes and one of sixteen compare in; every comparison below takes it.
        bool numeric = IsDecimal(_file.DType, path);

        if (_filter is null && _wholeFile && (_tiers & TerminalTiers.FileStatistic) != 0 &&
            TryFileStatistic(path, numeric, wantMin, out FilterLiteral statistic))
        {
            return statistic;
        }

        // A predicate that an ordered source on the same column covers exactly has its extremes at
        // the two ends of its slices.
        if (!numeric && _filter is not null && _wholeFile && _prune && (_tiers & TerminalTiers.ExactCover) != 0)
        {
            ExactCover? cover = await ExactCover
                .TryCreateAsync(_file, _filter, _indexes, cancellationToken, zones: null, _metrics)
                .ConfigureAwait(false);
            if (cover is not null)
            {
                try
                {
                    if (string.Equals(cover.Path, path, StringComparison.Ordinal))
                    {
                        (bool answered, FilterLiteral extreme) =
                            await cover.ExtremeAsync(wantMin, cancellationToken).ConfigureAwait(false);
                        if (answered)
                        {
                            return extreme;
                        }
                    }
                }
                finally
                {
                    await cover.DisposeAsync().ConfigureAwait(false);
                }
            }
        }

        FieldExpr field = Expr.Field(path);
        SplitPlan plan = SplitPlan.Compute(_tree, _rows, in _mask, _cap);
        ZonePruningPlan.PruningPlan pruning = _prune && _filter is not null
            ? await ZonePruningPlan
                .PlanAsync(_file, _tree, _filter, cancellationToken, steps: null, _metrics, _indexes, proofs: true)
                .ConfigureAwait(false)
            : default;
        BlockMask? live = pruning.Live;
        ZonePruner? zones = (_tiers & TerminalTiers.FullBlock) != 0 ? pruning.Zones : null;

        // The column's own zone map, for the bounds tier. Read through the pruning plan so that
        // its cost lands in the sink like any structure's; a filter on the same column reads the
        // map twice, which is one small segment.
        ZoneColumn? column = null;
        if ((_tiers & TerminalTiers.ZoneBounds) != 0 && _take is null)
        {
            ZonePruningPlan.PruningPlan own = await ZonePruningPlan
                .PlanAsync(_file, _tree, Expr.IsNotNull(field), cancellationToken, steps: null, _metrics)
                .ConfigureAwait(false);
            column = own.Zones?.Column(path);
        }

        // Pass 1, no read: what the bounds decide, what they only bound, what they say nothing of.
        FilterLiteral best = FilterLiteral.Null;
        List<(RowRange Split, FilterLiteral Bound)>? candidates = null;
        List<RowRange>? undecided = null;
        BlockTally pruned = new BlockTally(live?.BlockRows ?? SplitPlan.NaturalBatchRows(_tree));
        SplitCursor cursor = plan.CreateCursor();
        while (cursor.TryNext(out RowRange split))
        {
            if (_take is not null && !_take.Touches(split))
            {
                continue;
            }

            _metrics?.AddBlocksPruned(pruned.Add(split, _take, live, alive: false));
            if (live is not null && !live.AnyLive(split))
            {
                continue;
            }

            // A split whose rows the filter may keep only some of is bounded by its zones all the same: the extreme of the
            // rows kept is at or inside the extreme of all of them. So it is a candidate too, weighed against the best before
            // it is decoded, where every such split was decoded: a largest key under a filter on another column decoded
            // every split of the file for the one its last split held.
            bool everyRowQualifies = _filter is null || (zones is not null && zones.MustMatch(split));
            if (column is not null && TryZoneBound(column, split, wantMin, out FilterLiteral bound, out bool exact))
            {
                if (bound.Kind == FilterLiteralKind.Null)
                {
                    // Every zone all null: nothing to contribute.
                    continue;
                }

                if (exact && everyRowQualifies)
                {
                    Keep(ref best, bound, wantMin);
                }
                else
                {
                    (candidates ??= []).Add((split, bound));
                }

                continue;
            }

            (undecided ??= []).Add(split);
        }

        if (undecided is null && candidates is null)
        {
            return best;
        }

        long toDecode = 0;
        if (undecided is not null)
        {
            foreach (RowRange split in undecided)
            {
                toDecode += split.Length;
            }
        }

        if (candidates is not null)
        {
            foreach ((RowRange split, _) in candidates)
            {
                toDecode += split.Length;
            }
        }

        _file.AnticipateReads((double)toDecode / Math.Max(_file.RowCount, 1));

        // Pass 2: the decodes -- the splits the bounds could not decide first, so that the best
        // is as good as it can be before a candidate is weighed against it. Each decode hands the
        // readers a mask of exactly its split, so that the restricted decode materializes the split
        // and not the chunk around it: on a single-chunk file, one block instead of the whole
        // column, which is the point of deciding from the bounds at all.
        //
        // The candidates come best stated bound first: the true extreme of a candidate is at or beyond its bound, so once
        // one is decoded, every candidate whose bound cannot beat the best is out -- and so is every one after it.
        SpanSort.Sort(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(candidates), new ByBound(wantMin));
        int unbounded = undecided?.Count ?? 0;
        int count = unbounded + (candidates?.Count ?? 0);
        BlockMask scope = new BlockMask(_tree.Root.RowCount, SplitPlan.NaturalBatchRows(_tree));
        using LentContext lent = new LentContext(Rent(scope));
        ScanContext context = lent.Context;
        using ScanSegments held = new ScanSegments(2);
        Decodes decodes = new Decodes(plan, held, live?.BlockRows ?? scope.BlockRows, live);
        int capacity = (int)Math.Min(plan.MaxRows, int.MaxValue);
        Block<byte> states = default;
        Block<int> indices = default;
        Block<RowRange> splits = default;
        ReadsAhead? ahead = null;
        try
        {
            states = Blocks.Rent<byte>(Math.Max(capacity, 1));
            indices = Blocks.Rent<int>(Math.Max(capacity, 1));
            splits = Blocks.Rent<RowRange>(Account, count);
            for (int i = 0; i < count; i++)
            {
                splits[i] = i < unbounded ? undecided![i] : candidates![i - unbounded].Split;
            }

            Lane lane = new Lane();
            ahead = await ReadsAhead.StartAsync(
                this, held, plan, splits, count, grows: true, live: null, keys: null, cancellationToken).ConfigureAwait(false);
            for (int i = 0; i < count; i++)
            {
                if (i >= unbounded && best.Kind != FilterLiteralKind.Null && !Beats(candidates![i - unbounded].Bound, best, wantMin, numeric))
                {
                    break;
                }

                // The split before this one did not settle the answer: what is read past it goes further.
                if (i > 0 && ahead is not null)
                {
                    await ahead.DoneAsync().ConfigureAwait(false);
                }

                cancellationToken.ThrowIfCancellationRequested();
                scope.KeepOnly(splits[i]);
                lane.Start(i);
                ahead?.Begun(i);
                FilterLiteral found = await DecodeExtremeAsync(
                    context, decodes, splits[i], field, wantMin, states, indices, lane, cancellationToken)
                    .ConfigureAwait(false);
                held.Release(Lane.FirstBatch(i));
                Keep(ref best, found, wantMin, numeric);
            }
        }
        finally
        {
            // The reads of the splits that no longer matter are called off, and waited for.
            await ReadsAhead.EndAsync(ahead).ConfigureAwait(false);
            ahead?.Dispose();
            Blocks.Return(Account, splits);
            Blocks.Return(indices);
            Blocks.Return(states);
        }

        return best;
    }

    /// <summary>The cheapest resolution: the file's own statistic, when it is the true value.</summary>
    private bool TryFileStatistic(string path, bool numeric, bool wantMin, out FilterLiteral literal)
    {
        literal = FilterLiteral.Null;
        if (!_file.HasFileStatistics || _file.RowCount <= 0)
        {
            return false;
        }

        // The statistics are shallow, one per top-level field of a struct root.
        DType schema = _file.DType;
        if (schema.IsDefault || schema.Kind != DTypeKind.Struct || path.Contains('.', StringComparison.Ordinal))
        {
            return false;
        }

        FileStatistics statistics = _file.FileStatistics;
        int index = schema.IndexOfField(path);
        if (index < 0 || index >= statistics.FieldCount)
        {
            return false;
        }

        FieldStatistics field = statistics.GetField(index);
        if (wantMin)
        {
            return field.HasMin && field.MinPrecision == StatPrecision.Exact &&
                   FileStatisticsPruner.TryLiteral(field.Min, numeric, out literal);
        }

        return field.HasMax && field.MaxPrecision == StatPrecision.Exact &&
               FileStatisticsPruner.TryLiteral(field.Max, numeric, out literal);
    }

    /// <summary>
    /// The zone-bounds resolution over one split: the extreme of the zone bounds, when the split
    /// is whole zones of the map and every zone with a value has the bound.
    /// </summary>
    /// <param name="column">The column's zone map.</param>
    /// <param name="split">The split, in file row coordinates.</param>
    /// <param name="wantMin">Whether the smallest value is wanted, else the largest.</param>
    /// <param name="bound">The extreme of the bounds, or null when every zone is all null.</param>
    /// <param name="exact">Whether every bound taken is the true extreme of its zone.</param>
    /// <returns>Whether the bounds decide or bound the split at all.</returns>
    private static bool TryZoneBound(
        ZoneColumn column, RowRange split, bool wantMin, out FilterLiteral bound, out bool exact)
    {
        bound = FilterLiteral.Null;
        exact = true;

        // A partial zone's bound says nothing of the part: the extreme may sit outside it.
        long zoneLength = column.ZoneLength;
        if (split.Start % zoneLength != 0 || (split.End % zoneLength != 0 && split.End != column.RowCount))
        {
            return false;
        }

        ZoneRange zones = column.Zones(split);
        if (zones.End <= zones.Start)
        {
            return false;
        }

        for (int zone = zones.Start; zone < zones.End; zone++)
        {
            ZoneBounds bounds = column.Bounds(zone);
            if (bounds.HasNullCount && bounds.NullCount >= column.RowsInZone(zone))
            {
                // No values, nothing to bound.
                continue;
            }

            if (!(wantMin ? bounds.HasMin : bounds.HasMax))
            {
                return false;
            }

            FilterLiteral value = wantMin ? bounds.Min : bounds.Max;
            if (column.IsDecimal && value.Kind != FilterLiteralKind.Signed)
            {
                // The bytes of a decimal past 64 bits, which order as a number: the bounds below are ordered as integers.
                return false;
            }

            exact &= bounds.IsExact;
            Keep(ref bound, value, wantMin);
        }

        return true;
    }

    /// <summary>The decode resolution over one split: the filter's rows, the extreme among them.</summary>
    private async ValueTask<FilterLiteral> DecodeExtremeAsync(
        ScanContext context, Decodes decodes, RowRange split, FieldExpr field, bool wantMin, Block<byte> states, Block<int> indices,
        Lane lane, CancellationToken cancellationToken)
    {
        try
        {
            int root = await ReadAndExecuteAsync(context, decodes, split, _mask, cancellationToken, lane: lane).ConfigureAwait(false);
            return Extreme(context, root, field, wantMin, states, indices);
        }
        finally
        {
            context.ResetBatch();
        }
    }

    private FilterLiteral Extreme(
        ScanContext context, int root, FieldExpr field, bool wantMin, Block<byte> states, Block<int> indices)
    {
        int rows = context.Canonical.GetNode(root).Length;
        if (rows == 0)
        {
            return FilterLiteral.Null;
        }

        int column = FilterEvaluator.Resolve(context.Canonical, root, field, rows);
        ReadOnlySpan<int> selected = default;
        bool listed = false;
        Block<byte> window = states.Length >= rows ? states : Blocks.Rent<byte>(rows);
        Block<int> list = indices.Length >= rows ? indices : Blocks.Rent<int>(rows);
        try
        {
            if (_filter is not null)
            {
                Span<byte> evaluated = window.AsSpan(0, rows);
                _evaluator!.Evaluate(context.Canonical, root, rows, evaluated);
                int count = Trilean.CountTrue(evaluated);
                if (count == 0)
                {
                    return FilterLiteral.Null;
                }

                if (count < rows)
                {
                    CanonicalFilter.Select(evaluated, list);
                    selected = list.AsSpan(0, count);
                    listed = true;
                }
            }

            if (!Extremes.TryFind(context.Canonical, column, selected, listed, wantMin, out int bestRow))
            {
                return FilterLiteral.Null;
            }

            CanonicalArena arena = context.Canonical;
            bool numeric = arena.GetNode(ComparisonKernels.Unwrap(arena, column)).DType.Kind == DTypeKind.Decimal;
            return (numeric
                    ? LiteralReader.TryReadDecimal(arena, column, bestRow, out FilterLiteral literal)
                    : LiteralReader.TryRead(arena, column, bestRow, out literal))
                ? literal
                : FilterLiteral.Null;
        }
        finally
        {
            if (!window.SameBytes(states))
            {
                Blocks.Return(window);
            }

            if (!list.SameBytes(indices))
            {
                Blocks.Return(list);
            }
        }
    }

    /// <summary>Keeps <paramref name="candidate"/> when it beats <paramref name="best"/>, or when there is no best yet.</summary>
    internal static void Keep(ref FilterLiteral best, FilterLiteral candidate, bool wantMin, bool numeric = false)
    {
        if (candidate.Kind == FilterLiteralKind.Null)
        {
            return;
        }

        if (best.Kind == FilterLiteralKind.Null || Beats(candidate, best, wantMin, numeric))
        {
            best = candidate;
        }
    }

    /// <summary>Whether <paramref name="path"/> names a decimal column, an extension over one included.</summary>
    internal static bool IsDecimal(DType schema, string path)
    {
        if (schema.IsDefault)
        {
            return false;
        }

        DType type = schema;
        if (schema.Kind == DTypeKind.Struct)
        {
            int top = schema.IndexOfField(path);
            if (top >= 0)
            {
                type = schema.GetField(top);
            }
            else
            {
                foreach (string name in path.Split('.'))
                {
                    while (type.Kind == DTypeKind.Extension)
                    {
                        type = type.StorageType;
                    }

                    int field = type.Kind == DTypeKind.Struct ? type.IndexOfField(name) : -1;
                    if (field < 0)
                    {
                        return false;
                    }

                    type = type.GetField(field);
                }
            }
        }

        while (type.Kind == DTypeKind.Extension)
        {
            type = type.StorageType;
        }

        return type.Kind == DTypeKind.Decimal;
    }

    /// <summary>
    /// Whether <paramref name="candidate"/> is strictly better than <paramref name="best"/>, in the filter's order, and for
    /// zeros of both signs, which compare equal there, in IEEE 754's minimum and maximum: -0.0 the least, +0.0 the
    /// greatest, as the aggregates take them, whatever the order of the zones.
    /// </summary>
    private static bool Beats(FilterLiteral candidate, FilterLiteral best, bool wantMin, bool numeric)
    {
        if (numeric)
        {
            return ExtremeOrder.Beats(candidate, best, wantMin, decimals: true);
        }

        if (!ZonePruner.TryCompare(candidate, best, out int order))
        {
            return false;
        }

        if (order != 0)
        {
            return wantMin ? order < 0 : order > 0;
        }

        return candidate.Kind == FilterLiteralKind.Float && best.Kind == FilterLiteralKind.Float
            && double.IsNegative(candidate.FloatValue) == wantMin && double.IsNegative(best.FloatValue) != wantMin;
    }

    /// <summary>Best first: ascending for a minimum, descending for a maximum.</summary>
    private static int Order(FilterLiteral a, FilterLiteral b, bool wantMin)
    {
        int order = ZonePruner.TryCompare(a, b, out int o) ? o : 0;
        return wantMin ? order : -order;
    }

    /// <summary>Candidate splits by their stated bound, the one likeliest to hold the extreme first.</summary>
    private readonly struct ByBound : IComparer<(RowRange Split, FilterLiteral Bound)>
    {
        private readonly bool _wantMin;

        internal ByBound(bool wantMin) => _wantMin = wantMin;

        public int Compare((RowRange Split, FilterLiteral Bound) a, (RowRange Split, FilterLiteral Bound) b) =>
            Order(a.Bound, b.Bound, _wantMin);
    }
}

/// <summary>
/// The rows a scan keeps of a file, range by range: those of its own rows that the blocks left live hold, none of a range
/// whose rows are all left out, and every one where the zone maps prove the filter true and no row is left out.
/// </summary>
/// <param name="range">The scan's rows.</param>
/// <param name="live">The blocks the structures leave live; null for every one.</param>
/// <param name="zones">What proves the filter true on a range; null for nothing.</param>
/// <param name="excluded">The rows left out whatever the filter says; null for none.</param>
/// <param name="filtered">Whether a filter applies, which only a proof says keeps every row of a range.</param>
/// <param name="kept">The rows the scan keeps, counted; null when they are not, which without a filter are its rows not left out.</param>
internal sealed class KeptRows(RowRange range, BlockMask? live, ZonePruner? zones, IRowExclusion? excluded, bool filtered, long? kept = null)
    : Types.Variants.IGroupJudge
{
    /// <summary>The scan's rows.</summary>
    internal RowRange Range => range;

    /// <summary>The rows left out whatever the filter says; null for none.</summary>
    internal IRowExclusion? Excluded => excluded;

    /// <summary>Whether a filter applies.</summary>
    internal bool Filtered => filtered;

    /// <summary>Whether the rows kept were counted.</summary>
    internal bool Counted => kept is not null;

    /// <summary>The plan the scan was judged by, which a count of the rows it keeps runs under; null for none made.</summary>
    internal ZonePruningPlan.PruningPlan? Plan { get; init; }

    /// <summary>This judgment with the rows kept counted, <paramref name="rows"/>.</summary>
    internal KeptRows WithKept(long rows) => new KeptRows(range, live, zones, excluded, filtered, rows) { Plan = Plan };

    public (bool Kept, bool Whole, long Held) Judge(RowRange rows)
    {
        RowRange held = rows.Intersect(range);
        long left = excluded is null ? 0 : excluded.ExcludedBefore(held.End) - excluded.ExcludedBefore(held.Start);
        if (held.IsEmpty || left == held.Length || (live is not null && !live.AnyLive(held)))
        {
            return (false, false, 0);
        }

        bool whole = held.Length == rows.Length && left == 0 && (!filtered || (zones is not null && zones.Verdict(held).IsAllTrue));
        return (true, whole, held.Length);
    }

    public double Share(long whole, long partial)
    {
        long rows = kept ?? (filtered ? -1 : range.Length - (excluded is null ? 0 : excluded.ExcludedBefore(range.End) - excluded.ExcludedBefore(range.Start)));
        return partial <= 0 || rows < 0 ? 1 : Math.Clamp((rows - whole) / (double)partial, 0, 1);
    }
}
