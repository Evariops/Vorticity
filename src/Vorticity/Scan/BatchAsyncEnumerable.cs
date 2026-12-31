using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;
using Vorticity.Paging;

using Vorticity.Arrays;
using Vorticity.Arrays.Decoders.Canonical;
using Vorticity.Buffers;
using Vorticity.Compute;
using Vorticity.Execution;
using Vorticity.Expressions;
using Vorticity.IO;
using Vorticity.Layouts;
using Vorticity.Types;

namespace Vorticity.Scanning;

/// <summary>The batches of one compiled scan.</summary>
/// <remarks>
/// <para>
/// Re-enumerable: every <see cref="GetAsyncEnumerator(System.Threading.CancellationToken)"/> call builds a fresh enumerator with its
/// own <see cref="ScanContext"/>, so two enumerations may run concurrently over one open file --
/// the file is thread-safe, a scan is not.
/// </para>
/// <para>
/// A batch is built in two phases over a single read: the split is planned and every segment it
/// needs is registered, one <c>ReadManyAsync</c> is awaited, then the decode runs synchronously,
/// which is why no decoder takes a <c>ValueTask</c>. Coalescing only works when the whole
/// split is registered before that read, so a layout reader that read a segment itself, or
/// registered one during execution, would double the read count without failing anything.
/// </para>
/// </remarks>
internal sealed class BatchAsyncEnumerable : IAsyncEnumerable<RecordBatch>
{
    private readonly VortexFile _file;
    private readonly LayoutTree _tree;
    private readonly ScanProjection _read;
    private readonly ScanProjection _keep;
    private readonly SplitPlan _plan;
    private readonly int _degree;
    private readonly bool _reverse;
    private readonly VortexExpr? _filter;
    private readonly RowSelection? _take;
    private readonly ScanCounters? _metrics;
    private readonly DType _schema;

    /// <param name="file">The open file.</param>
    /// <param name="tree">Its parsed layout tree.</param>
    /// <param name="read">What the scan decodes: the projection unioned with the filter's columns.</param>
    /// <param name="keep">What the caller projected, and therefore what a batch carries.</param>
    /// <param name="plan">The split plan, computed under <paramref name="read"/>.</param>
    /// <param name="degree">How many splits may decode concurrently.</param>
    /// <param name="filter">The predicate, or null.</param>
    /// <param name="take">The row index list, or null.</param>
    /// <param name="metrics">The caller's sink for what the scan does, or null.</param>
    /// <param name="reverse">
    /// Whether to deliver the plan's splits last one first, for a descending walk.
    /// </param>
    /// <param name="question">The question the scan is one of, whose scans of files of one schema share its projection; null for none.</param>
    internal BatchAsyncEnumerable(
        VortexFile file,
        LayoutTree tree,
        ScanProjection read,
        ScanProjection keep,
        SplitPlan plan,
        int degree,
        VortexExpr? filter,
        RowSelection? take,
        ScanCounters? metrics,
        bool reverse = false,
        Indexes.QuestionReads? question = null)
    {
        _file = file;
        _take = take;
        _metrics = metrics;
        _tree = tree;
        _read = read;
        _keep = keep;
        _plan = plan;
        _degree = degree;
        _filter = filter;
        _reverse = reverse;

        // Computed once, here, and into an arena of this enumerable's own. Deriving it lazily from
        // the LayoutTree's arena would mutate a structure the tree promises is immutable and
        // therefore safe for concurrent scans, and two threads reading Schema would race on its
        // arrays.
        //
        // It is the keep projection's schema, not the read projection's: a filter's own columns are
        // dropped before the batch is produced, so they were never part of what a caller was
        // promised. A question's scans of the files of one schema share theirs (QuestionReads.Projected).
        _schema = keep.IsAll
            ? tree.Root.DType
            : question?.Projected(keep, tree.Root.DType) ?? keep.ProjectedSchema(tree.Root.DType, new DTypeArena());
    }

    /// <summary>
    /// The question each scan serves, in whose memory it reads and decodes; null, each scan is a question of its own, under its
    /// session's memory budget, that ends when its enumerator is disposed.
    /// </summary>
    internal Work? Work { get; init; }

    /// <summary>The schema every batch of this scan carries.</summary>
    /// <remarks>
    /// It is what <see cref="RecordBatch.DType"/> reports for every batch, and the two are
    /// asserted equal by the scan's tests: the batch's schema is what the layout reader built, and
    /// this is what the caller was promised.
    /// </remarks>
    public DType Schema => _schema;

    /// <summary>The compiled projection this scan runs under: what a batch carries.</summary>
    public ScanProjection Projection => _keep;

    /// <summary>
    /// What the scan actually decodes. Equal to <see cref="Projection"/> unless a filter reads
    /// columns the caller did not project.
    /// </summary>
    public ScanProjection ReadProjection => _read;

    /// <summary>Starts a scan.</summary>
    /// <param name="cancellationToken">Cancels at batch boundaries.</param>
    /// <returns>A fresh enumerator, with its own arenas.</returns>
    /// <remarks>
    /// An <c>[EnumeratorCancellation]</c> attribute is rejected on this parameter: it only has
    /// meaning on an async-iterator method, and this enumerator is hand-written precisely so that
    /// it is not one. The token is honoured directly, so <c>WithCancellation</c> behaves
    /// identically.
    /// </remarks>
    public IAsyncEnumerator<RecordBatch> GetAsyncEnumerator(CancellationToken cancellationToken = default)
    {
        BatchAsyncEnumerator enumerator = new(
            _file, _tree, _read, _keep, _schema, _plan, Lanes, WindowFor(_take), _filter, _take, live: null, _metrics,
            cancellationToken, reverse: _reverse, compact: Compact, keepEncodings: KeepEncodings, sinkDecodes: SinkDecodes,
            readAhead: ReadsAhead, work: Work, decoders: Decoders, handover: Handover,
            windows: WindowsAhead(null, _take, forRows: _take is null, cancellationToken));
        TellKeys(enumerator);
        return enumerator;
    }

    /// <summary>
    /// The chunks of the variant columns the scan reads through some shredded keys alone; null when it
    /// reads every chunk whole. Set before the scan starts.
    /// </summary>
    internal Indexes.VariantKeyReads? VariantKeys { get; set; }

    /// <summary>
    /// The columns the scan's consumer reads through functions alone whose zones give a split their values, the columns then
    /// not read; null for none. Set before the scan starts.
    /// </summary>
    internal ZoneKeyReads? ZoneKeys { get; set; }

    /// <summary>
    /// The geometry of the chunks the scan may read a part of by their granules, which each lane plans its reads by; null
    /// when it reads every chunk whole. Set before the scan starts.
    /// </summary>
    internal Indexes.GranuleGeometry? Granules { get; set; }

    /// <summary>Tells the lanes of <paramref name="enumerator"/> which chunks of variants they read by keys, and which chunks' geometry they know.</summary>
    private void TellKeys(BatchAsyncEnumerator enumerator)
    {
        if (VariantKeys is { } keys)
        {
            enumerator.VariantKeys = keys;
        }

        if (ZoneKeys is { } zoned)
        {
            enumerator.ZoneKeys = zoned;
        }

        if (Granules is { } geometry)
        {
            enumerator.Granules = geometry;
        }

        if (VariantsApart != ApartVariants.None)
        {
            enumerator.VariantsApart = VariantsApart;
        }
    }

    /// <summary>Batches decoded ahead of the consumer, on lanes of their own; or, below zero, <see cref="ReadsAhead"/>.</summary>
    internal int Prefetch { get; init; }

    /// <summary>
    /// The splits a scan of one lane that decodes nothing ahead reads ahead of the one it decodes, over a
    /// source whose read is a round trip, an aggregation's lanes; or those a scan of rows on several lanes has in flight
    /// at most, read or decoded (<see cref="ReadAheadPool.ForRows"/>): held in <see cref="Prefetch"/>, negated.
    /// </summary>
    private int ReadsAhead => Prefetch < 0 ? -Prefetch : 0;

    /// <summary>
    /// The scan's segments read ahead a window of rows at a time (<see cref="SegmentsAhead"/>): those its pass reads for all
    /// its lanes, or those it reads for itself as far as <see cref="ReadsAhead"/> grants; null for a scan that reads ahead a
    /// split at a time, or not at all.
    /// </summary>
    /// <param name="live">The blocks the scan reads, or null for every one.</param>
    /// <param name="take">The rows it reads, or null for every one.</param>
    /// <param name="forRows">
    /// Whether a scan whose rows go to its consumer reads further as it takes them: not one whose rows its caller named, which
    /// asks for them all.
    /// </param>
    /// <param name="cancellationToken">Cancels the reads.</param>
    private SegmentsAhead.Range? WindowsAhead(BlockMask? live, RowSelection? take, bool forRows, CancellationToken cancellationToken)
    {
        int granted = ReadsAhead;
        int places = ReadAheadPool.SplitsOf(granted);
        if (places == 0 || _file.Source.CostsNoRoundTrip || _reverse || Handover is not null || (Granules is not null && take is not null))
        {
            return null;
        }

        ReadAheadPool? pool = ReadAheadPool.Of(granted);
        if (take is null && pool?.Reads?.Of(_plan.Rows) is { } shared)
        {
            return shared;
        }

        FieldMask mask = _read.RootMask;
        return SegmentsAhead.Serves(_tree, in mask, _plan, Granules is not null)
            ? new SegmentsAhead(
                _file, _tree, in mask, _plan, [_plan.Rows], lanes: 1, places, live, take, forRows && ReadAheadPool.IsForRows(granted), pool, cancellationToken)
            {
                VariantKeys = VariantKeys,
                ZoneKeys = ZoneKeys,
                Granules = Granules,
            }.Of(_plan.Rows)
            : null;
    }

    /// <summary>Whether a filtered batch is compacted to its surviving rows rather than delivered whole with a selection.</summary>
    internal bool Compact { get; init; } = true;

    /// <summary>Whether a dictionary or run-end column reaches the consumer in its encoded form.</summary>
    internal bool KeepEncodings { get; init; }

    /// <summary>
    /// Whether a shredded variant column reaches the consumer as its shredding holds it (<see cref="ScanContext.VariantsApart"/>),
    /// rather than put back together.
    /// </summary>
    internal ApartVariants VariantsApart { get; init; }

    /// <summary>
    /// Whether the consumer reads the encoded forms itself, so that a block counts as decoded only
    /// when a column of it reached canonical form, rather than whenever it is delivered.
    /// </summary>
    internal bool SinkDecodes { get; init; }

    /// <summary>
    /// Whether the consumer holds a lane of the session's for its own flow, a compaction job's merge: the splits it asks
    /// ahead (<see cref="Prefetch"/>) then decode on lanes of the session's beside it, where a caller's own thread is one of
    /// the degree.
    /// </summary>
    internal bool ConsumerHoldsLane { get; init; }

    /// <summary>
    /// What is held of the walk this scan goes on from, whose rows these follow: the scan takes it over, and counts none of the
    /// blocks its mask proves empty, all counted by the walk. Null for a scan of its own.
    /// </summary>
    internal ScanSegments? GoesOnFrom { get; init; }

    /// <summary>
    /// The consumer that takes batches over past the scan's next step (<see cref="BatchHandover"/>); null for a consumer
    /// done with each batch at the next.
    /// </summary>
    internal BatchHandover? Handover { get; init; }

    /// <summary>
    /// The splits the scan keeps going at once: the degree, widened by the read-ahead; two at least for a consumer that takes
    /// batches over, whose lanes the scan cannot reuse at the next step. One for a scan of one split, which a second lane has
    /// nothing to do in: sent through the lanes, it cost their hand-over to a scan that waits for it all the same.
    /// </summary>
    private int Lanes => IsOne ? 1 : Math.Max(Handover is null ? 1 : 2 + (Handover.Ahead?.PerInput ?? 0), Math.Max(_degree, Prefetch > 0 ? Prefetch + 1 : 1));

    /// <summary>Whether the scan reads one split at most, for a consumer done with each batch at the next. A take cuts its own splits.</summary>
    private bool IsOne => _take is null && Handover is null && _plan.IsOne;

    /// <summary>
    /// The splits of those that may decode at once beside the consumer, each on a lane of the session's: the degree but the
    /// caller's thread, which decodes the splits none took, so that a scan at a degree of 1 decodes on its caller's flow
    /// alone; every split but the consumer's for a consumer that holds a lane of the session's itself. A split reads on
    /// no lane: its reads wait for the store, not for a core.
    /// </summary>
    private int Decoders => IsOne ? 0 : ConsumerHoldsLane ? Lanes - 1 : Math.Max(_degree, 1) - 1;

    /// <summary>
    /// The splits a scan keeps in flight, decoding or decoded and waiting for the consumer: its
    /// lanes, and for a take on several lanes <see cref="TakeWindowPerLane"/> times its degree, of
    /// which only the degree decode at once.
    /// </summary>
    /// <param name="take">The rows the scan takes, or null.</param>
    /// <remarks>
    /// Batches are delivered in row order, so a lane that finishes cannot start a split past the
    /// ones in flight until the consumer has taken the oldest of them: the slowest split in flight
    /// sets the pace, and every lane that finished before it waits. A take pays that at every split,
    /// since its splits are many and each is a zone decoded for a row or two; and its batches carry
    /// only the rows it takes, so the splits decoded ahead cost it little memory, where a scan whose
    /// batches hold a window of rows would hold that many windows more.
    /// </remarks>
    private int WindowFor(RowSelection? take) =>
        take is not null && _degree > 1 ? Math.Max(Lanes, TakeWindowPerLane * _degree) : Lanes;

    /// <summary>
    /// Splits in flight per lane of a take: enough for a lane on a core half as fast as the others
    /// to finish a split while each of them finishes two.
    /// </summary>
    private const int TakeWindowPerLane = 3;

    /// <summary>Starts a scan that reads only the splits <paramref name="live"/> keeps.</summary>
    /// <param name="live">The mask of live blocks the pruning pass refined, or null for every block.</param>
    /// <param name="cancellationToken">Cancels at batch boundaries.</param>
    /// <param name="zones">The zone maps that pass read, which prove some splits whole; or null.</param>
    internal IAsyncEnumerator<RecordBatch> ScanAsync(BlockMask? live, CancellationToken cancellationToken, ZonePruner? zones = null)
    {
        BatchAsyncEnumerator enumerator = new(
            _file, _tree, _read, _keep, _schema, _plan, Lanes, WindowFor(_take), _filter, _take, live, _metrics,
            cancellationToken, reverse: _reverse, compact: Compact, keepEncodings: KeepEncodings, sinkDecodes: SinkDecodes,
            zones: zones, widenRows: WidenRows, readAhead: ReadsAhead, work: Work, decoders: Decoders, handover: Handover,
            windows: WindowsAhead(live, _take, forRows: _take is null, cancellationToken))
        {
            GoesOnFrom = GoesOnFrom,
        };
        TellKeys(enumerator);
        return enumerator;
    }

    /// <summary>
    /// The most rows a run of zones the zone maps prove whole is read in as one batch, rather than
    /// a batch per zone: nothing in such a zone is pruned, evaluated or dropped, so the zone buys
    /// the scan nothing there. The batch a scan that only reads would take, never past the window
    /// the plan puts the run in; 0 reads every zone alone.
    /// </summary>
    internal int WidenRows { get; init; }

    /// <summary>
    /// Starts a scan whose filter an exact index has already answered: it reads exactly the rows
    /// of <paramref name="proven"/> and evaluates nothing.
    /// </summary>
    /// <param name="live">The mask of live blocks, or null.</param>
    /// <param name="proven">The rows the filter selects.</param>
    /// <param name="cancellationToken">Cancels at batch boundaries.</param>
    internal IAsyncEnumerator<RecordBatch> ScanAsync(BlockMask? live, RowSelection proven, CancellationToken cancellationToken)
    {
        BatchAsyncEnumerator enumerator = new(
            _file, _tree, _read, _keep, _schema, _plan, Lanes, WindowFor(proven), _filter, proven, live, _metrics,
            cancellationToken, filterProven: true, reverse: _reverse, keepEncodings: KeepEncodings, sinkDecodes: SinkDecodes,
            readAhead: ReadsAhead, work: Work, decoders: Decoders, handover: Handover,
            windows: WindowsAhead(live, proven, forRows: true, cancellationToken));
        TellKeys(enumerator);
        return enumerator;
    }

    /// <summary>Whether the scan already has a take of the caller's.</summary>
    internal bool HasTake => _take is not null;

    /// <summary>The file this scan reads, for the pruning pass that runs before the first batch.</summary>
    internal VortexFile File => _file;

    /// <summary>The layout tree the pruning pass walks.</summary>
    internal LayoutTree Tree => _tree;

    /// <summary>The caller's metrics sink, for the pruning pass to add its own reads to.</summary>
    internal ScanCounters? Metrics => _metrics;

    /// <summary>The split plan, which a key-ordered scan asks for the split of a row.</summary>
    internal SplitPlan Plan => _plan;

    /// <summary>How many splits may decode concurrently.</summary>
    internal int Degree => _degree;
}

/// <summary>The enumerator behind one scan, written out rather than as a <c>yield return</c>.</summary>
/// <remarks>
/// <para>
/// <b>One consumer.</b> <see cref="IAsyncEnumerator{T}"/> requires it and this type does not defend
/// against more.
/// </para>
/// <para>
/// <b><see cref="Current"/> is invalidated by the next <see cref="MoveNextAsync"/></b>, which
/// disposes the previous batch on the caller's behalf so the arenas can be reused, and binds the
/// same object to the next batch. Every span borrowed from a batch dies with it; a reference to it
/// kept past the step reads the next batch, and kept past the last step throws. A caller who needs
/// two batches alive at once must copy.
/// </para>
/// <para>
/// <b>Why it is written out.</b> A compiler-generated async iterator allocates its state machine
/// and can allocate again per <c>MoveNextAsync</c>; one allocation per scan is acceptable, one per
/// batch is not. So <see cref="MoveNextAsync"/> plans the split and issues the read itself and
/// hands the await to a single helper, and each step binds its batch into the object the previous
/// step disposed: in a sequential scan nothing allocates per batch in steady state. A degree above
/// one puts the decode on the thread pool, where that claim covers only what the caller's thread
/// pays, not what the scan costs across every thread.
/// </para>
/// </remarks>
internal sealed class BatchAsyncEnumerator : IAsyncEnumerator<RecordBatch>
{
    private readonly LayoutTree _tree;
    private readonly ISegmentReader _source;
    private readonly FieldMask _mask;
    private readonly FieldMask _keep;
    private readonly DType _schema;
    /// <summary>
    /// The filter and what is worth preparing once for it, or null when there is none. It stands in
    /// for the expression itself so that a scan without a filter carries no extra field: these
    /// paths are held to a ceiling in bytes and one reference each would show.
    /// </summary>
    private readonly FilterEvaluator? _evaluator;
    private readonly bool _filterProven;
    private readonly bool _compact;
    private readonly int _widenRows;
    private readonly RowSelection? _take;
    private readonly BlockMask? _live;
    private readonly ScanCounters? _metrics;
    private readonly CancellationToken _token;
    private readonly Lane?[] _lanes;
    private readonly ScanSegments _segments;

    // The scan's own question, when it serves none, which ends with it; whether its caller reads a batch of it now. And the
    // room of all the scan reads and decodes: the split its consumer is at, then what its lanes make ready ahead of it.
    private readonly WorkOwner? _owner;
    private Work.Visit _away;
    private readonly Room _room;

    // The rows of the split the last batch is of that the memory had no room for with the batch's: they come next, in a
    // batch of their own. Empty for none.
    private RowRange _rest;
    private readonly RetainedChunks _retained;
    private readonly bool _sinkDecodes;

    private SplitCursor _cursor;
    private BlockTally _decodedBlocks;
    private BlockTally _prunedBlocks;

    /// <summary><see cref="BatchAsyncEnumerable.GoesOnFrom"/>, taken over as it is set.</summary>
    internal ScanSegments? GoesOnFrom
    {
        get;
        init
        {
            field = value;
            if (value is not null)
            {
                _segments.TakeOver(value, batch: 0);
            }
        }
    }


    /// <summary>
    /// Whether the batches read the small segments of the splits ahead along with their own: over a source whose read is a
    /// round trip, unlike a mapping or a local file, and not under a take, whose runs follow its rows.
    /// </summary>
    private readonly bool _readsAlong;

    /// <summary>
    /// The walk over the splits past those started whose small segments a batch reads along with its own, held by a context
    /// the scan rents at the first batch with a live split past it; null before, when the scan reads none along, and once
    /// it is disposed.
    /// </summary>
    private AlongWalk? _along;

    // The batch of the last step, which is current while `_held`. Once released it is kept for the
    // next step to bind again: a flag rather than a second reference, because the scan paths hold
    // ceilings in bytes per enumerator.
    private RecordBatch? _current;
    private bool _held;
    private Lane? _currentLane;
    private long _started;
    private long _delivered;

    // The decodes the scan's degree still allows beside its consumer, under the lock of the splits in flight (see
    // EnterLanes). A split reads on no lane, and decodes on a lane of the session's (_budget) it takes once read, handed
    // from split to split while some wait read (Lane.Parked), and given back once none does; a split none took, the
    // consumer decodes when it reaches it.
    private int _free;

    /// <summary>
    /// The bytes the lanes of the splits in flight may hold together: what a share of the pool's size class let them hold
    /// before the pool's budgets grew with the processors (<see cref="InFlightShare"/> of 64 MiB).
    /// </summary>
    /// <remarks>
    /// Splits decoded further ahead leave the last-level cache before the consumer reads them. Once a class of the pool
    /// kept 64 MiB a processor the share stopped holding, and 128 MiB of splits were in flight: on a Ryzen 9 7950X (two
    /// last-level caches of 32 MiB), 32 lanes scanned the taxi trips' Vortex copy in 27.6 ms against 19.2 at 48 MiB, a
    /// million web hits of 105 columns in 62.0 against 51.9, a nested file in 60.1 against 47.1, the 10 Mi rows of the
    /// report's table in 16.9 against 16.2, its filters, takes and projections alike. Under 32 MiB the lanes starve: the
    /// taxi trips took 30.4 ms at 24 MiB.
    /// </remarks>
    private const double InFlightBytes = 48 << 20;

    /// <summary>The share of what one of the pool's size classes keeps parked that the lanes of the splits in flight may hold together.</summary>
    private const double InFlightShare = 0.75;

    /// <summary>
    /// How many splits a scan may have in flight, a split's lane holding <paramref name="splitBytes"/> bytes once decoded,
    /// <paramref name="splitShare"/> of what the pool keeps parked of a size class: as many lanes as hold
    /// <see cref="InFlightBytes"/> together and <see cref="InFlightShare"/> of any size class of the pool, one at least and
    /// <paramref name="window"/> at most. With <paramref name="sharesAhead"/>, the window whatever a split holds.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The two bounds are those of a consumer that reads each batch as it comes: what it decodes further ahead leaves its
    /// last-level cache before it reads it, and what its lanes hold past the pool's share is freed and allocated again.
    /// </para>
    /// <para>
    /// A scan whose consumer shares windows ahead (<see cref="DecodeAhead"/>), a merge's input, is bound otherwise: its own
    /// two windows are what its job prices it at, and each window past them is admitted by the job's memory as it is taken.
    /// Its batches are read later, by the lanes that assemble a writer's blocks. Held to the bytes, an input of log records
    /// whose split of 15 000 rows holds 40 MiB had one split in flight where it is priced at two, and took no shared
    /// window: the merge waited for 31 % of its inputs' batches, 5.3 s over the two rounds of a consolidation of 23 inputs,
    /// with half of the session's lanes idle. Held to its window it waits 1.9 s, and the job runs in 6.1 to 6.2 s where it
    /// ran in 7.2 to 7.3, on the same processor time, its inputs holding the same 3.7 GiB (2026-11-19).
    /// </para>
    /// </remarks>
    internal static int InFlightSplits(double splitBytes, double splitShare, int window, bool sharesAhead) =>
        sharesAhead ? window : (int)Math.Clamp(Math.Min(InFlightBytes / splitBytes, InFlightShare / splitShare), 1, window);

    /// <summary>What the pool keeps parked of one size class, which the guess puts all of a split's bytes in.</summary>
    private const double GuessedClassBytes = 64 << 20;

    /// <summary>The decoded bytes a split is guessed to hold at most for the consumer to run the scan's first splits itself.</summary>
    private const double InlineSplitBytes = 128 << 10;

    /// <summary>
    /// What a split the consumer runs may cost before the lanes take the splits after it: about what
    /// the lanes add to a split of a projection, their hand-offs and the scan's lanes made and woken
    /// (measured on a Ryzen 9 7950X: a 64 KiB column split from the page cache, 11 µs,
    /// runs a fifth faster here than on 32 lanes, and a taxi trips split of 43 µs 2.5 times slower).
    /// </summary>
    private static readonly long InlineSplitTicks = Stopwatch.Frequency * 25 / 1_000_000;

    /// <summary>
    /// What lanes would run side by side of a split the consumer runs may cost before they take the
    /// splits after it: past what two hand-offs on the thread pool add to a split, about 2.2 µs, lanes
    /// gain more than they add (a mapped column's split of 3.0 µs runs a quarter faster on four
    /// lanes, a sequence's of under 2 µs a third slower on 32).
    /// </summary>
    private static readonly long InlineSideBySideTicks = Stopwatch.Frequency * 25 / 10_000_000;

    /// <summary>
    /// What a read that waited for nothing may cost its thread before the reads after it, in a scan of rows, run beside the
    /// consumer rather than on its flow (<see cref="AheadReads.Beside"/>). Over a sealed store on a local disk, small reads
    /// all handed to the pool cost a needle of a hundred rows 55 ms of the cores where it took 35, and a census of paths 88
    /// where it took 71, for no time gained; past 400 µs, a search of texts no longer overlapped its reads (2026-12-27).
    /// </summary>
    private static readonly long BesideTicks = Stopwatch.Frequency / 10_000;

    // The first row of a caller's take at or past the split the cursor last reached: a take is
    // walked forward, split after split, so its rows are stepped over rather than searched.
    private int _takeAt;
    private bool _drained;
    private bool _disposed;

    // What a scan keeps beside its first lane, the one or the other: the reads ahead of a scan of one
    // lane over a source that fetches its bytes, which reads splits ahead of the one it decodes, or
    // the lanes of a scan of several and what bounds their splits. Null for a scan of one lane that
    // reads in place, which pays one reference for both: these paths are held to a ceiling in bytes.
    private readonly LaneExtras? _extras;

    /// <summary>The reads ahead, on a scan of one lane that has them.</summary>
    private AheadReads? Ahead => _extras as AheadReads;

    /// <summary>The lanes of a scan of several, which only such a scan asks for.</summary>
    private LaneWindow Window
    {
        get
        {
            Debug.Assert(_extras is LaneWindow, "Only a scan of several lanes has a window of them.");
            return Unsafe.As<LaneWindow>(_extras!);
        }
    }

    /// <summary>
    /// Enters the lock of the splits in flight: the window's, in a scan of several lanes, and the
    /// array's monitor otherwise, which one lane never contends for.
    /// </summary>
    private LanesGate EnterLanes()
    {
        if (_extras is LaneWindow window)
        {
            window.Gate.Enter();
        }
        else
        {
            Monitor.Enter(_lanes);
        }

        return new LanesGate(this);
    }

    /// <summary>Leaves the lock <see cref="EnterLanes"/> took.</summary>
    private readonly ref struct LanesGate(BatchAsyncEnumerator owner)
    {
        public void Dispose()
        {
            if (owner._extras is LaneWindow window)
            {
                window.Gate.Exit();
            }
            else
            {
                Monitor.Exit(owner._lanes);
            }
        }
    }

    /// <summary>
    /// The splits a scan of one lane reads ahead of the one it decodes, over a source whose read is a
    /// round trip, when its budget grants them: two. Measured at fourteen lanes and 20 ms a request, four
    /// read no faster and held 10 to 28 MiB more: what is left is each range's first read.
    /// </summary>
    internal const int ReadAheadSplits = 2;

    /// <summary>
    /// The most bytes a segment of a split ahead may take for a batch to read it along with its own: what a chunk of a few
    /// thousand rows of a column coded in runs takes, a few dozen bytes, which every split of a log object's 8 192 rows
    /// would otherwise ask for alone: over a store 5 ms away, 440 requests an object for its service names.
    /// </summary>
    internal const int AlongSegmentBytes = 4 << 10;

    /// <summary>The most bytes of the splits ahead a batch reads along with its own.</summary>
    internal const int AlongBytes = 64 << 10;

    /// <summary>How many splits past it a batch reads the small segments of at most, topped up once half are spent.</summary>
    internal const int AlongSplits = 64;

    /// <summary>
    /// The most bytes between two segments read along that one read bridges: a few chunks of other columns, cheap against a
    /// round trip, where the source's own gap of a megabyte would read whole row blocks for a few bytes each.
    /// </summary>
    internal const int AlongGapBytes = 64 << 10;

    internal BatchAsyncEnumerator(
        VortexFile file,
        LayoutTree tree,
        ScanProjection read,
        ScanProjection keep,
        DType schema,
        SplitPlan plan,
        int degree,
        int window,
        VortexExpr? filter,
        RowSelection? take,
        BlockMask? live,
        ScanCounters? metrics,
        CancellationToken cancellationToken,
        bool filterProven = false,
        bool reverse = false,
        bool compact = true,
        bool keepEncodings = false,
        bool sinkDecodes = false,
        ZonePruner? zones = null,
        int widenRows = 0,
        int readAhead = 0,
        Work? work = null,
        int decoders = -1,
        BatchHandover? handover = null,
        SegmentsAhead.Range? windows = null)
    {
        _owner = work is null ? new WorkOwner(QueryMemoryBudget.Start(file.Session)) : null;
        _room = (work ?? _owner!.Work).OpenRoom();
        _compact = compact;
        _widenRows = widenRows > plan.MaxRows && compact && !filterProven && !reverse && take is null &&
            filter is not null && zones is not null
            ? widenRows
            : 0;
        _filterProven = filterProven;
        _sinkDecodes = sinkDecodes;
        _tree = tree;
        _take = take;
        _live = live;
        _metrics = metrics;
        _source = file.Segments;
        if (windows is not null)
        {
            // Its segments are read ahead for it, by the pass or beside it: it reads none itself but what those do not bring.
            _source = windows;
            readAhead = 0;
            if (windows.Alone)
            {
                windows.Pass.Under(_room.Work);
            }
        }
        else if (take is not null && !filterProven && ReadAheadPool.IsForRows(readAhead))
        {
            // The rows a caller named are read ahead by the windows that hold them, or not at all: a run of them is a split.
            readAhead = 0;
        }

        _mask = read.RootMask;
        _keep = keep.RootMask;
        _schema = schema;
        _evaluator = filter is null ? null : new FilterEvaluator(filter) { Zones = zones };
        _token = cancellationToken;
        _cursor = plan.CreateCursor(reverse);

        // A batch reads the small segments of the splits ahead along with its own over a source whose read is a round
        // trip, a walk of the plan's splits whose numbers are those the scan gives them: not under a take, whose runs
        // follow its rows.
        _readsAlong = windows is null && !file.Source.CostsNoRoundTrip && take is null && plan.BoundaryCount > 2;

        // A scan of one lane that asks for it, an aggregation's lane, whose decode is the caller's,
        // reads ahead over a source whose read is a round trip, as many splits as its admission granted,
        // and as its plan holds. Over a mapping a read is a view, and there is nothing to overlap; the file
        // the scan reads through may be the one the open read whole, which is asked of its source. Past its own, the
        // splits the pass's lanes that finished gave up, up to ReadAheadPool.Most: the pool the count carries.
        int splits = Math.Max(1, plan.BoundaryCount - 1);
        int own = ReadAheadPool.SplitsOf(readAhead);
        ReadAheadPool? pool = ReadAheadPool.Of(readAhead);

        // A scan of rows on several lanes reads past the splits its lanes decode: how many it reads at once follows from
        // the round trip its reads take, and how many it decodes from its lanes.
        int decoded = window;
        int further = window > 1 && ReadAheadPool.IsForRows(readAhead) && handover is null && !file.Source.CostsNoRoundTrip ? own : 0;
        window = Math.Max(window, further);
        _extras = own > 0 && window == 1 && !file.Source.ReadsInPlace
            ? new AheadReads(Math.Min(own, splits), pool is null ? 0 : Math.Max(0, Math.Min(ReadAheadPool.Most, splits) - own), pool, ReadAheadPool.IsForRows(readAhead))
            : window > 1 ? NewWindow(file, schema, plan, window) : null;
        // Every split of the window reads at once, a take's window wider than the degree: each may wait for a segment.
        _segments = new ScanSegments(Ahead is { } ahead ? ahead.Lanes.Length : window);

        // Before the first read, the file's reader learns whether the plan reads data, and chooses
        // how to read it.
        file.AnticipateReads(plan.ShareOf(file.RowCount, live, take));

        // Like the segments, the chunks decoded are the scan's and not a lane's: the lanes take
        // consecutive splits in turn, and a chunk of several splits would otherwise be decoded once
        // per lane that meets it.
        // In a scan whose consumer takes its batches over, a lane that meets a chunk another is decoding runs its split again
        // once that is published, rather than decode the chunk too: several batches of it are held at once already.
        _retained = RetainedChunks.Create(_mask.IsAll ? tree.Root.ChildCount : _mask.NamedFieldCount, degree, waits: handover is not null);

        // The blocks the plan counts, so that what is decoded and pruned is counted in its units.
        long blockRows = live?.BlockRows ?? SplitPlan.NaturalBatchRows(tree);
        _decodedBlocks = new BlockTally(blockRows);
        _prunedBlocks = new BlockTally(blockRows);

        // The first lane now, the others at the first split they are given: a take's window is
        // wider than the splits of a small one. The consumer is one of the degree: the others decode beside it, each on a
        // lane of the session's it takes once its split is read, and a split none took the consumer decodes itself.
        _free = decoders >= 0 ? decoders : Math.Max(0, degree - 1);
        _lanes = new Lane?[window];
        _lanes[0] = NewLane(file, live, metrics, keepEncodings);
        if (_extras is { } extras)
        {
            (extras.Bound.File, extras.Bound.KeepEncodings) = (file, keepEncodings);
        }

        if (_extras is LaneWindow lanes)
        {
            lanes.SessionLanes = file.Session.Lanes;
            lanes.ReadSlots = Math.Max(Math.Max(1, degree), further);
            lanes.Decoded = decoded;
            lanes.ReadAhead = further;
            lanes.Return(lanes.Add(_lanes[0]!));
            _room.LetAheadGo = () => _ = LetAheadGo();
            if (handover is not null)
            {
                lanes.Handover = handover;
                lanes.Handed = [];
                handover.Scan = this;
                _lanes[0]!.Context.TakenVariants = handover.Taken;
                lanes.Bound.TakenVariants = handover.Taken;
                if (handover.Ahead is { } shared)
                {
                    handover.Own = Math.Max(1, window - shared.PerInput);
                }
            }
        }
        else if (Ahead is { } reads)
        {
            reads.Keep(_lanes[0]!);
        }
    }

    /// <summary>
    /// The lanes of a scan of several, the consumer running the first splits itself when the first
    /// is guessed to hold no more than <see cref="InlineSplitBytes"/> decoded, over a source whose
    /// read is no round trip.
    /// </summary>
    private LaneWindow NewWindow(VortexFile file, DType schema, SplitPlan plan, int window)
    {
        double rowBytes = EstimatedRowBytes(schema);
        SplitCursor peek = _cursor;
        bool inline = file.Source.CostsNoRoundTrip && peek.TryNext(out RowRange first) && rowBytes * first.Length <= InlineSplitBytes;
        return new LaneWindow(window, rowBytes * Math.Min(plan.MaxRows, FlatLayoutReader.WindowRows), inline, readsCopies: !file.Source.ReadsInPlace);
    }

    /// <summary>
    /// Resets <paramref name="lane"/>'s context after its batch failed, the failure the caller is to see: a failure of the
    /// reset behind it, the release of what the batch held, is counted and let go rather than thrown in its stead.
    /// </summary>
    private static void ResetAfterFailure(Lane lane)
    {
        try
        {
            lane.Context.ResetBatch();
        }
        catch (Exception reset) when (reset is not OutOfMemoryException)
        {
            VortexTelemetry.LetGo(reset, "scan.reset_after_failure");
        }
    }

    /// <summary>A lane on a context of its own, bound to what outlives every batch of the scan.</summary>
    private Lane NewLane(VortexFile file, BlockMask? live, ScanCounters? metrics, bool keepEncodings)
    {
        // The mask, the metrics sink and the encoded delivery outlive every batch of the scan, so
        // they are set once here and never by `ResetBatch`; the readers read the mask in file
        // coordinates and add what they materialize to the sink.
        ScanContext context = ScanContexts.Shared.Rent(file, _extras is null ? _room.Account : _room.Ahead);
        context.LiveBlocks = live;
        context.Metrics = metrics;
        context.KeepEncodings = keepEncodings;
        context.ShareRetained(_retained);
        return new Lane(context);
    }

    /// <summary>Another lane, bound as the scan is (<see cref="LaneExtras.Bound"/>).</summary>
    private Lane NextLane()
    {
        LaneBinding bound = _extras!.Bound;
        Lane lane = NewLane(bound.File, _live, _metrics, bound.KeepEncodings);
        ScanContext context = lane.Context;
        context.VariantKeys = bound.VariantKeys;
        context.VariantsApart = bound.VariantsApart;
        if (bound.ApartKeys is { } apartKeys)
        {
            context.ApartKeys = apartKeys;
        }

        if (bound.FewRowsOfChunks)
        {
            context.FewRowsOfChunks = true;
        }

        if (bound.TakenVariants is { } taken)
        {
            context.TakenVariants = taken;
        }

        context.ZoneKeys = bound.ZoneKeys;
        context.Granules = _granules is { } geometry
            ? new Indexes.GranulePlans(geometry, bound.File, _take, _live, Scanned, context.GranuleScratch)
            : null;
        LaneMade?.Invoke();
        return lane;
    }

    // The geometry of the chunks the scan may read a part of, which each lane plans its granule reads by; null for none.
    private Indexes.GranuleGeometry? _granules;

    /// <summary>The rows the scan reads, from its plan's first boundary to its last.</summary>
    private RowRange Scanned
    {
        get
        {
            return _cursor.Plan.Rows;
        }
    }

    /// <summary>Tells the lanes the geometry of the chunks they may read a part of, each planning its own reads by it.</summary>
    internal Indexes.GranuleGeometry? Granules
    {
        set
        {
            _granules = value;
            foreach (Lane? lane in _lanes)
            {
                if (lane is not null)
                {
                    lane.Context.Granules = value is null
                        ? null
                        : new Indexes.GranulePlans(value, lane.Context.File, _take, _live, Scanned, lane.Context.GranuleScratch);
                }
            }
        }
    }

    /// <summary>Tells the lanes to hand shredded variant columns back as their shredding holds them.</summary>
    internal ApartVariants VariantsApart
    {
        set
        {
            _extras?.Bound.VariantsApart = value;
            foreach (Lane? lane in _lanes)
            {
                if (lane is not null)
                {
                    lane.Context.VariantsApart = value;
                }
            }
        }
    }

    /// <summary>Tells the lanes they read a few rows of each chunk (<see cref="ScanContext.FewRowsOfChunks"/>).</summary>
    internal bool FewRowsOfChunks
    {
        set
        {
            _extras?.Bound.FewRowsOfChunks = value;
            foreach (Lane? lane in _lanes)
            {
                if (lane is not null)
                {
                    lane.Context.FewRowsOfChunks = value;
                }
            }
        }
    }

    /// <summary>Tells the lanes which keys of the shredded variant columns they hand back apart to decode.</summary>
    internal Types.Variants.ApartKeys? ApartKeys
    {
        set
        {
            _extras?.Bound.ApartKeys = value;
            foreach (Lane? lane in _lanes)
            {
                if (lane is not null)
                {
                    lane.Context.ApartKeys = value;
                }
            }
        }
    }

    /// <summary>Tells the lanes which chunks of variants they read through shredded keys alone.</summary>
    internal Indexes.VariantKeyReads? VariantKeys
    {
        set
        {
            _extras?.Bound.VariantKeys = value;
            foreach (Lane? lane in _lanes)
            {
                if (lane is not null)
                {
                    lane.Context.VariantKeys = value;
                }
            }
        }
    }

    /// <summary>Tells the lanes which columns their splits take from the zones (<see cref="Scanning.ZoneKeyReads"/>).</summary>
    internal ZoneKeyReads? ZoneKeys
    {
        set
        {
            _extras?.Bound.ZoneKeys = value;
            foreach (Lane? lane in _lanes)
            {
                if (lane is not null)
                {
                    lane.Context.ZoneKeys = value;
                }
            }
        }
    }

    /// <summary>
    /// The batch produced by the last <see cref="MoveNextAsync"/>. <b>Invalid once
    /// <see cref="MoveNextAsync"/> is called again</b>: the scan disposes it for you and reuses its
    /// arenas.
    /// </summary>
    /// <exception cref="InvalidOperationException">There is no current batch.</exception>
    public RecordBatch Current => _held ? _current! : ScanThrow.NoCurrentBatch<RecordBatch>();

    /// <summary>Produces the next batch.</summary>
    /// <returns><see langword="true"/> when <see cref="Current"/> holds a new batch.</returns>
    /// <exception cref="ObjectDisposedException">The enumerator has been disposed.</exception>
    /// <exception cref="OperationCanceledException">The scan's token was cancelled.</exception>
    /// <exception cref="VortexFormatException">The file is malformed.</exception>
    /// <exception cref="VortexUnsupportedException">A projected column needs a component this build does not read.</exception>
    public ValueTask<bool> MoveNextAsync()
    {
        if (_disposed)
        {
            ScanThrow.Disposed(nameof(BatchAsyncEnumerator));
        }

        _away.Dispose();
        _away = default;
        if (!_rest.IsEmpty)
        {
            return MoveNextRestAsync();
        }

        if (_lanes.Length > 1)
        {
            // A split cheaper than a trip through the lanes is run here, on the caller's flow, once
            // none is in flight.
            return Window.Inline && _delivered == _started ? MoveNextInlineAsync() : MoveNextPipelinedAsync();
        }

        ReleaseCurrent();

        if (_token.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<bool>(_token);
        }

        if (Ahead is { } ahead)
        {
            return MoveNextAheadAsync(ahead);
        }

        if (_drained || !TryNextSplit(out RowRange split))
        {
            _drained = true;
            return new ValueTask<bool>(false);
        }

        Lane lane = _lanes[0]!;
        lane.Rows = split;
        _currentLane = lane;
        ReadAhead?.Past(split, _started);
        lane.Sequence = _started++;
        PlanAlong(lane);
        lane.Context.Batch = lane.Sequence;

        // A take's split is a window of its own, as on the lanes: it spans the zones holding its
        // rows, and a window of the plan's would be decoded over the zones between them.
        if (_take is not null && !_filterProven)
        {
            SplitExecution.Alone(lane.Context, split);
        }
        else
        {
            SplitExecution.Window(lane.Context, _cursor.Plan, split);
        }

        lane.Context.Reads(Scanned, _take, alone: _cursor.Reverse && lane.Sequence == 0);

        bool read;
        try
        {
            // Phase 1: register, and fill what the scan already holds. No I/O, no decoding, no
            // allocation. Alone on its lane, the batch never waits for another's read.
            Register(lane.Context, split);
            _segments.Claim(lane.Context.Segments, lane.Sequence, waiter: null, lane.Context.Along is { } along ? along.Specs : default, lane.Context.Along is { } held ? held.Batches : default);
            lane.Context.Along?.Clear();
            read = NoteRequests(lane.Context);
        }
        catch
        {
            _segments.Abandon(lane.Sequence);
            ResetAfterFailure(lane);
            throw;
        }

        return ReadAndCompleteAsync(lane, read);
    }

    /// <summary>Issues and awaits the batch's one read, then builds the batch from what it brought.</summary>
    /// <param name="lane">The lane the batch is being built in.</param>
    /// <param name="read">Whether the source has anything to read: nothing, when the scan held every segment.</param>
    /// <returns><see langword="true"/>: a batch was produced.</returns>
    /// <remarks>
    /// <para>
    /// An <c>async ValueTask&lt;bool&gt;</c> that never suspends allocates nothing. The state
    /// machine is a struct on the stack and <c>AsyncValueTaskMethodBuilder</c> boxes it only at the
    /// first await that actually yields, so the memory-mapped path -- where
    /// <c>ReadManyAsync</c> has already completed by the time this is entered -- runs to
    /// the decode without a single allocation, which is what the per-batch ratchet holds.
    /// </para>
    /// <para>
    /// A hand-rolled <see cref="IValueTaskSource{TResult}"/> would buy nothing the compiler does
    /// not already do on that path, and it would cost the one thing a reader of an async method
    /// can otherwise rely on: that every suspension and every resumption is visible as an
    /// <c>await</c>.
    /// </para>
    /// </remarks>
    private async ValueTask<bool> ReadAndCompleteAsync(Lane lane, bool read)
    {
        bool isRead = false;
        try
        {
            // Phase 2: exactly one coalesced read per batch, minus whatever the scan already holds
            // -- often all of it, because a segment spans every block of its chunk, and then the
            // source is not called at all. Issued here rather than by the caller so that it is
            // awaited where it is created: a ValueTask handed across a method boundary to be
            // awaited later is one an exception path can drop unawaited.
            await Execution.HeldLane.AwaitAsync(ReadAsync(lane.Context.Segments, read)).ConfigureAwait(false);
            if (read)
            {
                _segments.Publish(lane.Context.Segments, lane.Sequence);
            }

            isRead = true;
        }
        catch (Exception error)
        {
            // Both ways a read can fail land here -- throwing inline, which a memory-mapped source
            // does, and completing faulted, which every async one does. The failed split's registrations would stay
            // in the SegmentRequestSet (the source's AbandonPending releases the owners but leaves
            // the set registered and ready to retry, per ISegmentSource), and the next batch would
            // register on top of them and issue one coalesced read covering a superset of the
            // split it is actually reading.
            GiveUpRead(lane, error);
            ResetAfterFailure(lane);
            if (!Stops(error))
            {
                throw;
            }
        }

        if (isRead)
        {
            _segments.Release(lane.Sequence);
        }

        return await CompleteAsync(lane, read: !isRead).ConfigureAwait(false);
    }

    /// <summary>The split <paramref name="lane"/> was reading is not read: its claims go to whoever asks next, or, when <paramref name="error"/> fails the scan, to nobody.</summary>
    private void GiveUpRead(Lane lane, Exception error)
    {
        if (Stops(error))
        {
            _segments.Withdraw(lane.Sequence);
        }
        else
        {
            _segments.Abandon(lane.Sequence);
        }
    }

    /// <summary>The split of <paramref name="lane"/> decoded on the consumer's flow, read first when <paramref name="read"/>, and delivered.</summary>
    private async ValueTask<bool> CompleteAsync(Lane lane, bool read)
    {
        int root;
        try
        {
            root = await RunInTurnAsync(lane, read).ConfigureAwait(false);
        }
        catch
        {
            ReturnLane(lane);
            _currentLane = null;
            throw;
        }

        DeliverSplit(lane, root);
        return true;
    }

    /// <summary>The rows the memory had no room for with those of the last batch (<see cref="TryCut"/>), or as many of them as it has.</summary>
    [AsyncMethodBuilder(typeof(KeptAsyncMethodBuilder<>))]
    private async ValueTask<bool> MoveNextRestAsync()
    {
        ReleaseCurrent();
        _token.ThrowIfCancellationRequested();
        Lane lane = _extras switch
        {
            LaneWindow lanes => TakeIdle(lanes),
            AheadReads ahead => ahead.TakeFree() ?? ahead.Track(NextLane()),
            _ => _lanes[0]!,
        };
        lane.Rows = _rest;
        _rest = default;
        lane.Sequence = _restOf;
        _currentLane = lane;
        return await CompleteAsync(lane, read: true).ConfigureAwait(false);
    }

    // The number of the split the last rest was cut from.
    private long _restOf;

    // ------------------------------------------------------------------------------- reading ahead

    /// <summary>
    /// The next batch of a scan of one lane that reads ahead: the oldest read in flight awaited, the
    /// next split's read started in its place, then the split decoded here, on the caller's flow, as
    /// a scan of one lane decodes.
    /// </summary>
    /// <remarks>
    /// A read in flight is a value task of a kept frame, awaited once, by this step or by the dispose, which
    /// awaits every read still in flight whatever failed: none is left unawaited, and none allocates.
    /// A read that fails gives up its claims and resets its lane itself.
    /// </remarks>
    [AsyncMethodBuilder(typeof(KeptAsyncMethodBuilder<>))]
    private async ValueTask<bool> MoveNextAheadAsync(AheadReads ahead)
    {
        FillAhead(ahead);
        if (ahead.Count == 0)
        {
            return false;
        }

        (Lane lane, ValueTask read) = ahead.TakeOldest();

        // Read ahead, it may have lacked room, or been let go of since: read here then, in its turn.
        bool isRead = await EndedAsync(read).ConfigureAwait(false) && !lane.Dropped;
        ahead.Settle();
        _currentLane = lane;
        if (isRead)
        {
            _segments.Release(lane.Sequence);
        }

        // The place this split leaves goes to the next one, whose read runs while this one decodes
        // and the caller folds it.
        FillAhead(ahead);
        return await CompleteAsync(lane, read: !isRead).ConfigureAwait(false);
    }

    /// <summary>Starts reads until <paramref name="ahead"/> has as many in flight as it reads ahead, or no split is left.</summary>
    private void FillAhead(AheadReads ahead)
    {
        // The lanes its own reads take, made at the first, so that no split read ahead makes one: a lane is made
        // as the first's, its variant keys among what it copies, set by then. A read taken from the pool makes one
        // when none is free, and so does each of a scan of rows, which may stop before it has as many in flight.
        if (!ahead.Made)
        {
            ahead.Made = true;
            while (!ahead.ForRows && ahead.MadeCount < ahead.Base + 1)
            {
                ahead.Keep(NextLane());
            }
        }

        // The split the consumer asks for now, its read landed, which a scan of rows counts in flight until it is delivered.
        int asked = _currentLane is null ? 0 : 1;
        while (!_drained && ahead.MayStart(asked, _started - ahead.Count - asked))
        {
            if (!TryNextSplit(out RowRange split))
            {
                _drained = true;
                ahead.Settle();
                return;
            }

            long sequence = _started++;
            Lane lane = ahead.TakeFree() ?? ahead.Track(NextLane());
            lane.Rows = split;
            lane.Sequence = sequence;
            PlanAlong(lane);
            lane.Context.Batch = sequence;
            if (_take is not null && !_filterProven)
            {
                SplitExecution.Alone(lane.Context, split);
            }
            else
            {
                SplitExecution.Window(lane.Context, _cursor.Plan, split);
            }

            lane.Context.Reads(Scanned, _take, alone: _cursor.Reverse && lane.Sequence == 0);

            try
            {
                Register(lane.Context, split);
            }
            catch
            {
                ResetAfterFailure(lane);
                throw;
            }

            ahead.Add(lane, ReadAheadAsync(lane, ahead));
        }
    }

    /// <summary>
    /// A split's read, started ahead: its claims, then the read of what it claimed, published at once
    /// for the splits after it, made while it waits for a segment an earlier split is reading rather
    /// than reading it twice. Its frame kept, as the scan's own steps keep theirs: a split read ahead allocates nothing.
    /// </summary>
    [AsyncMethodBuilder(typeof(KeptAsyncMethodBuilder))]
    private async ValueTask ReadAheadAsync(Lane lane, AheadReads ahead)
    {
        try
        {
            if (ahead.Beside)
            {
                await Execution.Lanes.Leave();
            }

            bool along = true;
            while (_segments.Claim(lane.Context.Segments, lane.Sequence, lane, along && lane.Context.Along is { } specs ? specs.Specs : default, along && lane.Context.Along is { } batches ? batches.Batches : default))
            {
                along = false;
                await _segments.ReadOwnAsync(lane.Context.Segments, lane.Sequence, _source, lane.Context.OwnSegments(), _metrics, _token)
                    .ConfigureAwait(false);
                await lane.ReadByOthersAsync().ConfigureAwait(false);
            }

            // The segments read along are in the set, claimed by the first claim: what named them goes back.
            lane.Context.Along?.Clear();
            bool read = NoteRequests(lane.Context);
            long began = read && ahead.ForRows ? Stopwatch.GetTimestamp() : 0;
            ValueTask reading = ReadAsync(lane.Context.Segments, read);
            if (began != 0)
            {
                ahead.Beside = reading.IsCompleted && Stopwatch.GetTimestamp() - began > BesideTicks;
            }

            await reading.ConfigureAwait(false);
            if (read)
            {
                _segments.Publish(lane.Context.Segments, lane.Sequence);
            }
        }
        catch (Exception error)
        {
            GiveUpRead(lane, error);
            ResetAfterFailure(lane);
            throw;
        }
    }

    /// <summary>The reads still in flight awaited, their failures counted, and every lane released.</summary>
    private async Task DisposeAheadAsync(AheadReads ahead)
    {
        ReleaseCurrent();
        while (ahead.Count > 0)
        {
            (Lane lane, ValueTask read) = ahead.TakeOldest();
            try
            {
                await read.ConfigureAwait(false);
            }
            catch (Exception failure) when (failure is not OutOfMemoryException)
            {
                // A read nobody waits for has no one to report to, and its own failure reset its lane.
                VortexTelemetry.LetGo(failure, "scan.read_ahead");
                continue;
            }

            lane.Context.ResetBatch();
        }

        DisposeLanes();
    }

    /// <summary>What a scan keeps beside its first lane: <see cref="AheadReads"/> or <see cref="LaneWindow"/>, never both.</summary>
    private abstract class LaneExtras
    {
        // A field, whose own fields the scan sets one by one before its first batch.
        internal LaneBinding Bound;
    }

    /// <summary>
    /// What each lane of the scan is bound to as it is made: the scan's own, never a lane's. The context of a lane at work says
    /// something else for a while: its filter's pass reads a variant's keys alone, and a layout's reader hides the live blocks
    /// from those under it. Taken from the first lane in the middle of such a pass, a lane made beside it decoded the rows'
    /// variants as their keys, and its question failed.
    /// </summary>
    private struct LaneBinding
    {
        internal VortexFile File;
        internal bool KeepEncodings;
        internal Indexes.VariantKeyReads? VariantKeys;
        internal ApartVariants VariantsApart;
        internal Types.Variants.ApartKeys? ApartKeys;
        internal bool FewRowsOfChunks;
        internal Types.Variants.TakenVariants? TakenVariants;
        internal ZoneKeyReads? ZoneKeys;
    }

    /// <summary>What a test runs in the middle of a filter's pass, its lane's context reading a variant's keys alone.</summary>
    internal static Action? FilterPassHeld;

    /// <summary>What a test runs each time a scan makes another lane.</summary>
    internal static Action? LaneMade;

    /// <summary>
    /// The lanes of a scan of several: every lane made so far, and those holding no split, the one
    /// freed last on top, so that a split takes the lane whose blocks and caches are warmest and the
    /// scan makes only as many lanes as it has splits in flight, rather than one per slot of its
    /// window; and what a split's lane has held at most once decoded, which bounds how many splits
    /// may be in flight (see <see cref="Pump"/>).
    /// </summary>
    private sealed class LaneWindow : LaneExtras
    {
        // Every lane made, the idle ones first, the one freed last at the top of them, then those
        // holding a split: one array for both, the scan's allocation being held to a ceiling.
        private Lane[] _made;

        /// <summary>The consumer that takes batches over, past the scan's next step; null for none.</summary>
        internal BatchHandover? Handover;

        /// <summary>The session's lanes a split's decode takes one of, beside the consumer (see the scan's <c>_free</c>).</summary>
        internal Execution.LaneBudget SessionLanes = null!;

        /// <summary>
        /// The reads the scan may still start: its lanes, a take's window being wider, so that what it reads at once is what
        /// its degree says; under the lock of the splits in flight.
        /// </summary>
        internal int ReadSlots;

        /// <summary>
        /// The splits in flight at most that may be decoded, which their lanes' blocks bound further (<see cref="Budget"/>):
        /// every one, but for a scan that reads further than it decodes.
        /// </summary>
        internal int Decoded;

        /// <summary>
        /// The splits a scan of rows over a source whose read is a round trip has in flight at most, read or decoded, reached
        /// as its consumer takes batches (<see cref="ReadAheadPool.Reached"/>); 0 for a scan that reads those it decodes.
        /// </summary>
        internal int ReadAhead;

        /// <summary>
        /// The first split too far ahead of the consumer to be decoded: read, it waits for the consumer to come nearer, since
        /// its bytes as read take a fraction of what its decoded blocks would. Under the lock of the splits in flight.
        /// </summary>
        internal long Decodable = long.MaxValue;

        /// <summary>The splits assigned and waiting for a read slot, the last ones started; under the lock of the splits in flight.</summary>
        internal int Queued;

        /// <summary>The lanes whose batches the consumer took and has not given back, oldest first.</summary>
        internal List<Lane>? Handed;

        /// <summary>Completed once a split under way ends, for a consumer that waits for the room it holds; under the lock.</summary>
        internal TaskCompletionSource? Settling;

        /// <summary>A split under way ended, or was left to the consumer. Under the lock.</summary>
        internal void Settled()
        {
            Settling?.TrySetResult();
            Settling = null;
        }

        /// <summary>
        /// The lock the pump and the lanes hand splits over under, lent by the process (see
        /// <see cref="LaneGates"/>): a lock of the scan's own allocates the first time a lane hands
        /// off while the consumer pumps, or blocks waiting for it, which the scan would pay part way,
        /// after its first batch.
        /// </summary>
        internal Lock Gate { get; }

        /// <summary>Gives the lock back to the process, once, when no lane runs.</summary>
        internal void ReturnGate()
        {
            if (_lent)
            {
                _lent = false;
                LaneGates.Return(Gate);
            }
        }

        private bool _lent = true;
        private int _idleCount;

        /// <summary>The lanes that hold no split, the first ones (<see cref="LaneAt"/>). Under the lock.</summary>
        internal int IdleCount => _idleCount;

        private double _splitBytes;
        private double _splitShare;
        private int _measured;

        // What a split run here cost, read and decode, smoothed over the splits so far; ticks.
        private long _inlineRead;
        private long _inlineDecode;
        private int _inlineRuns;
        private readonly bool _readsCopies;

        /// <param name="window">The splits the scan may have in flight at most, so the lanes it may make.</param>
        /// <param name="guessedSplitBytes">The bytes a split is guessed to hold until the first is delivered.</param>
        /// <param name="inline">Whether the consumer runs the first splits itself.</param>
        /// <param name="readsCopies">Whether a read copies the bytes out of the file rather than handing them out where they lie.</param>
        internal LaneWindow(int window, double guessedSplitBytes, bool inline, bool readsCopies)
        {
            Gate = LaneGates.RentLock();
            _made = new Lane[window];
            _splitBytes = Math.Max(1, guessedSplitBytes);
            _splitShare = _splitBytes / GuessedClassBytes;
            Inline = inline;
            _readsCopies = readsCopies;
        }

        /// <summary>
        /// Whether the consumer runs the next split itself rather than the lanes: from the first split,
        /// when it is guessed small and read without a round trip, until a split run so costs more
        /// than a trip through the lanes saves.
        /// </summary>
        internal bool Inline { get; private set; }

        /// <summary>When the decode of the split the consumer runs began, in <see cref="Stopwatch"/> ticks.</summary>
        internal long Decoding;

        /// <summary>
        /// Takes in what a split run by the consumer cost: once the split as a whole costs more than
        /// the lanes cost it, or what lanes would run of it side by side more than they add to it, the
        /// splits after it go to the lanes. The first split pays for what the scan touches first, the
        /// column's layout parsed and its buffers made, and decides alone only when it is far over.
        /// </summary>
        /// <remarks>
        /// Lanes run side by side what a split costs but a copy out of the file: a local file is read
        /// one read at a time whichever lane makes it, and on many lanes each waits for the others',
        /// which costs them about half of it again. Over a source that copies, what lanes would gain is
        /// therefore the decode less half the read; over one that hands the bytes out where they lie,
        /// the whole split.
        /// </remarks>
        /// <param name="read">The ticks from the split's start to its bytes being in.</param>
        /// <param name="decode">The ticks of its decode.</param>
        internal void NoteInline(long read, long decode)
        {
            if (_inlineRuns++ == 0)
            {
                Inline = read + decode <= 4 * InlineSplitTicks;
                return;
            }

            // A quarter of each new split: a handful of splits settle it, and one slow split does not.
            _inlineRead = _inlineRuns == 2 ? read : _inlineRead + ((read - _inlineRead) / 4);
            _inlineDecode = _inlineRuns == 2 ? decode : _inlineDecode + ((decode - _inlineDecode) / 4);
            long sideBySide = _readsCopies ? _inlineDecode - (_inlineRead / 2) : _inlineRead + _inlineDecode;
            Inline = _inlineRead + _inlineDecode <= InlineSplitTicks && sideBySide <= InlineSideBySideTicks;
        }

        /// <summary>The lanes made so far.</summary>
        internal int Count { get; private set; }

        /// <summary>Lane <paramref name="index"/> of those made.</summary>
        internal Lane LaneAt(int index) => _made[index];

        /// <summary>
        /// Counts <paramref name="lane"/> among those made, holding a split, and returns it: past the window only when the
        /// consumer holds batches taken over, whose lanes hold no split in flight.
        /// </summary>
        internal Lane Add(Lane lane)
        {
            if (Count == _made.Length)
            {
                Array.Resize(ref _made, _made.Length * 2);
            }

            return _made[Count++] = lane;
        }

        /// <summary>The lane freed last, which now holds a split, or null when every lane made holds one.</summary>
        internal Lane? TakeIdle() => _idleCount > 0 ? _made[--_idleCount] : null;

        /// <summary>
        /// Takes <paramref name="lane"/>, which holds no split, off the lanes made: one the consumer held past the window,
        /// whose blocks would otherwise stay idle with it.
        /// </summary>
        internal void Remove(Lane lane)
        {
            int at = Array.IndexOf(_made, lane, _idleCount, Count - _idleCount);
            Debug.Assert(at >= 0, "A lane is removed once, while it is not idle.");
            _made[at] = _made[--Count];
            _made[Count] = null!;
        }

        /// <summary>Puts a lane that holds no split on top of the idle ones.</summary>
        internal void Return(Lane lane)
        {
            int at = Array.IndexOf(_made, lane, _idleCount, Count - _idleCount);
            Debug.Assert(at >= 0, "A lane is returned once, while it holds a split.");
            _made[at] = _made[_idleCount];
            _made[_idleCount++] = lane;
        }

        /// <summary>
        /// Whether the split numbered <paramref name="sequence"/> is measured: the first few, then
        /// one in sixteen, since a measure walks every block of the lane on the consumer's thread.
        /// </summary>
        internal bool Measures(long sequence) => _measured < 4 || (sequence & 15) == 0;

        /// <summary>
        /// Takes in what a lane holds once its split is decoded, its idle blocks with it: what
        /// another split in flight would hold. The largest of the splits measured so far counts,
        /// and the first replaces the guess.
        /// </summary>
        internal void Measure(long bytes, double classShare)
        {
            _splitBytes = _measured > 0 ? Math.Max(_splitBytes, bytes) : bytes;
            _splitShare = _measured > 0 ? Math.Max(_splitShare, classShare) : classShare;
            _measured++;
        }

        /// <summary>
        /// How many splits may be in flight (<see cref="InFlightSplits"/>), of the bytes and the share of a size class a
        /// split's lane was measured to hold; a scan whose consumer shares windows ahead holds as many as its window.
        /// </summary>
        internal int Budget(int window) => InFlightSplits(_splitBytes, _splitShare, window, Handover is { Ahead: not null });

        /// <summary>The bytes a split's lane holds once decoded, the most measured so far, or the guess before.</summary>
        internal double SplitBytes => _splitBytes;

        /// <summary>Whether a split's lane was measured yet: before, <see cref="SplitBytes"/> is a guess by the schema.</summary>
        internal bool Measured => _measured > 0;
    }

    /// <summary>
    /// The reads a scan of one lane has in flight ahead of the split it decodes: each on a lane of
    /// its own, taken from those holding no split, the reads in the order of their splits, oldest
    /// first. Its own <see cref="Base"/> of them, and past it as many as it takes from the
    /// <see cref="Pool"/> its pass's lanes that finished gave up, each given back once its read lands.
    /// A lane is made for a read that finds none free: as many as the reads in flight and the split
    /// being decoded need, where lanes taken in turn made one for each place the reads could reach.
    /// </summary>
    private sealed class AheadReads : LaneExtras
    {
        private readonly Lane?[] _inFlight;
        private readonly Lane?[] _idle;
        private int _idleCount;
        private int _first;

        internal AheadReads(int depth, int borrowable, ReadAheadPool? pool, bool forRows)
        {
            Base = depth;
            ForRows = forRows;
            _beside = forRows;
            Pool = borrowable > 0 ? pool : null;
            int most = depth + (Pool is null ? 0 : borrowable);
            Lanes = new Lane?[most + 1];
            Reads = new ValueTask[most];
            _inFlight = new Lane?[most];
            _idle = new Lane?[most + 1];
        }

        /// <summary>Every lane made, the scan's first lane first.</summary>
        internal Lane?[] Lanes { get; }

        /// <summary>How many lanes were made.</summary>
        internal int MadeCount { get; private set; }

        internal ValueTask[] Reads { get; }

        /// <summary>The reads the scan has in flight of its own.</summary>
        internal int Base { get; }

        /// <summary>
        /// Whether the scan's rows go to its consumer: its reads in flight then grow as it takes batches
        /// (<see cref="ReadAheadPool.Reached"/>).
        /// </summary>
        internal bool ForRows { get; }

        /// <summary>
        /// Whether a scan of rows reads beside its consumer, on threads of the pool, two splits in flight at most: at its
        /// start, and for as long as the last read begun waited for nothing and cost its thread more than
        /// <see cref="BesideTicks"/>, a copy out of a local file or a cache, its frames opened. A core's work, such a read
        /// overlaps the consumer's decode only on another thread, and further ones would hold memory and gain nothing. The
        /// reads of a store that answers later overlap whoever asks for them, as many as the scan reaches.
        /// </summary>
        /// <remarks>
        /// A dataset's question scans object after object, a few splits each: beside from the first read, the 2,000 last
        /// lines of a day took 65 ms where a scan that measured its own first reads took 107.
        /// </remarks>
        internal bool Beside
        {
            get => Volatile.Read(ref _beside);
            set => Volatile.Write(ref _beside, value);
        }

        private bool _beside;

        /// <summary>The splits the pass's lanes that finished gave up; null for none.</summary>
        internal ReadAheadPool? Pool { get; }

        /// <summary>The splits taken from the pool and not given back.</summary>
        internal int Borrowed { get; private set; }

        /// <summary>Whether the first lanes were made.</summary>
        internal bool Made { get; set; }

        /// <summary>The reads in flight.</summary>
        internal int Count { get; private set; }

        /// <summary>Notes <paramref name="lane"/>, made, as one of the scan's, holding no split.</summary>
        internal void Keep(Lane lane) => Free(Track(lane));

        /// <summary>Notes <paramref name="lane"/>, made, as one of the scan's, which its disposal returns.</summary>
        internal Lane Track(Lane lane)
        {
            Lanes[MadeCount++] = lane;
            return lane;
        }

        /// <summary>A lane holding no split; null when none is.</summary>
        internal Lane? TakeFree()
        {
            if (_idleCount == 0)
            {
                return null;
            }

            Lane lane = _idle[--_idleCount]!;
            _idle[_idleCount] = null;
            return lane;
        }

        /// <summary>Takes <paramref name="lane"/> back, holding no split.</summary>
        internal void Free(Lane lane) => _idle[_idleCount++] = lane;

        /// <summary>
        /// Whether another read may start, one of its own or one taken from the pool, once the consumer took
        /// <paramref name="delivered"/> batches, <paramref name="asked"/> more being read and decoded for it.
        /// </summary>
        internal bool MayStart(int asked, long delivered)
        {
            if (ForRows ? Count + asked < (Beside ? Math.Min(Base, ReadAheadSplits) : ReadAheadPool.Reached(Base, delivered)) : Count < Base)
            {
                return true;
            }

            if (Count < Reads.Length && Pool is { } pool && pool.TryTake())
            {
                Borrowed++;
                return true;
            }

            return false;
        }

        /// <summary>Gives the pool back the splits taken past the reads in flight beyond its own.</summary>
        internal void Settle()
        {
            for (; Borrowed > Math.Max(0, Count - Base); Borrowed--)
            {
                Pool!.Give(1);
            }
        }

        internal void Add(Lane lane, ValueTask read)
        {
            int at = (_first + Count) % Reads.Length;
            Reads[at] = read;
            _inFlight[at] = lane;
            Count++;
        }

        /// <summary>The read at place <paramref name="at"/> of those in flight, the oldest first, to be awaited now: none is left of it.</summary>
        internal (Lane Lane, ValueTask Read) TakeRead(int at)
        {
            int place = (_first + at) % Reads.Length;
            ValueTask read = Reads[place];
            Reads[place] = default;
            return (_inFlight[place]!, read);
        }

        /// <summary>The oldest read in flight and its lane; what it took of the pool goes back once it lands (<see cref="Settle"/>).</summary>
        internal (Lane Lane, ValueTask Read) TakeOldest()
        {
            Lane lane = _inFlight[_first]!;
            ValueTask read = Reads[_first];
            Reads[_first] = default;
            _inFlight[_first] = null;
            _first = (_first + 1) % Reads.Length;
            Count--;
            return (lane, read);
        }
    }

    /// <summary>Releases everything, whether the enumeration finished, threw, or was abandoned.</summary>
    /// <returns>A task that completes once every in-flight split has been observed and released.</returns>
    public ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return default;
        }

        _disposed = true;
        _drained = true;
        _away.Dispose();
        if (_extras is LaneWindow)
        {
            using (EnterLanes())
            {
                // Whoever was letting the lanes' batches go is done, and nobody else begins (LetAheadGo).
            }
        }

        if (_extras is LaneWindow { Handover: { Borrowed: > 0 } handover })
        {
            GiveBackAhead(handover, 0);
        }

        // First, so that a split in flight waits for no read ahead: those of a scan alone end here.
        ValueTask reads = ReadAhead?.DisposeAsync() ?? default;
        return reads.IsCompletedSuccessfully ? DisposeSplitsAsync() : DisposeAfterAsync(reads);
    }

    /// <summary>Releases the splits once the reads ahead of them have ended.</summary>
    private async ValueTask DisposeAfterAsync(ValueTask reads)
    {
        try
        {
            await reads.ConfigureAwait(false);
        }
        finally
        {
            await DisposeSplitsAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Observes the splits in flight and releases them, the current batch and the lanes.</summary>
    private ValueTask DisposeSplitsAsync()
    {
        if (Ahead is { Count: > 0 } ahead)
        {
            return new ValueTask(DisposeAheadAsync(ahead));
        }

        if (HasPendingWork())
        {
            return new ValueTask(DisposePipelinedAsync());
        }

        ReleaseCurrent();
        DisposeLanes();
        return default;
    }

    // ------------------------------------------------------------------------------ the two phases

    /// <summary>
    /// Gives the batch of <paramref name="lane"/>, just started, the small segments of the splits ahead to read along with
    /// its own, once no more than half of <see cref="AlongSplits"/> are left ahead of it: those that take
    /// <see cref="AlongSegmentBytes"/> at most of the next splits that read nothing of their own, and that no split that
    /// does asks for (<see cref="AlongWalk"/>), as many as <see cref="AlongBytes"/> hold, each for the batch that will ask
    /// for it, which then finds it held. The walk ahead takes the live splits in the order the scan takes them, so that the
    /// j-th split past the batch is batch <c>n + j</c>.
    /// </summary>
    private void PlanAlong(Lane lane)
    {
        lane.Context.Along?.Clear();
        long batch = lane.Sequence;
        if (_along is not { } walk)
        {
            if (!_readsAlong)
            {
                return;
            }

            // The walk is made for the first batch with a live split past it: the scan of a needle, whose split is the one
            // it reads, rents nothing for it.
            SplitCursor probe = _cursor;
            if (!TryAlong(ref probe, out _))
            {
                return;
            }

            walk = _along = AlongWalk.Begin(ScanContexts.Shared.Rent(lane.Context.File, _room.Account));
        }

        if (walk.Batch <= batch)
        {
            walk.Cursor = _cursor;
            walk.Batch = batch + 1;
        }

        if (walk.Batch - batch > AlongSplits / 2 || walk.Stopped)
        {
            return;
        }

        SegmentRequestSet ahead = walk.Context!.Segments;
        LayoutNode root = _tree.Root;
        long bytes = 0;
        walk.Restart();
        try
        {
            // The batch's own segments, which a segment ahead lying near one is read with: the large ones the first split
            // ahead may share, the small ones taken.
            RegisterAhead(ahead, lane, root, lane.Rows);
            for (int s = 0; s < ahead.Count; s++)
            {
                if (!ahead.IsFilled(s))
                {
                    Serialization.Schemas.SegmentSpec spec = ahead.GetSpec(s);
                    walk.AddOwn(spec.Offset, spec.Offset + spec.Length);
                    if (spec.Length > AlongSegmentBytes)
                    {
                        walk.AddLarge(in spec);
                    }
                    else
                    {
                        walk.Take(in spec);
                    }
                }
            }

            for (int walked = 0;
                bytes < AlongBytes && walk.Batch - batch <= AlongSplits && (walked < AlongWalk.ProbeSplits || !walk.Candidates.IsEmpty) &&
                TryAlong(ref walk.Cursor, out RowRange split);
                walked++)
            {
                // A split that reads a large segment of its own takes its small ones, and so does a split that shares one
                // taken: the others are read along, for batches that then wait for bytes already asked (AlongWalk).
                RegisterAhead(ahead, lane, root, split);
                walk.NextSplit();
                bool reads = false;
                for (int s = 0; s < ahead.Count; s++)
                {
                    Serialization.Schemas.SegmentSpec spec = ahead.GetSpec(s);
                    if (spec.Length > AlongSegmentBytes && !ahead.IsFilled(s))
                    {
                        reads |= walk.AddLarge(in spec);
                    }
                }

                for (int s = 0; s < ahead.Count; s++)
                {
                    Serialization.Schemas.SegmentSpec spec = ahead.GetSpec(s);
                    if (spec.Length > AlongSegmentBytes || ahead.IsFilled(s))
                    {
                        continue;
                    }

                    if (reads || walk.TakenBefore(in spec))
                    {
                        walk.Take(in spec);
                    }
                    else
                    {
                        walk.AddCandidate(in spec, walk.Batch);
                        bytes += spec.Length;
                    }
                }

                walk.Batch++;
            }
        }
        finally
        {
            ahead.Release();
            ahead.VariantKeys = null;
            ahead.ZoneKeys = null;
            ahead.Granules = null;
        }

        // In the order of the file, the segments ahead whose gaps to one another a read bridges, a chain of them read as
        // one run: one of several splits saves a request each, and one that a segment of the batch's own lies near costs
        // none. A segment alone, far from all, would be a request of its own, and stays its split's.
        Span<(Serialization.Schemas.SegmentSpec Spec, long Batch)> candidates = walk.Candidates;
        int kept = 0;
        for (int c = 0; c < candidates.Length; c++)
        {
            if (candidates[c].Batch >= 0)
            {
                candidates[kept++] = candidates[c];
            }
        }

        candidates = candidates[..kept];
        candidates.Sort(static (left, right) => left.Spec.Offset.CompareTo(right.Spec.Offset));
        bool found = false;
        for (int first = 0; first < candidates.Length;)
        {
            int end = first + 1;
            ulong reach = candidates[first].Spec.Offset + candidates[first].Spec.Length;
            while (end < candidates.Length && candidates[end].Spec.Offset <= reach + AlongGapBytes)
            {
                reach = Math.Max(reach, candidates[end].Spec.Offset + candidates[end].Spec.Length);
                end++;
            }

            if (end - first > 1 || NearOwn(walk, candidates[first].Spec.Offset, reach))
            {
                ScanContext.AlongSegments along = lane.Context.Along ??= new ScanContext.AlongSegments();
                for (int c = first; c < end; c++)
                {
                    along.Add(in candidates[c].Spec, candidates[c].Batch);
                }

                found = true;
            }

            first = end;
        }

        // A file whose splits each read a segment of their own, or take every small one, as one of wide chunks a split,
        // gives nothing to read along: the walk stops rather than register the splits ahead of every window again.
        walk.Stopped = !found;
    }

    /// <summary>
    /// The segments of <paramref name="rows"/> the scan would ask for, registered in <paramref name="ahead"/>, emptied first,
    /// those the file's tail holds filled: no batch asks the source for them.
    /// </summary>
    private void RegisterAhead(SegmentRequestSet ahead, Lane lane, LayoutNode root, RowRange rows)
    {
        ahead.Release();
        ahead.VariantKeys = lane.Context.VariantKeys;
        ahead.ZoneKeys = lane.Context.ZoneKeys;
        ahead.Granules = lane.Context.Granules;
        LayoutReaderTable.Require(in root).RegisterSegments(in root, rows, in _mask, ahead);
        VortexFile.FillFromTail(_source, ahead);
    }

    /// <summary>Whether a segment of the batch's own lies within a bridged gap of the bytes from <paramref name="start"/> to <paramref name="end"/>.</summary>
    private static bool NearOwn(AlongWalk walk, ulong start, ulong end)
    {
        foreach ((ulong ownStart, ulong ownEnd) in walk.Own)
        {
            if (ownStart <= end + AlongGapBytes && start <= ownEnd + AlongGapBytes)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The next split past <paramref name="cursor"/>, a copy of the scan's, that the scan reads, as <see cref="TryNextSplit"/>
    /// takes it: widened as the scan widens it, and past a dead split, on to the split of the next live block, as
    /// <see cref="SkipDead"/> moves the scan.
    /// </summary>
    private bool TryAlong(ref SplitCursor cursor, out RowRange split)
    {
        while (cursor.TryNext(out split))
        {
            if (_live is null || _live.AnyLive(split))
            {
                if (_widenRows != 0)
                {
                    Widen(ref cursor, ref split, counted: false);
                }

                return true;
            }

            if (!cursor.Reverse)
            {
                cursor.SkipTo(NextLiveRow(split));
            }
        }

        return false;
    }

    /// <summary>
    /// Advances to the next split the mask of live blocks does not rule out.
    /// </summary>
    /// <remarks>
    /// The prune happens here, before RegisterSegments, which is the whole point: a split the mask
    /// excludes costs no segment registration and therefore no bytes read. Skipping is a
    /// synchronous loop over the cursor because the mask answers from memory: it was refined once,
    /// before the first batch, by every structure the file carries, so a split asks it a single
    /// question rather than asking each pruner in turn.
    /// </remarks>
    private bool TryNextSplit(out RowRange split)
    {
        while (_cursor.TryNext(out split))
        {
            // A take's own skip comes first: a step through its rows, or for the rows an exact
            // index proved, which a descending walk reads backwards, a binary search; the mask
            // reads the bit or two the split overlaps. A caller's take never held the rows it
            // skips; rows an exact index proved outside the filter are pruned by that index.
            if (_take is not null && !(_filterProven ? _take.Touches(split) : _take.Touches(split, ref _takeAt)))
            {
                if (_filterProven)
                {
                    NotePruned(split);
                }

                continue;
            }

            // The dead blocks of a split that is read are pruned too: their rows are decoded only
            // because the split runs into them.
            NotePruned(split);
            if (_live is null || _live.AnyLive(split))
            {
                if (_widenRows != 0)
                {
                    Widen(ref split);
                }
                else if (_take is not null && !_filterProven)
                {
                    WidenTake(ref split);
                }

                return true;
            }

            if (_take is null && !_cursor.Reverse)
            {
                SkipDead(split);
            }
        }

        return false;
    }

    /// <summary>
    /// Moves the walk past a dead split on to the split that holds the next live block, the blocks between counted as
    /// pruned at once: every one of them is dead, and no take asks for a row of them. A forward walk only; the cursor of a
    /// reverse one does not move.
    /// </summary>
    private void SkipDead(RowRange split)
    {
        long row = NextLiveRow(split);
        if (row <= split.End)
        {
            return;
        }

        SplitPlan plan = _cursor.Plan;
        long end = plan.BoundaryAt(plan.BoundaryCount - 1);
        long resume = row >= end ? end : plan.SplitOf(row).Start;
        if (resume <= split.End)
        {
            return;
        }

        if (_metrics is not null && GoesOnFrom is null)
        {
            _metrics.AddBlocksPruned(_prunedBlocks.Add(new RowRange(split.End, resume)));
        }

        _cursor.SkipTo(row);
    }

    /// <summary>The first row of the first live block from the end of <paramref name="split"/> on, or <see cref="long.MaxValue"/> when none lives.</summary>
    private long NextLiveRow(RowRange split)
    {
        BlockMask live = _live!;
        long blockRows = live.BlockRows;
        int next = live.NextLive((int)Math.Min((split.End + blockRows - 1) / blockRows, live.BlockCount));
        return next >= live.BlockCount ? long.MaxValue : next * blockRows;
    }

    /// <summary>
    /// Extends a split of a take over the splits after it, up to the last one before the end of the
    /// window the plan puts it in that holds taken rows, so the window's taken rows are read as one
    /// batch.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A take is cut zone by zone so that a zone holding none of its rows is neither read nor
    /// decoded, which leaves a sparse take a split per row or two, each paying a batch, a walk of
    /// the layout and a trip through the lanes. The zones of one window lie in the chunks of one
    /// span, the plan's spans ending where any column's chunk does, so a run reads the same
    /// segments however many of them it covers; and an encoding decodes the rows a run selects, or
    /// the window that holds them, whichever zones lie between. A zone that holds no taken row is
    /// therefore spanned rather than ending the run, and decoded by nothing: the run ends at the
    /// last zone of the window that holds one, and at a dead zone, which the mask says no row of
    /// is wanted.
    /// </para>
    /// <para>
    /// On several lanes the <see cref="TakeRunRows"/>th taken row ends the run too: a take of a few
    /// chunks would otherwise be a split a chunk, fewer than the lanes.
    /// </para>
    /// </remarks>
    private void WidenTake(ref RowRange split)
    {
        RowSelection take = _take!;
        _cursor.Plan.WindowOf(split.Start, out int lead, out int span);
        long end = split.Start - lead + span;
        int most = _lanes.Length > 1 ? TakeRunRows : int.MaxValue;
        int held = take.CountIn(split, ref _takeAt);
        SplitCursor probe = _cursor;
        long reach = split.End;
        while (held < most)
        {
            if (!probe.TryNext(out RowRange next) || next.Start != reach || next.End > end ||
                (_live is not null && !_live.AnyLive(next)))
            {
                return;
            }

            reach = next.End;
            int rows = take.CountIn(next, ref _takeAt);
            if (rows == 0)
            {
                continue;
            }

            NotePruned(next);
            held += rows;
            split = new RowRange(split.Start, reach);
            _cursor = probe;
        }
    }

    /// <summary>
    /// The taken rows past which a run of a take on several lanes stops: a split's fixed cost is
    /// paid by then, and a small take still leaves the lanes splits enough to share.
    /// </summary>
    private const int TakeRunRows = 16;

    /// <summary>
    /// Extends a split the zone maps prove whole over the splits after it that they prove whole
    /// too, up to <see cref="_widenRows"/> and the end of the window the plan puts it in, so the
    /// run is read as one batch.
    /// </summary>
    /// <remarks>
    /// The lanes take splits in turn, and a chunk read a zone at a time has every lane but one
    /// waiting on the one that decodes it; read as one split, the chunk is one lane's work. The
    /// window bounds the run as it bounds a scan's batch, and keeps it inside its span. Each split
    /// taken in counts as proven, the unit the scan's counters are kept in.
    /// </remarks>
    private void Widen(ref RowRange split) => Widen(ref _cursor, ref split, counted: true);

    /// <summary>
    /// <see cref="Widen(ref RowRange)"/> on <paramref name="cursor"/>, the scan's or the walk ahead's, which widens the
    /// splits it takes as the scan will and counts nothing.
    /// </summary>
    private void Widen(ref SplitCursor cursor, ref RowRange split, bool counted)
    {
        if (!_evaluator!.Zones!.MustMatch(split))
        {
            return;
        }

        ZonePruner zones = _evaluator.Zones;
        cursor.Plan.WindowOf(split.Start, out int lead, out int span);
        long end = Math.Min(split.Start - lead + span, split.Start + _widenRows);
        while (true)
        {
            SplitCursor probe = cursor;
            if (!probe.TryNext(out RowRange next) || next.Start != split.End || next.End > end ||
                !zones.MustMatch(next))
            {
                return;
            }

            if (counted)
            {
                NotePruned(next);
                _metrics?.AddSplitProven();
            }

            split = new RowRange(split.Start, next.End);
            cursor = probe;
        }
    }

    private void NotePruned(RowRange split)
    {
        if (_metrics is not null && GoesOnFrom is null)
        {
            _metrics.AddBlocksPruned(_prunedBlocks.Add(split, Wanted, _live, Proven, alive: false));
        }
    }

    /// <summary>The rows a caller's take asks for, or null; not the rows an exact index proved.</summary>
    private RowSelection? Wanted => _filterProven ? null : _take;

    /// <summary>The rows an exact index proved the filter selects, or null.</summary>
    private RowSelection? Proven => _filterProven ? _take : null;

    private void Register(ScanContext context, RowRange rows)
    {
        ReadAhead?.Enter(rows);
        SplitExecution.Register(context, _tree, in _mask, rows, _take);
        VortexFile.FillFromTail(_source, context.Segments);
    }

    /// <summary>What reads the scan's segments ahead of its splits; null when the scan reads them itself.</summary>
    private SegmentsAhead.Range? ReadAhead => _source as SegmentsAhead.Range;

    /// <summary>
    /// Adds what the batch is about to ask of the source to the scan's sink: the segments it
    /// registered that the scan does not hold, and their bytes, counted at the asking -- a session
    /// cache may serve some without a read.
    /// </summary>
    /// <returns>Whether there is anything to ask.</returns>
    private bool NoteRequests(ScanContext context) => ScanCounters.Note(_metrics, context.Segments);

    /// <summary>Reads what the scan does not hold, or completes the set when it holds everything.</summary>
    private ValueTask ReadAsync(SegmentRequestSet segments, bool read)
    {
        if (read)
        {
            return _source.ReadManyAsync(segments, _token);
        }

        segments.Complete();
        return default;
    }

    /// <summary>
    /// Executes the split and applies the filter, in two passes when the filter can be answered on
    /// its own -- by its column's encoding, or evaluated over its own columns -- and else in one, the
    /// filter then gathering the rows it keeps out of every column. The take's rows are pushed down
    /// the layout tree by <see cref="SplitExecution.Execute"/>, the one place that does it, shared
    /// with the scan's terminals so that a count and a batch cannot disagree on which rows a split
    /// yields.
    /// </summary>
    private int ExecuteFiltered(Lane lane, RowRange split)
    {
        // A split the zone maps prove the filter keeps whole is delivered without the filter, pushed to its encodings or not.
        bool proven = ZoneProven(split);
        if (!proven && _push != PushDeclined && Pushable() is { } pushable)
        {
            int answered = ExecutePushed(lane, split, pushable);
            if (answered >= 0)
            {
                return answered;
            }
        }

        if (FilterReadsAlone(lane.Context, out FieldMask columns))
        {
            if (!proven)
            {
                return ExecuteLate(lane, split, in columns);
            }

            int whole = SplitExecution.Execute(lane.Context, _tree, in _mask, split, null);
            lane.ReadRoot = whole;
            return ApplyFilter(lane, whole, proven: true);
        }

        int root = SplitExecution.Execute(lane.Context, _tree, in _mask, split, _take);
        lane.ReadRoot = root;
        return ApplyFilter(lane, root, proven);
    }

    /// <summary>Whether the filter is evaluated on its own columns, read in a pass of their own.</summary>
    /// <param name="context">The lane's context, which tells whether the filter's pass reads keys of a variant apart.</param>
    /// <param name="columns">The filter's columns.</param>
    /// <remarks>
    /// Not while a comparison may still be answered by its column's encoding, which decodes nothing
    /// for the filter at all, nor with a take, whose rows are pushed down already.
    /// </remarks>
    private bool FilterReadsAlone(ScanContext context, out FieldMask columns)
    {
        // A pass of the filter's columns reads each through the root's child of its own: a file laid out whole in one flat
        // segment has none.
        if (_evaluator is not { } evaluator || _take is not null || _filterProven ||
            (_push != PushDeclined && Pushable() is not null) || _tree.Root.Encoding != LayoutEncodingId.Struct)
        {
            columns = default;
            return false;
        }

        return evaluator.TryOwnColumns(_tree.Root.DType, Shape, context.VariantKeys?.FilterPass is not null, out columns);
    }

    /// <summary>The dtype of the batches: the file's own when the projection keeps everything.</summary>
    private DType Shape => _keep.IsAll ? _tree.Root.DType : _schema;


    /// <summary>
    /// On the lanes, has the filter's own columns read in the window the plan puts the split in, as
    /// one lane reads them: decoded once for the window's splits and kept, so the projection read
    /// split by split after it finds them there, and the first splits the lanes start together do
    /// not each decode them for a comparison the encoding then declines.
    /// </summary>
    private void FilterWindow(ScanContext context, RowRange split)
    {
        if (_lanes.Length > 1)
        {
            SplitExecution.Window(context, _cursor.Plan, split);
        }
    }

    /// <summary>On the lanes, puts the split back in a window of its own for what it reads next.</summary>
    private void ProjectionWindow(ScanContext context, RowRange split)
    {
        if (_lanes.Length > 1)
        {
            SplitExecution.Alone(context, split);
        }
    }

    /// <summary>
    /// The split in two passes: the filter's columns, whole, then the projection over the rows the
    /// filter kept, and nothing more when it kept none.
    /// </summary>
    /// <remarks>
    /// A column both passes read is decoded once when its chunk spans several batches: the first
    /// pass retains the window it decodes, and the second slices or gathers it there. A chunk read
    /// whole, or through a selection, retains nothing, and the second pass decodes the kept rows of
    /// it again: a cost bounded by the rows kept, and one only a chunk no larger than its batch
    /// pays in full, which the writer cuts only for tables so wide that a filter column is a
    /// sliver of what the projection reads.
    /// </remarks>
    private int ExecuteLate(Lane lane, RowRange split, in FieldMask columns)
    {
        ScanContext context = lane.Context;
        CanonicalArena arena = context.Canonical;
        Block<byte> states = JudgeFilter(context, split, in columns, out _, out int rows);

        // Room for every row: the selection writes a slot per row before deciding. One at least: a selection of no row
        // is still one, which the default block is not.
        Block<int> kept = Blocks.Rent<int>(Math.Max(rows, 1));
        try
        {
            Span<byte> window = states;
            int count = CanonicalFilter.Select(window, kept);
            return ExecuteKept(lane, split, kept, count, rows, window);
        }
        finally
        {
            Blocks.Return(states);
            Blocks.Return(kept);
        }
    }

    /// <summary>
    /// The filter's state of each of a split's rows, <paramref name="rows"/> of them, over <paramref name="columns"/>, its own: the
    /// heavy ones read where the light ones left a row alone (<see cref="FilterSteps"/>).
    /// </summary>
    /// <param name="context">The lane's context.</param>
    /// <param name="split">The split.</param>
    /// <param name="columns">The filter's columns.</param>
    /// <param name="first">The root of what was read first.</param>
    /// <param name="rows">The split's rows.</param>
    /// <returns>The states, the caller's to give back.</returns>
    private Block<byte> JudgeFilter(ScanContext context, RowRange split, in FieldMask columns, out int first, out int rows)
    {
        CanonicalArena arena = context.Canonical;
        FilterSteps? steps = Steps;
        first = ExecuteFilterColumns(context, split, steps is null ? columns : steps.FirstColumns, out bool alone);
        rows = arena.GetNode(first).Length;
        Block<byte> states = Blocks.Rent<byte>(rows);
        bool isJudged = false;
        try
        {
            FilterEvaluator evaluator = steps?.First ?? _evaluator!;
            if (alone)
            {
                evaluator.EvaluateColumn(arena, first, rows, states);
            }
            else
            {
                evaluator.Evaluate(arena, first, rows, states);
            }

            if (steps is not null && states.AsSpan().ContainsAnyExcept(Trilean.False))
            {
                int second = ExecuteFilterColumns(context, split, steps.RestColumns, out bool secondAlone);
                steps.Rest.And(arena, second, rows, secondAlone, states);
            }

            isJudged = true;
            return states;
        }
        finally
        {
            if (!isJudged)
            {
                Blocks.Return(states);
            }
        }
    }

    // The steps of the filter, looked for by the first lane that judges a split: the lanes race on it, and make the same twice at
    // most.
    private FilterSteps? _steps;
    private bool _stepsKnown;

    /// <summary>The filter's two steps; null when it is judged at once.</summary>
    private FilterSteps? Steps
    {
        get
        {
            if (!Volatile.Read(ref _stepsKnown))
            {
                _steps = FilterSteps.For(_evaluator?.Filter, _tree);
                Volatile.Write(ref _stepsKnown, true);
            }

            return _steps;
        }
    }

    /// <summary>The first of a split's two passes: the filter's columns, whole.</summary>
    /// <param name="context">The lane's context.</param>
    /// <param name="split">The split.</param>
    /// <param name="columns">The filter's columns.</param>
    /// <param name="alone">Whether the filter has one column, read by itself rather than in a struct of it.</param>
    /// <returns>The root of what was read.</returns>
    private int ExecuteFilterColumns(ScanContext context, RowRange split, in FieldMask columns, out bool alone)
    {
        // A filter of one column reads that column alone, not a struct of it, whose dtype would be
        // derived per scan.
        alone = columns.NamedFieldCount == 1;
        int first;

        // A variant the projection reads whole is read by the filter through its keys, where its rows' variants put back
        // together cost a filter on a user's id over a week of log records 2 µs a row; the projection decodes the rows kept.
        Indexes.VariantKeyReads? projected = context.VariantKeys;
        context.VariantKeys = projected?.FilterPass ?? projected;
        FilterPassHeld?.Invoke();
        try
        {
            FilterWindow(context, split);
            if (alone)
            {
                LayoutNode column = _tree.Root.GetChild(columns.GetNamedField(0));
                FieldMask whole = FieldMask.All;
                first = LayoutReaderTable.Require(in column).Execute(in column, split, in whole, context);
            }
            else
            {
                first = SplitExecution.Execute(context, _tree, in columns, split, null);
            }
        }
        finally
        {
            context.VariantKeys = projected;
        }

        ProjectionWindow(context, split);
        return first;
    }

    /// <summary>
    /// The projection over the rows the filter kept, the filter answered already: nothing read when
    /// it kept none, the split read whole when it kept all, read whole and gathered when it kept
    /// most, and read over the kept rows alone otherwise.
    /// </summary>
    /// <param name="lane">The lane the split decodes in.</param>
    /// <param name="split">The split.</param>
    /// <param name="kept">The kept rows, in the split's space; moved into the file's when pushed down.</param>
    /// <param name="count">How many rows were kept.</param>
    /// <param name="rows">The split's rows.</param>
    /// <param name="window">The filter's state a row, where the filter was evaluated here: what a mask of the kept rows is taken from.</param>
    /// <returns>The batch's root.</returns>
    private int ExecuteKept(Lane lane, RowRange split, Block<int> kept, int count, int rows, ReadOnlySpan<byte> window = default)
    {
        ScanContext context = lane.Context;
        CanonicalArena arena = context.Canonical;
        lane.Selection = default;
        lane.Selected = 0;
        int root;
        if (count == 0)
        {
            return ExecuteNone(lane);
        }

        if (count == rows)
        {
            root = SplitExecution.Execute(context, _tree, in _keep, split, null);
        }
        else if (_evaluator!.KeepsMost(count, rows))
        {
            // A column read over most of its rows costs more than read whole and gathered, which
            // touches each row once in a kernel's stride.
            root = SplitExecution.Execute(context, _tree, in _keep, split, null);
            root = Keep(arena, root, kept.AsSpan(0, count), window);
        }
        else
        {
            // The projection reads the selection in the root's row space, which is the file's, or the split's from its
            // first row past 2^31.
            long origin = SplitExecution.FileSpace(kept, count, split);
            ScanContext.SavedSelection saved = context.ExchangeSelection(kept, count, origin);
            context.ReadsKept(_evaluator.KeptPerMille);
            try
            {
                root = SplitExecution.Execute(context, _tree, in _keep, split, null);
            }
            finally
            {
                context.ReadsKept(ScanReach.Mille);
                context.RestoreSelection(in saved);
            }
        }

        lane.ReadRoot = root;
        return ProjectionTrim.Apply(arena, root, in _keep, in _keep, _schema);
    }

    /// <summary>A split no row of which is kept, delivered as a batch of no row: nothing more of it read.</summary>
    private int ExecuteNone(Lane lane)
    {
        int root = CanonicalFill.BuildZeroed(lane.Context.Decode, Shape, 0, Validity.NonNullable);
        lane.ReadRoot = root;
        return root;
    }

    /// <summary>Nobody has asked an encoding yet.</summary>
    private const byte PushUnasked = 0;

    /// <summary>An encoding answered, so every split of this scan may ask.</summary>
    private const byte PushAnswered = 1;

    /// <summary>An encoding declined, and no later split asks again.</summary>
    private const byte PushDeclined = 2;

    /// <summary>
    /// What the predicate's column said the first time it was asked. Raced by the lanes and written
    /// with the same value by all of them, which is why it needs no lock: the answer is a property
    /// of the encoding, not of the split that happened to ask.
    /// </summary>
    private byte _push = PushUnasked;

    /// <summary>
    /// The predicate this scan offers to an encoding, worked out at the first ask: null before it,
    /// <see cref="NoPush"/> when the filter is none an encoding answers.
    /// </summary>
    private PushPlan? _pushPlan;

    /// <summary>A filter no encoding answers.</summary>
    internal static readonly PushPlan NoPush = new PushPlan(null!, null!);

    /// <summary>The most members of an <c>IN</c> offered to an encoding: past them, a hash of the decoded rows.</summary>
    private const int MostPushedMembers = 4_096;

    /// <summary>
    /// The one predicate this scan may offer to an encoding, or null when it has none to offer.
    /// </summary>
    /// <remarks>
    /// Worked out once a scan, an object of it held for every split: the predicate carries what
    /// an encoding of integers answers by, worked out from its literals once. The conditions are
    /// narrow on purpose. A conjunction is not pushed because answering one arm does not select the
    /// rows, unless both arms bound the same column, which is a range; a take is not pushed because
    /// its own selection already owns the row space; a dotted path is not pushed because only the
    /// struct reader resolves one and it resolves a name; and a function of a column is not the
    /// column, whose encoding answers for its own values.
    /// <para>
    /// A set and a prefix match are offered too: a set is a range of codes or of packed values
    /// tested as it is unpacked, and a compressed string has to be decompressed only as far as a
    /// prefix is long.
    /// </para>
    /// </remarks>
    private PushPlan? Pushable()
    {
        if (_take is not null || _filterProven)
        {
            return null;
        }

        PushPlan plan = _pushPlan ??= PlanPush(_evaluator?.Filter);
        return ReferenceEquals(plan, NoPush) ? null : plan;
    }

    /// <summary>The predicate <paramref name="filter"/> offers an encoding, or <see cref="NoPush"/>; worked out once a filter.</summary>
    /// <remarks>
    /// The scans of a question's objects share its filter, and each made its plan anew once a scan that delivers selections
    /// asked too: some 2 KB a question of a route's pods, an aggregation over a few dozen objects (2026-11-02).
    /// </remarks>
    internal static PushPlan PlanPush(VortexExpr? filter) =>
        filter is null ? Planned(null) : PushPlans.GetValue(filter, static shared => Planned(shared));

    /// <summary>The plan of each filter a scan has asked for, kept while the filter lives.</summary>
    private static readonly ConditionalWeakTable<VortexExpr, PushPlan> PushPlans = new();

    /// <summary>The predicate <paramref name="filter"/> offers an encoding, or <see cref="NoPush"/>, worked out.</summary>
    private static PushPlan Planned(VortexExpr? filter)
    {
        // A filter on a variant's path is fenced off from the pruners (VariantFilterExpr); an encoding's answer is exact, and
        // looks through the fence as the evaluator does.
        switch (Unfenced(filter))
        {
            case ComparisonExpr comparison when Target(comparison.Field) is { } target:
                return new PushPlan(target.Column, Compute.EncodedPredicate.Compare(comparison.Op, comparison.Value), target.Key);

            case LogicalExpr { IsAnd: true } both
                when Unfenced(both.Left) is ComparisonExpr left && Unfenced(both.Right) is ComparisonExpr right && Target(left.Field) is { } target && Target(right.Field) is { } other && SameTarget(target, other):
                // A range: one arm a low bound and the other a high one, in either order.
                (ComparisonExpr? low, ComparisonExpr? high) = IsLow(left.Op) && IsHigh(right.Op) ? (left, right)
                    : IsLow(right.Op) && IsHigh(left.Op) ? (right, left)
                    : (null, null);
                return low is null || high is null
                    ? NoPush
                    : Answerable(target, Compute.EncodedPredicate.Between(
                        low.Value, low.Op == ComparisonOp.GreaterOrEqual, high.Value, high.Op == ComparisonOp.LessOrEqual));

            case InExpr set when Target(set.Field) is { } target && set.Literals.Length <= MostPushedMembers:
                return Answerable(target, Compute.EncodedPredicate.In(set.Literals));

            case StringMatchExpr { Op: StringMatchOp.StartsWith } match
                when Target(match.Field) is { } target && match.Pattern.Kind == FilterLiteralKind.Bytes:
                return new PushPlan(target.Column, Compute.EncodedPredicate.Prefix(match.Pattern), target.Key);

            case StringMatchExpr { Op: StringMatchOp.Contains } match
                when Target(match.Field) is { } target && match.Pattern.Kind == FilterLiteralKind.Bytes:
                return new PushPlan(target.Column, Compute.EncodedPredicate.Contains(match.Pattern), target.Key);

            default:
                return NoPush;
        }

        static VortexExpr? Unfenced(VortexExpr? expr) => expr is Compute.VariantFilterExpr fence ? fence.Inner : expr;
        static bool IsLow(ComparisonOp op) => op is ComparisonOp.Greater or ComparisonOp.GreaterOrEqual;
        static bool IsHigh(ComparisonOp op) => op is ComparisonOp.Less or ComparisonOp.LessOrEqual;

        // A range or a set of numbers, which the encodings of integers answer, or of bytes, which a dictionary answers on
        // its values: a column of text with none decodes its first split for nothing, once.
        static PushPlan Answerable((FieldExpr Column, Compute.PushedVariantKey? Key) target, Compute.EncodedPredicate predicate) =>
            predicate.Integers is null && predicate.Members is null && predicate.Decimals is null && predicate.DecimalMembers is null
                && !Bytes(predicate)
                ? NoPush
                : new PushPlan(target.Column, predicate, target.Key);

        static bool Bytes(Compute.EncodedPredicate predicate)
        {
            if (predicate.Kind == Compute.EncodedPredicateKind.Between)
            {
                return predicate.Literal.Kind == FilterLiteralKind.Bytes && predicate.High.Kind == FilterLiteralKind.Bytes;
            }

            foreach (FilterLiteral member in predicate.Values)
            {
                if (member.Kind != FilterLiteralKind.Bytes)
                {
                    return false;
                }
            }

            return predicate.Values.Length > 0;
        }
    }

    /// <summary>
    /// The top-level column a predicate's field reads and, for one key of a variant column read as a string or an integer,
    /// the key and its class, whose typed column an encoding may answer for (spec E, 4.2); null for any other field.
    /// </summary>
    private static (FieldExpr Column, Compute.PushedVariantKey? Key)? Target(FieldExpr field) => field switch
    {
        ColumnFieldExpr { SegmentsUtf8.Length: 1 } => (field, null),
        Compute.VariantFieldExpr
        {
            Steps: [{ IsKey: true, Key: { } key }], Read: Compute.VariantRead.AsString or Compute.VariantRead.AsInt64,
            Column: ColumnFieldExpr { SegmentsUtf8.Length: 1 } column,
        } path => (column, new Compute.PushedVariantKey(key, path.Read)),
        _ => null,
    };

    /// <summary>Whether two fields read the same column, or the same key of it in the same class.</summary>
    private static bool SameTarget(
        (FieldExpr Column, Compute.PushedVariantKey? Key) left, (FieldExpr Column, Compute.PushedVariantKey? Key) right) =>
        left.Column.SegmentsUtf8[0].AsSpan().SequenceEqual(right.Column.SegmentsUtf8[0]) && left.Key == right.Key;

    /// <summary>A predicate an encoding may answer, on a top-level field or on the typed column of a key of one.</summary>
    internal sealed class PushPlan(FieldExpr field, Compute.EncodedPredicate predicate, Compute.PushedVariantKey? key = null)
    {
        /// <summary>The field.</summary>
        internal FieldExpr Field { get; } = field;

        /// <summary>The predicate on it.</summary>
        internal Compute.EncodedPredicate Predicate { get; } = predicate;

        /// <summary>The key of the variant column whose typed column the predicate reads, and its class; null for the column itself.</summary>
        internal Compute.PushedVariantKey? Key { get; } = key;

        /// <summary>
        /// Whether an encoding of the column declined the predicate, in some scan of the filter: the scans that deliver
        /// selections ask it no more, a decline costing each the column's decode for nothing, two a question of the
        /// distinct hosts by region, whose ids no encoding answers (2026-11-02). Raced, and written true by all.
        /// </summary>
        internal bool Declined { get; set; }
    }
    /// <summary>
    /// Offers the comparison to the predicate's column and, when its encoding answers, reads the
    /// projection over the rows it kept.
    /// </summary>
    /// <returns>The batch's root, or -1 when the encoding declined.</returns>
    /// <remarks>
    /// Two passes, and the first one reads a single column. When the encoding answers, the second
    /// is the one a filter evaluated over its own columns has, and the filter has nothing left to
    /// do. When it declines, the first pass has decoded that one column for nothing, once, and no
    /// split of this scan asks again.
    /// </remarks>
    private int ExecutePushed(Lane lane, RowRange split, PushPlan pushable)
    {
        ScanContext context = lane.Context;
        int answer = PushedAnswer(context, split, pushable);
        if (answer < 0)
        {
            return -1;
        }

        int rows = (int)(split.End - split.Start);
        Block<int> kept = Blocks.Rent<int>(Math.Max(rows, 1));
        try
        {
            return ExecuteKept(lane, split, kept, Selected(context, answer, kept), rows);
        }
        finally
        {
            Blocks.Return(kept);
        }
    }

    /// <summary>
    /// The answer of the predicate's column to <paramref name="pushable"/> over <paramref name="split"/>, a struct of one
    /// boolean column in <paramref name="context"/>'s arena; -1 when its encoding declined, which no later split asks again.
    /// </summary>
    private int PushedAnswer(ScanContext context, RowRange split, PushPlan pushable)
    {
        // Resolved against the layout's struct and not against the batch's schema, which is the
        // keep projection's: a filter-only column is absent from it, and a projected one can sit at
        // another index. A mask is a path through the file's fields, so the file's dtype is the
        // only one that names them.
        byte[] name = pushable.Field.SegmentsUtf8[0];
        DType root = _tree.Root.DType;
        int field = root.Kind == DTypeKind.Struct ? root.IndexOfField(name) : -1;
        // A key of a variant is answered by its typed column where its chunks are read by their keys: the filter's own reads
        // when the projection reads the column whole (VariantKeyReads.FilterPass), none on a file that reads no key apart.
        Indexes.VariantKeyReads? projected = context.VariantKeys;
        Indexes.VariantKeyReads? keyed = pushable.Key is null ? projected : projected?.FilterPass ?? projected;
        if (field < 0 || !_mask.Includes(field) || (pushable.Key is not null && keyed is null))
        {
            _push = PushDeclined;
            return -1;
        }

        FieldMask only = FieldMask.Single(field);
        (byte[]? Field, Compute.EncodedPredicate? Predicate) saved =
            context.ExchangePushedPredicate(name, pushable.Predicate);
        Compute.PushedVariantKey? savedKey = context.ExchangePushedKey(pushable.Key);
        context.VariantKeys = keyed;
        FilterPassHeld?.Invoke();
        int answer;
        FilterWindow(context, split);
        try
        {
            answer = SplitExecution.Execute(context, _tree, in only, split, null);
        }
        finally
        {
            context.VariantKeys = projected;
            context.ExchangePushedPredicate(saved.Field, saved.Predicate);
            context.ExchangePushedKey(savedKey);
            ProjectionWindow(context, split);
        }

        if (!context.PredicateAnswered)
        {
            _push = PushDeclined;
            pushable.Declined = true;
            return -1;
        }

        _push = PushAnswered;
        context.PredicateAnswered = false;
        return answer;
    }

    /// <summary>Reads the rows an answered comparison selects, in the split's space.</summary>
    /// <param name="context">The context whose arena holds the answer.</param>
    /// <param name="answer">The struct the first pass produced, holding one boolean column.</param>
    /// <param name="into">Receives the selected rows; room for every row of the answer.</param>
    /// <returns>How many were selected.</returns>
    /// <remarks>
    /// A row is selected by its own bit, true and valid; the bits are read a word at a time, see
    /// <see cref="RowIndices.FromBits"/>.
    /// </remarks>
    internal static int Selected(ScanContext context, int answer, Span<int> into)
    {
        CanonicalArena arena = context.Canonical;
        CanonicalNode node = arena.GetNode(answer);
        if (node.Kind == CanonicalKind.Struct)
        {
            node = arena.GetNode(node.GetFieldIndex(0));
        }

        Arrays.Decoders.Canonical.ValidityMask valid =
            Arrays.Decoders.Canonical.ValidityMask.From(arena, node.Validity);
        if (valid.AllInvalid)
        {
            return 0;
        }

        return RowIndices.FromBits(
            node.Bits.Span, node.BitOffset, valid.Bits, valid.BitOffset, valid.AllValid, node.Length, into);
    }

    /// <summary>
    /// Whether the zone maps proved the filter selects every row of <paramref name="split"/>, which
    /// the scan then delivers without evaluating it.
    /// </summary>
    private bool ZoneProven(RowRange split)
    {
        if (_evaluator?.Zones is not ZonePruner zones || !zones.MustMatch(split))
        {
            return false;
        }

        _metrics?.AddSplitProven();
        return true;
    }

    /// <summary>
    /// Runs the filter over a decoded batch and drops both the rejected rows and the columns only
    /// the filter needed.
    /// </summary>
    /// <remarks>
    /// The rejected rows go first and the trim second. The gather is skipped entirely
    /// when every row passed -- the common case for a filter that selects a whole split -- so a
    /// non-selective filter costs one evaluation pass and no copying at all.
    /// </remarks>
    /// <param name="lane">The lane the split decoded in; it receives the selection when the scan does not compact.</param>
    /// <param name="root">The decoded split.</param>
    /// <param name="proven">
    /// Whether the rows are already the ones the filter selects, which an exact index and an
    /// encoding that answered its comparison both make true.
    /// </param>
    private int ApplyFilter(Lane lane, int root, bool proven = false)
    {
        ScanContext context = lane.Context;
        lane.Selection = default;
        lane.Selected = 0;
        if (_evaluator is null)
        {
            return root;
        }

        if (_filterProven || proven)
        {
            // Every row the take gathered is one the index proved: only the trim is left.
            return ProjectionTrim.Apply(context.Canonical, root, in _mask, in _keep, _schema);
        }

        int rows = context.Canonical.GetNode(root).Length;
        Block<byte> states = Blocks.Rent<byte>(rows);
        Block<int> selected = default;
        try
        {
            Span<byte> window = states;
            _evaluator!.Evaluate(context.Canonical, root, rows, window);

            int count = Trilean.CountTrue(window);
            if (count != rows && !_compact)
            {
                // The block is delivered whole and the rows that passed are marked, not copied.
                lane.Selection = SelectionWords(context.Canonical, window, rows, out _);
                lane.Selected = count;
            }
            else if (count != rows)
            {
                // Room for every row: the selection writes a slot per row before deciding.
                selected = Blocks.Rent<int>(rows);
                CanonicalFilter.Select(window, selected);
                root = Keep(context.Canonical, root, selected.AsSpan(0, count), window);
            }
        }
        finally
        {
            Blocks.Return(states);
            Blocks.Return(selected);
        }

        return ProjectionTrim.Apply(context.Canonical, root, in _mask, in _keep, _schema);
    }

    /// <summary>
    /// One split decoded whole, with the rows the take asks for and the filter keeps marked as a
    /// selection instead of gathered: the delivery of a scan that does not compact. A split the
    /// filter keeps no row of, as its column's encoding or its own columns tell, decodes nothing more.
    /// </summary>
    private int ExecuteSelected(Lane lane, RowRange split)
    {
        ScanContext context = lane.Context;
        lane.Selection = default;
        lane.Selected = 0;
        bool proven = ZoneProven(split);
        if (_evaluator is not null && !proven && _push != PushDeclined && Pushable() is { Declined: false } pushable
            && PushedAnswer(context, split, pushable) is int answer and >= 0)
        {
            return ExecuteAnswered(lane, split, answer);
        }

        // Where the projection reads a column the filter does not: over the filter's own, one pass reads them once.
        if (!proven && FilterReadsAlone(context, out FieldMask columns) && _mask.SelectedCount(_tree.Root.DType.FieldCount) > columns.NamedFieldCount)
        {
            return ExecuteJudged(lane, split, in columns);
        }

        int root = SplitExecution.Execute(context, _tree, in _mask, split, null);
        lane.ReadRoot = root;
        int rows = context.Canonical.GetNode(root).Length;
        if (_take is null && (_evaluator is null || proven))
        {
            return ProjectionTrim.Apply(context.Canonical, root, in _mask, in _keep, _schema);
        }

        Block<byte> states = Blocks.Rent<byte>(rows);
        Block<int> local = default;
        try
        {
            Span<byte> window = states;
            if (_evaluator is not null && !proven)
            {
                _evaluator.Evaluate(context.Canonical, root, rows, window);
            }
            else
            {
                window.Fill(Trilean.True);
            }

            if (_take is not null)
            {
                // A row outside the take is not selected, whatever the filter says of it: the take's rows keep their verdict,
                // set aside while the window is filled false, where every row of the split was tested one at a time.
                local = Blocks.Rent<int>(rows);
                int wanted = _take.LocalIndices(split, local);
                Block<byte> kept = Blocks.Rent<byte>(Math.Max(wanted, 1));
                try
                {
                    Span<byte> verdicts = kept;
                    for (int i = 0; i < wanted; i++)
                    {
                        verdicts[i] = window[local[i]];
                    }

                    window[..rows].Fill(Trilean.False);
                    for (int i = 0; i < wanted; i++)
                    {
                        window[local[i]] = verdicts[i];
                    }
                }
                finally
                {
                    Blocks.Return(kept);
                }
            }

            lane.Selection = SelectionWords(context.Canonical, window, rows, out int selected);
            lane.Selected = selected;
        }
        finally
        {
            Blocks.Return(states);
            Blocks.Return(local);
        }

        return ProjectionTrim.Apply(context.Canonical, root, in _mask, in _keep, _schema);
    }

    /// <summary>
    /// A split delivered whole, its rows marked as its predicate's encoding answered them (<see cref="PushedAnswer"/>): the
    /// projection decoded, and the predicate's column for the filter none. A first pass of a trace's spans, which reads its
    /// identifiers to place the rows it keeps, decoded each granule's identifiers, eight thousand texts, for a comparison
    /// their codes answer: a quarter of the question (2026-11-02).
    /// </summary>
    private int ExecuteAnswered(Lane lane, RowRange split, int answer)
    {
        ScanContext context = lane.Context;
        VortexBuffer selection = AnswerWords(context.Canonical, answer, (int)(split.End - split.Start), out int selected);
        return ExecuteMarked(lane, split, selection, selected);
    }

    /// <summary>
    /// A split delivered whole, its rows marked as the filter judged them over <paramref name="columns"/>, its own, read
    /// first: the projection decoded where a row is kept.
    /// </summary>
    private int ExecuteJudged(Lane lane, RowRange split, in FieldMask columns)
    {
        ScanContext context = lane.Context;
        CanonicalArena arena = context.Canonical;
        Block<byte> states = JudgeFilter(context, split, in columns, out int first, out int rows);
        try
        {
            VortexBuffer selection = SelectionWords(arena, states, rows, out int selected);
            int root = ExecuteMarked(lane, split, selection, selected);
            if (ScanCounters.Decoded(arena, first))
            {
                // The split's blocks count as decoded by the filter's columns too, which the projection may not hold.
                lane.ReadRoot = first;
            }

            return root;
        }
        finally
        {
            Blocks.Return(states);
        }
    }

    /// <summary>
    /// The projection of a split delivered whole with <paramref name="selection"/> over its rows, read only where it keeps one.
    /// Grouping four million rows by a text under a filter that keeps three of them takes 1.8 ms so, and 76 where every split's
    /// texts are decoded.
    /// </summary>
    private int ExecuteMarked(Lane lane, RowRange split, VortexBuffer selection, int selected)
    {
        lane.Selection = default;
        lane.Selected = 0;
        if (selected == 0)
        {
            return ExecuteNone(lane);
        }

        lane.Selection = selection;
        lane.Selected = selected;
        int root = SplitExecution.Execute(lane.Context, _tree, in _keep, split, null);
        lane.ReadRoot = root;
        return ProjectionTrim.Apply(lane.Context.Canonical, root, in _keep, in _keep, _schema);
    }

    /// <summary>
    /// The rows an encoding's answer selects, true and known, as 64-bit words in the batch's arena, copied from its bits: by
    /// the rows' indices then a state a row, a filter that keeps nearly every row, as one that leaves out a request's id
    /// does, paid three passes of a split for them, a tenth of a question of the distinct hosts by region (2026-11-02).
    /// </summary>
    private static Buffers.VortexBuffer AnswerWords(CanonicalArena arena, int answer, int rows, out int selected)
    {
        CanonicalNode node = arena.GetNode(answer);
        if (node.Kind == CanonicalKind.Struct)
        {
            node = arena.GetNode(node.GetFieldIndex(0));
        }

        int words = Math.Max((rows + 63) >> 6, 1);
        Buffers.VortexBuffer buffer = arena.AllocateUninitialized(words * 8, 64, out Span<byte> raw);
        raw.Clear();
        selected = 0;
        Arrays.Decoders.Canonical.ValidityMask valid = Arrays.Decoders.Canonical.ValidityMask.From(arena, node.Validity);
        if (valid.AllInvalid || rows == 0)
        {
            return buffer;
        }

        Span<ulong> bits = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ulong>(raw);
        CanonicalSupport.CopyBits(node.Bits.Span, node.BitOffset, raw, 0, rows);
        if (!valid.AllValid)
        {
            Block<ulong> known = Blocks.RentCleared<ulong>(words);
            try
            {
                Span<ulong> knownWords = known;
                CanonicalSupport.CopyBits(valid.Bits, valid.BitOffset, System.Runtime.InteropServices.MemoryMarshal.AsBytes(knownWords), 0, rows);
                for (int w = 0; w < words; w++)
                {
                    bits[w] &= knownWords[w];
                }
            }
            finally
            {
                Blocks.Return(known);
            }
        }

        for (int w = 0; w < words; w++)
        {
            selected += System.Numerics.BitOperations.PopCount(bits[w]);
        }

        return buffer;
    }

    /// <summary>
    /// The rows of <paramref name="root"/> a filter kept: by their mask, taken from the filter's
    /// states, where the filter keeps a row in eight or more and the mask is packed a register at a
    /// time; by their indices alone otherwise.
    /// </summary>
    /// <remarks>
    /// A gather by indices reads a row an index; the mask reads every row once in a kernel's stride,
    /// which a row kept in eight already pays for, measured.
    /// </remarks>
    private static int Keep(CanonicalArena arena, int root, ReadOnlySpan<int> kept, ReadOnlySpan<byte> window)
    {
        if (window.IsEmpty || !MaskFilter.IsAccelerated || kept.Length * 8L < window.Length)
        {
            return CanonicalFilter.Apply(arena, root, kept);
        }

        int words = (window.Length + 63) >> 6;
        Block<ulong> mask = Blocks.Rent<ulong>(words);
        try
        {
            Trilean.ToWords(window, Trilean.True, equal: true, mask);
            return CanonicalFilter.Apply(arena, root, kept, mask);
        }
        finally
        {
            Blocks.Return(mask);
        }
    }

    /// <summary>The true states of a filter window as 64-bit words, in the batch's arena.</summary>
    /// <param name="arena">The batch's arena.</param>
    /// <param name="window">One state per row.</param>
    /// <param name="rows">The rows of the window.</param>
    /// <param name="selected">How many rows are selected: the words' popcount, for no second pass.</param>
    private static Buffers.VortexBuffer SelectionWords(CanonicalArena arena, ReadOnlySpan<byte> window, int rows, out int selected)
    {
        // Uninitialized: every word is written, the first one here in case there is no row.
        int words = Math.Max((rows + 63) >> 6, 1);
        Buffers.VortexBuffer buffer = arena.AllocateUninitialized(words * 8, 64, out Span<byte> raw);
        Span<ulong> bits = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ulong>(raw);
        bits[0] = 0;
        selected = Trilean.ToWords(window[..rows], Trilean.True, equal: true, bits);
        return buffer;
    }

    // -------------------------------------------------------------------------------- pipelined

    // Its frame kept, as the scan's other steps keep theirs: the state machine of a call that suspends is taken from the
    // frames the process keeps rather than allocated, on whatever thread its read resumes, so the pipelined path allocates
    // nothing per batch in steady state either.
    [AsyncMethodBuilder(typeof(KeptAsyncMethodBuilder<>))]
    private async ValueTask<bool> MoveNextPipelinedAsync()
    {
        ReleaseCurrent();
        _token.ThrowIfCancellationRequested();
        Pump();

        if (_delivered >= _started)
        {
            return false;
        }

        // The next split read and waiting for a lane, none of the session's free: the consumer, one of the degree, decodes
        // it on its own flow, rather than wait for a lane another work holds. Still reading, it is awaited, and says so once
        // read if no lane took it, for the consumer to decode it then.
        // One a lane left to the consumer, short of room or met by a chunk another lane decodes, is
        // run here too, with the waits a lane never makes. And so is one made ready, then let go of for want of room.
        Lane lane;
        bool parked;
        bool held;
        using (EnterLanes())
        {
            lane = _lanes[(int)(_delivered % _lanes.Length)]!;
            parked = lane.Parked;
            held = lane.Held || (lane.Dropped && !lane.Decoded);
            lane.Parked = false;
            lane.Awaited = !parked && !held;

            // From here on it is its consumer's: nobody lets it go (LetAheadGo).
            _delivered++;
        }

        int root;
        try
        {
            root = held ? HeldRoot : parked ? ReadRootOnly : await Execution.HeldLane.AwaitAsync(lane.Completion).ConfigureAwait(false);

            // A batch decoded ahead that was let go of is decoded again here.
            if (lane.Dropped)
            {
                root = HeldRoot;
            }

            if (root is HeldRoot or ReadRootOnly)
            {
                root = await RunInTurnAsync(lane, read: root == HeldRoot).ConfigureAwait(false);
            }
        }
        catch
        {
            lane.Running = false;
            Unbind(lane);
            ResetAfterFailure(lane);
            ReturnLane(lane);
            throw;
        }

        lane.Running = false;
        DeliverSplit(lane, root);
        return true;
    }

    /// <summary>
    /// What a split's loop reports when it left its split to the consumer, its batch reset: it lacked room, or met a chunk
    /// another lane was decoding (<see cref="HoldBack"/>). A root no decode returns.
    /// </summary>
    private const int HeldRoot = int.MinValue + 1;

    /// <summary>
    /// What a batch of the scan weighs: what the heaviest split measured held, or, before one was, what the consumer read of
    /// the file's own record (<see cref="BatchHandover.WindowBytes"/>), nothing when it says nothing.
    /// </summary>
    private static long BatchBytes(LaneWindow lanes, BatchHandover handover) =>
        lanes.Measured ? (long)lanes.SplitBytes : handover.WindowBytes;

    /// <summary>
    /// Whether <paramref name="error"/> is what stops a split without failing it: a block there was no room for, or a chunk
    /// another lane is decoding.
    /// </summary>
    private static bool Stops(Exception error) => error is VortexMemoryException { Asked: > 0 } or ChunkBusyException;

    /// <summary>
    /// Leaves the split of <paramref name="lane"/> to the consumer when <paramref name="error"/> only stopped it
    /// (<see cref="Stops"/>), its batch reset by the step that threw: told at once when the consumer awaits it, found held
    /// when it comes to it otherwise. A lane never waits for room, which the consumer needs first.
    /// </summary>
    /// <returns>Whether the split was left to the consumer; false for a failure, which the caller reports.</returns>
    private bool HoldBack(Lane lane, Exception error)
    {
        if (!Stops(error))
        {
            return false;
        }

        Count(error);
        using (EnterLanes())
        {
            lane.Busy = (error as ChunkBusyException)?.Key;
            lane.Held = true;
            Window.Settled();
            if (lane.Awaited)
            {
                lane.Done(HeldRoot);
            }
        }

        return true;
    }

    /// <summary>Counts a split run again, in the measures of a consumer that takes its batches over.</summary>
    private void Count(Exception error)
    {
        if (_extras is LaneWindow { Handover: { } handover })
        {
            Atomic.Increment(ref error is ChunkBusyException ? ref handover.ChunkWaits : ref handover.Reruns);
        }
    }

    /// <summary>
    /// Runs a split on the consumer's flow, in its turn: one a lane left to it, one no lane decoded, or every one of a scan of
    /// one lane. Refused a block, what the lanes made ready ahead goes, then what the scan keeps for the splits after it, then the
    /// consumer waits for all the split lacked, and makes it again; a split the memory will never have the room for is cut in two (<see cref="TryCut"/>).
    /// </summary>
    /// <param name="lane">The split's lane.</param>
    /// <param name="read">Whether the split's segments are to be claimed again: false for a split read and never decoded.</param>
    /// <exception cref="VortexMemoryException">The memory will never have the room for one row of the split, or for a block of the file it is read from.</exception>
    private async ValueTask<int> RunInTurnAsync(Lane lane, bool read)
    {
        BatchHandover? handover = (_extras as LaneWindow)?.Handover;
        long? busy = lane.Busy;
        lane.Held = false;
        lane.Dropped = false;
        lane.Busy = null;
        lane.Context.Account = _room.Account;

        // Whether what the scan kept was let go of for the split as it is: each attempt keeps as much again.
        bool isForgotten = false;

        // A batch the consumer gives back while it runs this split starts no other.
        _ = handover is null ? false : handover.Running = true;
        try
        {
            while (true)
            {
                _token.ThrowIfCancellationRequested();
                if (busy is { } met)
                {
                    // The chunk another lane of the scan decodes: its table says once it is published, or given up.
                    await Execution.HeldLane.AwaitAsync(new ValueTask(_retained.WhenFreeAsync(met))).ConfigureAwait(false);
                    busy = null;
                }

                if (_room.IsRefused)
                {
                    _room.DropAhead();
                    if (handover?.MakeRoom is { } makeRoom)
                    {
                        // What its consumer can do without goes before the scan waits for anyone else.
                        for (int level = 0; !_room.TryFit() && await makeRoom(level).ConfigureAwait(false); level++)
                        {
                        }
                    }

                    // It waits holding nothing: what it kept for the splits after this one is read again.
                    lane.Context.LetKeptGo();
                    while (!_room.TryFit() && (await LetAheadEndAsync().ConfigureAwait(false) || ForgetKept(lane.Sequence)))
                    {
                    }
                }

                if (!await _room.FitAsync(_token).ConfigureAwait(false))
                {
                    if (await LetAheadEndAsync().ConfigureAwait(false))
                    {
                        // The room the lanes took meanwhile.
                        continue;
                    }

                    if (ForgetKept(lane.Sequence) && !isForgotten)
                    {
                        isForgotten = true;
                        continue;
                    }

                    isForgotten = false;
                    if (!TryCut(lane))
                    {
                        if (handover is not { GoesPast: true })
                        {
                            _ = handover is null ? 0 : handover.Needed = _room.Need;
                            throw _room.TooMuch();
                        }

                        lane.Context.Account = _room.Owing;
                    }

                    _room.Smaller();
                    continue;
                }

                try
                {
                    if (read)
                    {
                        await ReadSplitAsync(lane).ConfigureAwait(false);
                    }

                    int root = DecodeSplit(lane);
                    _room.Settle();
                    return root;
                }
                catch (ChunkBusyException decoding)
                {
                    // The same split again, once the chunk another lane decodes is published.
                    busy = decoding.Key;
                    Count(decoding);
                }
                catch (VortexMemoryException refused) when (refused.Asked > 0 && _room.IsRefused)
                {
                    Count(refused);
                }

                // The step that threw reset the batch: its segments are claimed again, held as they are by the scan.
                read = true;
            }
        }
        finally
        {
            lane.Context.Account = _extras is null ? _room.Account : _room.Ahead;
            _ = handover is null ? false : handover.Running = false;
        }
    }

    /// <summary>Lets go of the splits read or decoded ahead, once those under way end; false when there was none.</summary>
    private async ValueTask<bool> LetAheadEndAsync()
    {
        // Asked of the lanes themselves: one that ended since the room was told to let go of what is ahead may have taken
        // nothing more of it, and its batch lies in the chunks the scan keeps.
        if (LetAheadGo())
        {
            return true;
        }

        if (_extras is LaneWindow lanes)
        {
            Task? settling = null;
            using (EnterLanes())
            {
                for (long split = _delivered; split < _started - lanes.Queued && settling is null; split++)
                {
                    Lane ahead = _lanes[(int)(split % _lanes.Length)]!;
                    if (ahead.Running && !ahead.Handed && !ahead.Held && !ahead.Dropped && !ahead.Parked && !ahead.Decoded)
                    {
                        settling = (lanes.Settling ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
                    }
                }
            }

            if (settling is not null)
            {
                await Execution.HeldLane.AwaitAsync(new ValueTask(settling.WaitAsync(_token))).ConfigureAwait(false);
                return true;
            }
        }

        return _extras is not LaneWindow && Ahead is { } reads && await LetReadsGoAsync(reads).ConfigureAwait(false);
    }

    /// <summary>
    /// Lets go of what the scan keeps of the file for the splits after <paramref name="sequence"/>, which is made again; false
    /// when that was nothing. While nothing is under way: no split but this one reads it.
    /// </summary>
    private bool ForgetKept(long sequence)
    {
        bool kept = _segments.Forget(sequence);
        return (_extras is not LaneWindow { Handover: not null } && _retained.Forget()) || kept;
    }

    /// <summary>Lets go of the splits read ahead by a scan of one lane, each once its read ends: they are read again in their turn.</summary>
    private async ValueTask<bool> LetReadsGoAsync(AheadReads reads)
    {
        bool any = false;
        for (int at = 0; at < reads.Count; at++)
        {
            (Lane lane, ValueTask read) = reads.TakeRead(at);
            if (lane.Dropped)
            {
                continue;
            }

            await EndedAsync(read).ConfigureAwait(false);
            lane.Context.ResetBatch();
            lane.Context.LetKeptGo();
            lane.Dropped = true;
            any = true;
        }

        return any;
    }

    /// <summary>Until <paramref name="read"/> ends: whether it read its split, and did not run out of room before.</summary>
    private static async ValueTask<bool> EndedAsync(ValueTask read)
    {
        try
        {
            await Execution.HeldLane.AwaitAsync(read).ConfigureAwait(false);
            return true;
        }
        catch (Exception error) when (Stops(error))
        {
            return false;
        }
    }

    /// <summary>
    /// Leaves half of the rows of <paramref name="lane"/>'s split for a batch of their own, the next one
    /// (<see cref="_rest"/>); false for a split of one row, or whose batches its consumer keeps, which are the plan's.
    /// </summary>
    private bool TryCut(Lane lane)
    {
        RowRange rows = lane.Rows;
        if (rows.Length <= 1 || _extras is LaneWindow { Handover: not null })
        {
            return false;
        }

        long middle = rows.Start + (rows.Length / 2);
        if (_cursor.Reverse)
        {
            lane.Rows = new RowRange(middle, rows.End);
            _rest = new RowRange(_rest.IsEmpty ? rows.Start : _rest.Start, middle);
        }
        else
        {
            lane.Rows = new RowRange(rows.Start, middle);
            _rest = new RowRange(middle, _rest.IsEmpty ? rows.End : _rest.End);
        }

        _restOf = lane.Sequence;
        return true;
    }

    /// <summary>Lets go of the splits decoded ahead of the consumer, on its flow: what it gives back when it lacks room itself.</summary>
    internal void DropAhead() => _room.DropAhead();

    /// <summary>
    /// Lets go of the batches read or decoded ahead of the consumer and not delivered, for whoever lacks room: each is made
    /// again by the consumer when it comes to it. A split still being read or decoded is left to end. On any flow. Whether
    /// there was a batch to let go of.
    /// </summary>
    private bool LetAheadGo()
    {
        if (_extras is not LaneWindow lanes)
        {
            return false;
        }

        bool any = false;
        using (EnterLanes())
        {
            if (_disposed)
            {
                return false;
            }

            for (long split = _delivered; split < _started - lanes.Queued; split++)
            {
                Lane lane = _lanes[(int)(split % _lanes.Length)]!;
                if (!lane.Running || lane.Handed || lane.Held || lane.Dropped || (!lane.Parked && !lane.Decoded))
                {
                    continue;
                }

                // Its batch goes, and the blocks its lane would keep for the next with it: the consumer makes it again.
                Unbind(lane);
                lane.Parked = false;
                lane.Context.ResetBatch();
                lane.Context.LetKeptGo();
                lane.Dropped = true;
                any = true;
            }

            // And the blocks the lanes that hold no split keep for their next batch.
            for (int i = 0; i < lanes.IdleCount; i++)
            {
                lanes.LaneAt(i).Context.LetKeptGo();
            }
        }

        return any;
    }

    /// <summary>
    /// The next batch of a scan of several lanes whose splits cost less than a trip through them:
    /// the next split run here, on the caller's flow, as a scan of one lane runs it, what it cost
    /// told to the window, which hands the splits after it to the lanes once one costs more.
    /// </summary>
    /// <remarks>
    /// A trip through the lanes costs a split two hand-offs on the thread pool and, on a scan's first
    /// splits, the threads woken and the lanes made; a split of a column's thousands of rows read
    /// from the page cache costs a few microseconds, so the trip was most of what a projection of it
    /// paid. Only once no split is in flight, so that the batches keep their order.
    /// </remarks>
    [AsyncMethodBuilder(typeof(KeptAsyncMethodBuilder<>))]
    private async ValueTask<bool> MoveNextInlineAsync()
    {
        ReleaseCurrent();
        _token.ThrowIfCancellationRequested();
        if (_drained || !TryNextSplit(out RowRange split))
        {
            _drained = true;
            return false;
        }

        LaneWindow window = Window;
        Lane lane = TakeIdle(window);
        lane.Rows = split;
        using (EnterLanes())
        {
            _lanes[(int)(_started % _lanes.Length)] = lane;
            lane.Sequence = _started++;
            _delivered++;
        }

        PlanAlong(lane);

        long start = Stopwatch.GetTimestamp();
        int root;
        try
        {
            root = await RunInTurnAsync(lane, read: true).ConfigureAwait(false);
        }
        catch
        {
            ReturnLane(lane);
            throw;
        }

        window.NoteInline(window.Decoding - start, Stopwatch.GetTimestamp() - window.Decoding);
        DeliverSplit(lane, root);
        return true;
    }

    /// <summary>Makes the split <paramref name="lane"/> decoded the current batch, once every batch before it is delivered.</summary>
    private void DeliverSplit(Lane lane, int root)
    {
        _currentLane = lane;

        // What the lane holds once its split is decoded, its idle blocks with it, is what another
        // split in flight would hold: the largest of the splits measured bounds how many may be.
        if (_extras is LaneWindow window && window.Measures(lane.Sequence))
        {
            window.Measure(lane.Context.Canonical.HeldBytes(out double share), share);
        }

        // Every batch before this one has taken its own reference to what it needed, and is dead, but those the consumer
        // took over; a chunk none of them borrowed after an earlier one is borrowed by no later one either.
        long floor = ReleaseFloor(lane.Sequence);
        _segments.Release(floor);
        _retained.Release(floor);

        try
        {
            _token.ThrowIfCancellationRequested();
            RecordBatch batch = Deliver(lane, root, lane.Rows.Start);
            batch.Select(lane.Selection, lane.Selected);
            _metrics?.AddBatch(batch.SelectedRows);
            _away = _owner?.Work.AtCaller() ?? default;
        }
        catch
        {
            Unbind(lane);
            ResetAfterFailure(lane);
            throw;
        }
    }

    /// <summary>The decoded bytes a row of <paramref name="dtype"/> is guessed to take before a split says.</summary>
    private static double EstimatedRowBytes(DType dtype) => dtype.Kind switch
    {
        DTypeKind.Null => 0,
        DTypeKind.Bool => 1,
        DTypeKind.Primitive => dtype.PType.ByteWidth(),
        DTypeKind.Utf8 or DTypeKind.Binary => 32,
        DTypeKind.Struct => StructRowBytes(dtype),
        DTypeKind.List => 8 + (4 * EstimatedRowBytes(dtype.ElementType)),
        DTypeKind.Extension => EstimatedRowBytes(dtype.StorageType),
        _ => 16,
    };

    private static double StructRowBytes(DType dtype)
    {
        double bytes = 0;
        for (int i = 0; i < dtype.FieldCount; i++)
        {
            bytes += EstimatedRowBytes(dtype.GetField(i));
        }

        return bytes;
    }

    /// <summary>
    /// Starts the splits the window has room for: as many as the scan's window holds, and no more
    /// than the pool can take back the blocks of.
    /// </summary>
    /// <remarks>
    /// The lanes of the splits in flight hold their decoded blocks until the consumer is past them,
    /// and a lane keeps its blocks for its next split. A window of one split per lane of a wide
    /// degree held more than the pool keeps of a size class -- 32 splits of the taxi trips' 64 Ki
    /// rows, 600 blocks of 512 KiB against 128 -- so every scan freed the excess and the next one
    /// allocated it again, a page fault per page, behind the process heap's lock; and blocks
    /// decoded far ahead of the consumer were evicted from the caches before it reached them. The
    /// splits in flight are held to what <see cref="InFlightBytes"/> and <see cref="InFlightShare"/>
    /// allow, measured on what a split's lane held, and a split takes the lane freed last.
    /// </remarks>
    private void Pump()
    {
        int window = _lanes.Length;
        long assigned = _started;
        LaneWindow lanes = Window;
        int budget = lanes.Budget(lanes.Decoded);
        if (_cursor.Reverse)
        {
            // A walk from the end is that of the latest rows, which often stops at its first batch: the first split alone,
            // then two, and twice as many at each batch after it.
            budget = _delivered == 0 ? 1 : Math.Min(budget, ReadAheadPool.Reached(budget, _delivered - 1));
        }

        // The batches the consumer still holds past its current one take places of the window, so that it holds what it
        // held before it kept them: the window's splits ahead start again as it gives them back (TakeBack).
        if (lanes.Handed is { Count: > 0 } handed)
        {
            int kept = handed.Count - (_held && _currentLane is { Handed: true } ? 1 : 0);
            budget = Math.Max(1, budget - kept);
        }

        // The shared windows past the splits now in flight go back, for the input the merge reads next to take.
        BatchHandover? handover = lanes.Handover;
        if (handover is { Borrowed: > 0 })
        {
            GiveBackAhead(handover, Math.Max(0, (int)(assigned - _delivered) - handover.Own));
        }

        // The splits decoded ahead are held to the budget; those read and not decoded, to what the scan reads ahead.
        int decoded = budget;
        if (lanes.ReadAhead > 0)
        {
            budget = _cursor.Reverse && _delivered == 0 ? 1 : Math.Max(budget, ReadAheadPool.Reached(lanes.ReadAhead, _delivered));
        }

        try
        {
            while (assigned - _delivered < budget)
            {
                // Past its own places, a split takes a window of the merge's shared ones: only once the consumer reads the
                // scan, past its first batch, and while the job's memory admits it.
                if (handover is { Ahead: { } shared } && assigned - _delivered >= handover.Own + handover.Borrowed)
                {
                    long ahead = Math.Max(BatchBytes(lanes, handover), 1);
                    if (_drained || _delivered == 0 || !shared.TryTake(ahead))
                    {
                        break;
                    }

                    handover.Borrowed++;
                    handover.BorrowedBytes = ahead;
                }

                if (_drained || !TryNextSplit(out RowRange split))
                {
                    _drained = true;
                    break;
                }

                Lane lane = TakeIdle(lanes);
                _lanes[(int)(assigned % window)] = lane;
                lane.Rows = split;
                lane.Sequence = assigned;
                PlanAlong(lane);
                lane.Assign(this);
                assigned++;
            }

            // Every batch before the next one the consumer takes is released, and took what it needed.
            if (assigned > _delivered)
            {
                ReadAhead?.Past(_lanes[(int)(_delivered % window)]!.Rows, _delivered);
            }
        }
        finally
        {
            // Published even when a split or a lane fails to come: a lane assigned and never
            // counted would be awaited by the dispose, and run by no one. Each split starts its reads, on no lane, once a read
            // slot is free: a take's window is wider than its degree, and reads no more at once.
            using (EnterLanes())
            {
                lanes.Queued += (int)(assigned - _started);
                _started = assigned;
                StartReads(lanes);
                if (lanes.ReadAhead > 0)
                {
                    lanes.Decodable = _delivered + decoded;
                    DecodeParked(lanes);
                }
            }
        }
    }

    /// <summary>
    /// Has the splits read, and now near enough the consumer, decoded on as many lanes as are free, oldest first, past the
    /// one it takes next, which it decodes itself when none did; under the lock.
    /// </summary>
    private void DecodeParked(LaneWindow lanes)
    {
        long end = Math.Min(_started, lanes.Decodable);
        for (long split = _delivered + 1; split < end && _free > 0; split++)
        {
            if (_lanes[(int)(split % _lanes.Length)] is not { Parked: true } parked)
            {
                continue;
            }

            if (!Execution.Lanes.TryTake(lanes.SessionLanes, out long entered))
            {
                return;
            }

            _free--;
            parked.Parked = false;
            parked.Entered = entered;
            parked.Decodes = true;
            parked.Go();
        }
    }

    /// <summary>A lane that holds no split, one more when there is none.</summary>
    private Lane TakeIdle(LaneWindow lanes)
    {
        using (EnterLanes())
        {
            if (lanes.TakeIdle() is { } idle)
            {
                return idle;
            }
        }

        Lane made = NextLane();
        using (EnterLanes())
        {
            return lanes.Add(made);
        }
    }

    /// <summary>Gives back the shared windows the scan holds through <paramref name="handover"/> past <paramref name="kept"/>; on the consumer's flow.</summary>
    private static void GiveBackAhead(BatchHandover handover, int kept)
    {
        int over = handover.Borrowed - kept;
        if (over > 0)
        {
            handover.Borrowed -= over;
            handover.Ahead!.Give(over, over * handover.BorrowedBytes);
        }
    }

    /// <summary>
    /// What a split's loop reports when its split is read and no lane decoded it, for the consumer to decode it: a root no
    /// decode returns.
    /// </summary>
    private const int ReadRootOnly = int.MinValue;

    /// <summary>
    /// Takes a decode and a lane of the session's for the split <paramref name="lane"/> has read, or else leaves it to the
    /// consumer: reported at once when the consumer awaits it, else parked for the next decode to end or the consumer to
    /// reach it, whichever comes first.
    /// </summary>
    /// <returns>Whether the split decodes on its own loop now.</returns>
    private bool TryDecodeRead(Lane lane)
    {
        using (EnterLanes())
        {
            // Its read done, its slot goes to the next split waiting for one.
            LaneWindow lanes = Window;
            lanes.ReadSlots++;
            StartReads(lanes);
            if (_free > 0 && lane.Sequence < lanes.Decodable && Execution.Lanes.TryTake(lanes.SessionLanes, out long entered))
            {
                _free--;
                lane.Entered = entered;
                return true;
            }

            if (lane.Awaited)
            {
                lane.Done(ReadRootOnly);
            }
            else
            {
                lane.Parked = true;
            }

            lanes.Settled();

            return false;
        }
    }

    /// <summary>
    /// Hands the decode <paramref name="lane"/> has finished, and the lane of the session's it held, to the oldest split read
    /// and waiting for one, or gives both back when none waits.
    /// </summary>
    private void HandOff(Lane lane)
    {
        using (EnterLanes())
        {
            Lane? next = null;
            for (long split = _delivered; split < Math.Min(_started, Window.Decodable); split++)
            {
                if (_lanes[(int)(split % _lanes.Length)] is { Parked: true } parked)
                {
                    next = parked;
                    break;
                }
            }

            if (next is not null)
            {
                next.Parked = false;
                next.Entered = lane.Entered;
                next.Decodes = true;
                next.Go();
            }
            else
            {
                _free++;
                Window.SessionLanes.Exit(lane.Entered);
            }
        }
    }

    /// <summary>Starts the reads of the splits waiting for a slot, oldest first, as many as slots are free; under the lock.</summary>
    private void StartReads(LaneWindow lanes)
    {
        while (lanes.Queued > 0 && lanes.ReadSlots > 0)
        {
            lanes.ReadSlots--;
            _lanes[(int)((_started - lanes.Queued) % _lanes.Length)]!.Go();
            lanes.Queued--;
        }
    }

    /// <summary>
    /// One split on one lane, off the caller's thread: the same three phases and the same two
    /// row-level operations as the sequential path -- the take pushed down, the filter applied --
    /// so a batch is the same batch whatever the degree. Building the batch straight from the
    /// decoded split instead would silently return every row of a filtered or taken scan.
    /// </summary>
    /// <summary>A lane's loop: one split per signal, each reported on the lane, until the lane is stopped.</summary>
    /// <remarks>
    /// Its first step waits, so the call returns to the pump at once; every later step resumes on
    /// the thread pool, where the lane's sources schedule it.
    /// </remarks>
    private async Task LaneLoopAsync(Lane lane)
    {
        try
        {
            await LaneStepsAsync(lane).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            // A step outside the split's own guards threw: nobody awaits this loop, so the split in flight fails with the
            // error, which its consumer then sees, rather than being waited for without end; the next split assigned
            // starts a loop of its own.
            lane.LoopFailed(error);
        }
    }

    /// <summary>The splits of <see cref="LaneLoopAsync"/>, until the lane is stopped.</summary>
    private async Task LaneStepsAsync(Lane lane)
    {
        while (await lane.NextAsync().ConfigureAwait(false))
        {
            lane.Taken();

            // Its split's reads first, on no lane; then its decode, on a lane of the session's it takes, or one a decode
            // that ended handed it (Decodes), or by the consumer.
            if (!lane.Decodes)
            {
                try
                {
                    await ReadSplitAsync(lane).ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    // Its read slot to the next split waiting, which reads for itself.
                    using (EnterLanes())
                    {
                        Window.ReadSlots++;
                        StartReads(Window);
                    }

                    // Short of room, the split is the consumer's to run; failed, its failure.
                    if (!HoldBack(lane, error))
                    {
                        lane.Failed(error);
                        Settled();
                    }

                    continue;
                }

                if (!TryDecodeRead(lane))
                {
                    continue;
                }
            }

            lane.Decodes = false;
            int root;
            try
            {
                root = DecodeSplit(lane);
            }
            catch (Exception error)
            {
                HandOff(lane);
                if (!HoldBack(lane, error))
                {
                    lane.Failed(error);
                    Settled();
                }

                continue;
            }

            HandOff(lane);
            lane.Done(root);
            Settled();
        }
    }

    /// <summary>A split under way ended: a consumer that waits for one looks again.</summary>
    private void Settled()
    {
        using (EnterLanes())
        {
            Window.Settled();
        }
    }

    /// <summary>The reads of the split <paramref name="lane"/> was given: what it waits for from the store, and no core.</summary>
    /// <param name="lane">The split's lane.</param>
    [AsyncMethodBuilder(typeof(KeptAsyncMethodBuilder))]
    private async ValueTask ReadSplitAsync(Lane lane)
    {
        ScanContext context = lane.Context;
        RowRange rows = lane.Rows;
        long batch = lane.Sequence;
        context.Batch = batch;

        // Each split is a window of its own on the lanes. Grouped as one lane would group them, the
        // splits of a window decode it once for all of them, and the lanes holding its other splits
        // wait for that decode: with a zone per split, fourteen lanes did the work of two. Alone, a
        // chunk whose encoding decodes a range is decoded split by split, each by its own lane, and
        // no row twice; one that decodes whole is still decoded once and shared.
        SplitExecution.Alone(context, rows);
        context.Reads(Scanned, _take, alone: _cursor.Reverse && batch == 0);
        try
        {
            Register(context, rows);

            // A segment another lane is reading is waited for rather than read twice, the batch's own claims read meanwhile;
            // once it is in, the claim fills it.
            bool along = true;
            while (_segments.Claim(
                context.Segments, batch, lane, along && context.Along is { } specs ? specs.Specs : default,
                along && context.Along is { } batches ? batches.Batches : default))
            {
                along = false;
                await _segments.ReadOwnAsync(context.Segments, batch, _source, context.OwnSegments(), _metrics, _token)
                    .ConfigureAwait(false);
                await lane.ReadByOthersAsync().ConfigureAwait(false);
            }

            // The segments read along are in the set, claimed by the first claim: what named them goes back.
            context.Along?.Clear();
            bool read = NoteRequests(context);
            await ReadAsync(context.Segments, read).ConfigureAwait(false);
            if (read)
            {
                _segments.Publish(context.Segments, batch);
            }
        }
        catch (Exception error)
        {
            // A split only stopped, short of room, leaves the scan sharing its reads: the batches
            // waiting for what it claimed claim it in their turn.
            GiveUpRead(lane, error);
            context.ResetBatch();
            throw;
        }
    }

    /// <summary>The decode of the split <paramref name="lane"/> has read: computes, on whichever lane or flow runs it.</summary>
    private int DecodeSplit(Lane lane)
    {
        ScanContext context = lane.Context;
        RowRange rows = lane.Rows;
        try
        {
            // A split the consumer runs, which no lane runs beside, says when its decode began.
            if (_extras is LaneWindow { Inline: true } window)
            {
                window.Decoding = Stopwatch.GetTimestamp();
            }

            ScanCounters.Served(_metrics, context.Segments);
            int root = !_compact && !_filterProven ? ExecuteSelected(lane, rows) : ExecuteFiltered(lane, rows);

            // What the consumer that takes batches over adds to each, beside its decode: a merge's input, its keys.
            if (_extras is LaneWindow { Handover.Prepare: { } prepare })
            {
                lane.Prepared = prepare(Bind(lane, root, rows.Start), lane.Prepared);
            }

            return root;
        }
        catch (Exception error)
        {
            // A decode only stopped, short of room or met by a chunk another lane decodes, is run again: the scan goes
            // on sharing its reads.
            if (!Stops(error))
            {
                _segments.Abandon(lane.Sequence);
            }

            Unbind(lane);
            context.ResetBatch();
            throw;
        }
    }

    /// <summary>
    /// The lane's own batch, bound to <paramref name="root"/> of its context, once a split: a scan whose consumer takes
    /// batches over. Bound already for the split by its preparation, it is the same batch at its delivery.
    /// </summary>
    private static RecordBatch Bind(Lane lane, int root, long startRow)
    {
        if (lane.Owned is { } owned)
        {
            if (!lane.Bound)
            {
                owned.Rebind(lane.Context, root, startRow);
                lane.Bound = true;
            }

            return owned;
        }

        lane.Bound = true;
        return lane.Owned = new RecordBatch(lane.Context, root, startRow);
    }

    /// <summary>Lets the lane's own batch go, bound or not: it may be bound to the lane's next split.</summary>
    private static void Unbind(Lane lane)
    {
        if (lane.Bound)
        {
            lane.Bound = false;
            lane.Owned!.Dispose();
        }
    }

    private async Task DisposePipelinedAsync()
    {
        ReleaseCurrent();

        // The splits waiting for a read slot, and those read and waiting for a decode, are withdrawn, since nothing would ever
        // run them; the lanes still reading one are awaited, and report it read rather than wait for a decode.
        using (EnterLanes())
        {
            LaneWindow window = Window;
            for (long split = _started - window.Queued; split < _started; split++)
            {
                _lanes[(int)(split % _lanes.Length)]!.Running = false;
            }

            _started -= window.Queued;
            window.Queued = 0;
            for (long split = _delivered; split < _started; split++)
            {
                Lane lane = _lanes[(int)(split % _lanes.Length)]!;
                if (lane.Parked || lane.Held || (lane.Dropped && !lane.Decoded))
                {
                    // Read and published, it claims nothing: what it holds goes as a decoded split's does. One left to
                    // the consumer, short of room, reported nothing and holds nothing.
                    lane.Parked = false;
                    lane.Held = false;
                    lane.Running = false;
                    lane.Context.ResetBatch();
                }
                else
                {
                    lane.Awaited = true;
                }
            }
        }

        for (int i = 0; i < MadeLaneCount; i++)
        {
            if (MadeLane(i) is not { Running: true } lane)
            {
                continue;
            }

            // An abandoned split's failure has no one to report to: it is counted.
            await lane.Ended.ConfigureAwait(false);
            VortexTelemetry.Ended(lane.Failure, "scan.split");
            lane.Running = false;
            Unbind(lane);
            lane.Context.ResetBatch();
        }

        DisposeLanes();
    }

    private bool HasPendingWork()
    {
        for (int i = 0; i < MadeLaneCount; i++)
        {
            if (MadeLane(i) is { Running: true })
            {
                return true;
            }
        }

        return false;
    }

    private void ReleaseCurrent()
    {
        RecordBatch? batch = _held ? _current : null;
        Lane? lane = _currentLane;
        _held = false;
        _currentLane = null;
        if (batch is not null && lane is not null)
        {
            NoteDecoded(batch, lane);
        }

        // A batch the consumer took over stays, its lane with it, until it is given back (TakeBack).
        if (lane is { Handed: true })
        {
            return;
        }

        if (lane is { Bound: true })
        {
            Unbind(lane);
        }
        else
        {
            batch?.Dispose();
        }

        // The lane holds nothing once its batch is gone, and takes the next split.
        if (lane is not null)
        {
            ReturnLane(lane);
        }
    }

    /// <summary>
    /// Takes <paramref name="batch"/> over for the consumer, when it is the current batch of a scan that hands its batches
    /// over: the scan keeps it, its lane and what it reads, past its next step, until <see cref="TakeBack"/>.
    /// </summary>
    internal bool TryHandOver(RecordBatch batch, out object? prepared, out bool same)
    {
        // The current batch, or a view a wrapper made of it in its arena, an object's columns reshaped there.
        if (_extras is LaneWindow { Handed: { } handed } && _held && _currentLane is { Handed: false } lane
            && (ReferenceEquals(batch, _current) || ReferenceEquals(batch.Arena, _current!.Arena)))
        {
            lane.Handed = true;
            handed.Add(lane);
            prepared = lane.Prepared;
            same = ReferenceEquals(batch, _current);
            return true;
        }

        prepared = null;
        same = false;
        return false;
    }

    /// <summary>
    /// Gives back <paramref name="batch"/>, taken over before: its lane takes splits again, and what the oldest batch still
    /// held no longer reads is released.
    /// </summary>
    internal void TakeBack(RecordBatch batch)
    {
        if (_extras is not LaneWindow { Handed: { } handed })
        {
            return;
        }

        int at = 0;
        while (at < handed.Count && !ReferenceEquals(handed[at].Owned, batch))
        {
            at++;
        }

        if (at == handed.Count)
        {
            return;
        }

        Lane lane = handed[at];
        handed.RemoveAt(at);
        lane.Handed = false;
        if (_disposed)
        {
            // The scan ended while the consumer held the batch: the lane goes now, and with the last batch what they read.
            LetLaneGo(lane);
            if (handed.Count == 0)
            {
                EndDisposal();
            }

            return;
        }

        // Still the current batch, it goes back at the next step as any other.
        if (_held && ReferenceEquals(_currentLane, lane))
        {
            return;
        }

        // A lane made past the window, for the batches the consumer held, goes back to the pool with its blocks rather than
        // stay idle holding them: the window's lanes are what the scan keeps.
        LaneWindow lanes = (LaneWindow)_extras;
        if (lanes.Count > _lanes.Length)
        {
            using (EnterLanes())
            {
                lanes.Remove(lane);
            }

            LetLaneGo(lane);
        }
        else
        {
            Unbind(lane);
            ReturnLane(lane);
        }
        long floor = handed.Count > 0 ? Math.Min(handed[0].Sequence, _delivered - 1) : _delivered - 1;
        _segments.Release(floor);
        _retained.Release(floor);

        // Its place in the window back, the splits ahead start again while the consumer works on its current batch: but
        // not while the consumer runs a split itself, short of room, which gives batches back to make that room.
        if (!_drained && lanes.Handover is not { Running: true })
        {
            Pump();
        }
    }

    /// <summary>
    /// What the scan may release once batch <paramref name="sequence"/> is delivered: what no batch from it on reads, and
    /// none from the oldest batch the consumer still holds on either.
    /// </summary>
    private long ReleaseFloor(long sequence) =>
        _extras is LaneWindow { Handed: { Count: > 0 } handed } ? Math.Min(handed[0].Sequence, sequence) : sequence;

    /// <summary>
    /// Makes the batch over <paramref name="root"/> current: the one the previous step disposed,
    /// bound again so that a step allocates nothing, or a new one at the first step.
    /// </summary>
    private RecordBatch Deliver(Lane lane, int root, long startRow)
    {
        // A consumer that takes batches over is given each lane's own batch, which the next step does not rebind.
        if (_extras is LaneWindow { Handover: not null })
        {
            _current = Bind(lane, root, startRow);
        }
        else if (_current is { } spare)
        {
            spare.Rebind(lane.Context, root, startRow);
        }
        else
        {
            _current = new RecordBatch(lane.Context, root, startRow);
        }

        _held = true;
        return _current;
    }

    /// <summary>
    /// Counts the blocks of the batch being released, now that its consumer is done with it: all
    /// of them for a consumer that reads the columns; for one that reads encoded forms itself, only
    /// when the filter, the consumer or the reader left some column of it in canonical form.
    /// </summary>
    private void NoteDecoded(RecordBatch batch, Lane lane)
    {
        if (_metrics is null)
        {
            return;
        }

        if (_sinkDecodes
            && !ScanCounters.Decoded(batch.Arena, batch.RootIndex)
            && !ScanCounters.Decoded(batch.Arena, lane.ReadRoot))
        {
            return;
        }

        _metrics.AddBlocksDecoded(_decodedBlocks.Add(lane.Rows, Wanted, _live, Proven));
    }

    /// <summary>
    /// Puts a lane that holds no split on top of the idle ones, on the lanes. One of a scan that reads further than it
    /// decodes gives its blocks back to the pool first: each of its splits in flight is on a lane, and the blocks of those
    /// that are only read would lie idle.
    /// </summary>
    private void ReturnLane(Lane lane)
    {
        if (_extras is LaneWindow lanes)
        {
            if (lanes.ReadAhead > 0)
            {
                lane.Context.Canonical.Reset();
            }

            using (EnterLanes())
            {
                lanes.Return(lane);
            }
        }
        else if (Ahead is { } ahead)
        {
            lane.Context.Canonical.Reset();
            ahead.Free(lane);
        }
    }

    /// <summary>How many lanes the scan has made: on the lanes, as many as its splits in flight needed; else its one lane.</summary>
    private int MadeLaneCount => _extras is LaneWindow lanes ? lanes.Count : _lanes.Length;

    /// <summary>Lane <paramref name="index"/> of those <see cref="MadeLaneCount"/> counts.</summary>
    private Lane? MadeLane(int index) => _extras is LaneWindow lanes ? lanes.LaneAt(index) : _lanes[index];

    private void DisposeLanes()
    {
        // A batch the consumer took over outlives the scan: a wrapper disposes the scan as soon as it ends, while the
        // consumer still reads its last batches. Its lane, and what the batches read, go once it is given back (TakeBack).
        bool holding = _extras is LaneWindow { Handed.Count: > 0 };
        for (int i = 0; i < MadeLaneCount; i++)
        {
            if (MadeLane(i) is { } lane)
            {
                lane.Stop();
                if (!lane.Handed)
                {
                    LetLaneGo(lane);
                }
            }
        }

        // The lanes of the reads ahead past the first, which is the scan's first lane; what they took of the pool, back.
        if (Ahead is { } ahead)
        {
            ahead.Settle();
            for (int i = 1; i < ahead.Lanes.Length; i++)
            {
                if (ahead.Lanes[i] is { } lane)
                {
                    ScanContexts.Shared.Return(lane.Context);
                }
            }
        }

        if (_along?.End() is { } along)
        {
            ScanContexts.Shared.Return(along);
        }

        _along = null;
        if (!holding)
        {
            EndDisposal();
        }
    }

    /// <summary>What a lane holds, back to the pool: its batch, what the handover prepared of it, its context.</summary>
    private static void LetLaneGo(Lane lane)
    {
        Unbind(lane);
        (lane.Prepared as IDisposable)?.Dispose();
        lane.Prepared = null;
        ScanContexts.Shared.Return(lane.Context);
    }

    /// <summary>
    /// The end of the scan's disposal, once no lane runs and no batch is held: the held segments and the retained chunks
    /// carry references of their own, and the locks they and the window were lent go back to the process.
    /// </summary>
    private void EndDisposal()
    {
        _segments.Dispose();
        _retained.Dispose();
        (_extras as LaneWindow)?.ReturnGate();

        // Last: what the scan's blocks still hold goes back to its memory; a batch the caller keeps is the caller's.
        _room.Dispose();
        _owner?.Dispose();
    }

    /// <summary>
    /// One split in flight, from the pump that gives it to the delivery of its batch: its own
    /// <see cref="ScanContext"/>, never shared.
    /// </summary>
    /// <remarks>
    /// A lane runs one loop for the whole scan, started with its first split: the loop waits for a
    /// split on one reusable source and reports the batch on another, and both resume their waiter
    /// on the thread pool. So a split allocates nothing, where a <c>Task.Run</c> per split would
    /// allocate a task and its promise, and a split that suspends rents its state machine. A lane
    /// is given its split when the scan's window has room and runs it when its degree does, which
    /// for a take, whose window is wider than its degree, may be later.
    /// </remarks>
    /// <summary>What few lanes keep: one of a scan whose consumer takes batches over, its own batch and what the handover made of it; one whose split was stopped, why.</summary>
    private sealed class LaneHand
    {
        internal RecordBatch? Owned;
        internal object? Prepared;

        // What a lane keeps of a split in flight that was stopped, or let go of (see Lane).
        internal long? Busy;
        internal bool Held;
        internal bool Dropped;
    }

    private sealed class Lane : SegmentWaiter
    {
        // What the lane's loop awaits for its next split, and what the consumer awaits of the split in flight, made as the lane
        // is first given a split: a lane the consumer runs alone makes neither. Both go on on the pool.
        private Execution.LaneSignal<bool>? _go;
        private Execution.LaneSignal<int>? _done;
        private Task? _loop;

        internal Lane(ScanContext context) => Context = context;

        internal ScanContext Context { get; }

        /// <summary>When the lane of the session's the split in flight decodes on was taken, for its giving back.</summary>
        internal long Entered { get; set; }

        /// <summary>Whether the split is read and waits for a decode: a lane of the session's freed, or the consumer.</summary>
        internal bool Parked { get; set; }

        /// <summary>Whether the consumer awaits the split, which once read is reported to it rather than parked.</summary>
        internal bool Awaited { get; set; }

        /// <summary>Whether the loop's next signal is the decode of its split read, on a lane a decode that ended handed it.</summary>
        internal bool Decodes { get; set; }

        // What a lane of a scan whose consumer takes batches over keeps, made with its first batch: a scan whose consumer
        // takes none pays one reference a lane, its allocation being held to a ceiling.
        private LaneHand? _hand;

        /// <summary>The lane's own batch, for a scan whose consumer takes batches over: one a lane, never rebound while taken.</summary>
        internal RecordBatch? Owned
        {
            get => _hand?.Owned;
            set => (_hand ??= new LaneHand()).Owned = value;
        }

        /// <summary>What the handover's preparation made of the lane's batch, kept with the lane to reuse.</summary>
        internal object? Prepared
        {
            get => _hand?.Prepared;
            set
            {
                if (_hand is not null || value is not null)
                {
                    (_hand ??= new LaneHand()).Prepared = value;
                }
            }
        }

        /// <summary>Whether the consumer took the lane's batch over and has not given it back.</summary>
        internal bool Handed { get; set; }

        /// <summary>Whether <see cref="Owned"/> is bound to the lane's split, until it is let go.</summary>
        internal bool Bound { get; set; }

        internal RowRange Rows { get; set; }

        /// <summary>The number of the split in <see cref="Rows"/> among the splits the scan started, in the order it walks them.</summary>
        internal long Sequence { get; set; }

        /// <summary>The split as the readers decoded it, before the filter and the trim: what says whether a block was decoded.</summary>
        internal int ReadRoot { get; set; }

        /// <summary>Whether a split was started on this lane and its result not yet taken.</summary>
        internal bool Running { get; set; }

        // What follows is kept with what a lane of a scan whose consumer takes batches over keeps (LaneHand): only such a
        // consumer waits for its memory, and a scan of any other pays nothing for it.

        /// <summary>
        /// Whether the split was left to the consumer, its batch reset, short of room or met by a chunk another lane
        /// decodes (<see cref="HoldBack"/>); under the lock of the splits in flight.
        /// </summary>
        internal bool Held
        {
            get => _hand?.Held ?? false;
            set
            {
                if (_hand is not null || value)
                {
                    (_hand ??= new LaneHand()).Held = value;
                }
            }
        }

        /// <summary>The key of the chunk the split met while another lane decoded it, when it was left to the consumer for it; null for none.</summary>
        internal long? Busy
        {
            get => _hand?.Busy;
            set
            {
                if (_hand is not null || value is not null)
                {
                    (_hand ??= new LaneHand()).Busy = value;
                }
            }
        }

        /// <summary>Whether the split's batch, decoded ahead, was given back short of room (<see cref="DropAhead"/>): the consumer decodes it again.</summary>
        internal bool Dropped
        {
            get => _hand?.Dropped ?? false;
            set
            {
                if (_hand is not null || value)
                {
                    (_hand ??= new LaneHand()).Dropped = value;
                }
            }
        }

        /// <summary>Whether the split's decode ended and reported its batch, which the consumer has not taken yet.</summary>
        internal bool Decoded => _done is { IsSet: true };

        /// <summary>The split in flight, to be awaited once.</summary>
        internal ValueTask<int> Completion => _done!.ResultAsync();

        /// <summary>The end of the split in flight, which the scan gave up, to be awaited once: it never throws.</summary>
        internal ValueTask Ended => _done!.EndedAsync();

        /// <summary>The failure the split in flight ended with, read once <see cref="Ended"/> completed; null for none.</summary>
        internal Exception? Failure => _done!.Failure;

        /// <summary>Gives the lane the split in <see cref="Rows"/>, starting its loop with the first one.</summary>
        internal void Assign(BatchAsyncEnumerator owner)
        {
            Running = true;
            Parked = false;
            Awaited = false;
            Decodes = false;
            if (_hand is { } hand)
            {
                hand.Held = false;
                hand.Dropped = false;
                hand.Busy = null;
            }

            (_done ??= new Execution.LaneSignal<int>()).Reset();
            _go ??= new Execution.LaneSignal<bool>();
            _loop ??= owner.LaneLoopAsync(this);
        }

        /// <summary>Lets the lane's loop run the split it was given.</summary>
        internal void Go() => _go!.Set(true);

        /// <summary>Ends the loop; the lane holds no split.</summary>
        internal void Stop()
        {
            if (_loop is not null && !Running)
            {
                _go!.Set(false);
                _loop = null;
            }
        }

        /// <summary>The next split, or false once the lane is stopped.</summary>
        internal ValueTask<bool> NextAsync() => _go!.ResultAsync();

        /// <summary>Makes the lane ready for its next split; called by the loop before it reports.</summary>
        internal void Taken() => _go!.Reset();

        internal void Done(int root) => _done!.Set(root);

        internal void Failed(Exception error) => _done!.Fail(error);

        /// <summary>
        /// What the loop does when one of its own steps throws: the split in flight fails with the error unless it already
        /// ended, and the loop is forgotten, so that the next split assigned starts a new one.
        /// </summary>
        internal void LoopFailed(Exception error)
        {
            _loop = null;
            if (_done is { IsClosed: false } done)
            {
                done.Fail(error);
            }
        }

        /// <summary>The rows the filter kept, as words in the batch's arena, when the block is delivered whole.</summary>
        internal Buffers.VortexBuffer Selection { get; set; }

        internal int Selected { get; set; }
    }
}
