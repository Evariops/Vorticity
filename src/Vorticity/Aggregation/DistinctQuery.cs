using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Compute;
using Vorticity.Expressions;
using Vorticity.Layouts;
using Vorticity.Scanning;
using Vorticity.Types;
using Vorticity.Writing;

namespace Vorticity.Aggregating;

/// <summary>
/// The distinct values of a projection: a group by its elements with no aggregate, each value
/// delivered the first time it is met. A value with no aggregate is final as soon as it is seen,
/// so the result streams whatever the key, and holds the values met, not the rows read.
/// </summary>
internal sealed class DistinctQuery : ResultQuery
{
    private VortexSchema? _schema;

    // The record the result's columns are named and typed by, if any.
    private readonly (VortexSchema Record, Type Type)? _typed;

    internal DistinctQuery(ProjectionQuery projection)
        : this(projection, Shapes(projection), KeysOf(projection), null, 0, long.MaxValue)
    {
    }

    private DistinctQuery(ProjectionQuery projection, ColumnShape[] keys, IResultNode[] nodes, (VortexSchema Record, Type Type)? typed, long skip, long take)
    {
        Projection = projection;
        Keys = keys;
        Nodes = nodes;
        Plan = new AggregationPlan([], keys);
        _typed = typed;
        Columns = NewColumns();
        Skip = skip;
        Take = take;
    }

    /// <summary>
    /// The result's columns made anew: each keeps what it reads a batch of values with, and each applier
    /// of the core that delivers them writes with a set of its own.
    /// </summary>
    internal ResultColumn[] NewColumns()
    {
        if (_typed is not { } typed)
        {
            return Natural(Nodes, Keys);
        }

        ResultColumn[] columns = new ResultColumn[Nodes.Length];
        for (int i = 0; i < columns.Length; i++)
        {
            columns[i] = Nodes[i].Column(typed.Record[i], Keys, i, typed.Type);
        }

        return columns;
    }

    internal ProjectionQuery Projection { get; }

    internal ColumnShape[] Keys { get; }

    internal IResultNode[] Nodes { get; }

    internal AggregationPlan Plan { get; }

    internal ResultColumn[] Columns { get; }

    internal long Skip { get; }

    internal long Take { get; }

    /// <summary>The most values the last run held at once: every one met, or a batch's on a column that streams.</summary>
    internal long PeakValues { get; set; }

    /// <summary>What the core did on the last run's path through it; null when the run took the values on the reader's thread, or no lane's cache filled.</summary>
    internal CoreRun? LastCore { get; set; }

    /// <summary>The lanes the last run met the values on, each with an index of its own (<see cref="DistinctLanes"/>), the reader's thread apart; none when it took no such lanes.</summary>
    internal int LastLanes { get; set; }

    /// <summary>The most bytes of batches the core's path handed on and the reader had not given back, at once.</summary>
    internal long PeakEmitted { get; set; }

    internal override VortexSchema Schema
    {
        get
        {
            if (_schema is null)
            {
                VortexField[] fields = new VortexField[Columns.Length];
                for (int i = 0; i < fields.Length; i++)
                {
                    fields[i] = new VortexField(Columns[i].Name, Columns[i].Type);
                }

                _schema = VortexSchema.Create(fields);
            }

            return _schema;
        }
    }

    internal override VortexSession Session => Projection.Session;

    internal override ScanCounters Counters => Projection.Counters;

    internal override IAsyncEnumerator<RecordBatch> BatchesAsync(CancellationToken cancellationToken) => new DistinctBatches(this, cancellationToken);

    /// <summary>The projection's plan, and the question: the distinct values of its columns, an aggregate by them alone.</summary>
    internal override async ValueTask<ScanPlan> ExplainAsync(bool analyze, CancellationToken cancellationToken)
    {
        ScanPlan plan = await Projection.ExplainAsync(analyze, cancellationToken).ConfigureAwait(false);
        ScanSpec spec = Projection.SourceSpec(keepEncodings: true, out _);
        return spec.Query is { } query ? plan with { Logical = query.Aggregating(Plan, null).Text } : plan;
    }

    internal override ResultQuery As(VortexSchema record, Type type)
    {
        if (record.Count != Nodes.Length)
        {
            throw new VortexSchemaException(
                $"{type.Name} has {record.Count} members and the projection {Nodes.Length} elements: a record takes the elements in order, one member each.");
        }

        return new DistinctQuery(Projection, Keys, Nodes, (record, type), Skip, Take);
    }

    internal override ResultQuery Limit(long skip, long take)
    {
        (long from, long count) = Within(Skip, Take, skip, take);
        return new DistinctQuery(Projection, Keys, Nodes, _typed, from, count);
    }

    private static ColumnShape[] Shapes(ProjectionQuery projection)
    {
        ColumnShape[] keys = new ColumnShape[projection.Elements.Length];
        for (int i = 0; i < keys.Length; i++)
        {
            keys[i] = new ColumnShape(projection.Elements[i].Source);
        }

        return keys;
    }

    private static IResultNode[] KeysOf(ProjectionQuery projection)
    {
        IResultNode[] nodes = new IResultNode[projection.Elements.Length];
        for (int i = 0; i < nodes.Length; i++)
        {
            nodes[i] = projection.Elements[i].Key(i);
        }

        return nodes;
    }

    private static ResultColumn[] Natural(IResultNode[] nodes, ColumnShape[] keys)
    {
        ResultColumn[] columns = new ResultColumn[nodes.Length];
        for (int i = 0; i < columns.Length; i++)
        {
            columns[i] = nodes[i].Column(TupleNames.Item(i), keys);
        }

        return columns;
    }
}

/// <summary>
/// The batches of a <c>Distinct</c>: for each batch of the scan, the values it is the first to
/// hold, numbered by the key index and written as the index holds them.
/// </summary>
internal sealed class DistinctBatches : ResultBatches
{
    private readonly DistinctQuery _query;
    private readonly CancellationToken _cancellationToken;
    private IAsyncEnumerator<RecordBatch>? _inner;
    private AggregationPartition? _partition;
    private AggregationOutcome? _outcome;

    // The outcome a spilled part's values are told through, pointed at each part's set.
    private AggregationOutcome? _told;
    private StructStore? _store;
    private CanonicalArena? _arena;
    private RecordBatch? _current;
    private ScratchBlock<int> _groups;
    private ScratchBlock<int> _open;
    private int _streaming = -1;
    private long _met;
    private bool _begun;
    private bool _ended;

    // What the index of the values met holds, reserved in the session's budget as it grows; given
    // back when the stream ends.
    private QueryMemory? _memory;

    // What the index wrote to the scratch when the budget held it no more, the core unable to take a key
    // of its kind. The values of the first run were told as they were met; from it on, the stream tells
    // none until the scan is done, when the runs come back part by part and each value no told run holds
    // is told: the runs, null before; the sections to read next, and what the last read held; their
    // values, those of the told run first, and the next of them to tell.
    private SpillScope? _spill;
    private bool _silent;
    private SpillRun[]? _runs;
    private HashSpan _span;
    private long _held;

    // The most bytes of a run's sections a part's read takes at once (NextToldAsync).
    private int _readBytes;
    private GroupKeys? _set;
    private TableArrays? _setAccount;
    private int _next;

    // The numbers of the values met and not told yet, and the first one's place in the window.
    private int _tellNext;
    private int _tellEnd;
    private long _tellAt;
    private bool _forgets;

    // The lanes' path: the scan as one stream reads it; the ranges after the first rows, null once judged; how many the first
    // rows are, and those of them its filter kept; whether their values wait for the judgement to be told; the index a lane starts with; the lanes, and how many were admitted.
    private ScanSpec? _spec;
    private RowRange[]? _rest;
    private long _firstRows;
    private long _read;
    private bool _untold;
    private Func<AggregationPartition>? _index;
    private DistinctLanes? _lanes;
    private int _admitted;

    // The core's path: the pass on its own task, on several lanes, each
    // value told as it enters its part's set; the batch delivered, whose store goes back once the next
    // is; the values passed, in the window or not; the arena a batch the window cuts is cut into.
    private DistinctEmitter? _emitter;
    private Task? _pass;
    private CancellationTokenSource? _stopping;
    private PartSlate? _given;
    private long _position;
    private CanonicalArena? _cut;

    internal DistinctBatches(DistinctQuery query, CancellationToken cancellationToken)
    {
        _query = query;
        _cancellationToken = cancellationToken;
    }

    private protected override QueryMemory? Memory => _ended ? null : _memory;

    internal override QueryMemory? Holder => _ended ? null : _emitter?.Pass ?? _memory;

    internal override bool GoesOnByItself => _emitter is not null;

    internal override RecordBatch Built => _current!;

    internal override VortexSession Session => _query.Session;

    internal override VortexSchema Schema => _query.Schema;

    internal override int BatchRows => GroupBatches.Rows;

    internal override CancellationToken CancellationToken => _cancellationToken;

    internal override IDisposable? Leave()
    {
        LeftBatch left = new LeftBatch(_current, _store, _arena, new LeftBatch(null, _given?.Store, _given?.Arena, new LeftBatch(null, null, _cut)));
        _current = null;
        _store = null;
        _arena = null;
        _given = null;
        _cut = null;
        return left;
    }

    [AsyncMethodBuilder(typeof(Vorticity.Execution.KeptAsyncMethodBuilder<>))]
    internal override async ValueTask<bool> BuildAsync()
    {
        if (_ended)
        {
            return false;
        }

        long end = _query.Take == long.MaxValue ? long.MaxValue : _query.Skip + _query.Take;
        if (!_begun)
        {
            await StartAsync().ConfigureAwait(false);
        }

        // The pass of the core's path goes on by itself, waited for here.
        using QueryMemory.Doing running = _emitter is null ? _memory!.Runs() : default;
        while (_emitter is null)
        {
            if (_tellNext < _tellEnd)
            {
                Tell();
                return true;
            }

            // Once the values asked for are met the scan is asked for nothing more.
            if (_runs is not null || _met >= end)
            {
                break;
            }

            if (_lanes is { } lanes)
            {
                if (!await FollowAsync(lanes, end).ConfigureAwait(false))
                {
                    break;
                }

                continue;
            }

            if (!await _inner!.MoveNextAsync().ConfigureAwait(false))
            {
                if (_rest is null)
                {
                    break;
                }

                await JudgeAsync(end).ConfigureAwait(false);
                continue;
            }

            RecordBatch batch = _inner.Current;
            if (_partition!.MustEvict(batch.SelectedRows))
            {
                if (_untold)
                {
                    // The budget cannot hold the first rows' values, which the core spills as it tells them.
                    await TakeCoreAsync().ConfigureAwait(false);
                    continue;
                }

                // Its values were told as they were met; those met from now on are told at the end. Those of a sorted column's
                // values before were forgotten, and no row to come holds one.
                _streaming = -1;
                await _partition.EvictAsync(_cancellationToken).ConfigureAwait(false);
                _silent |= _partition.Evicted;
            }

            int before = _partition.Keys!.Count;
            _read += _rest is null ? 0 : batch.SelectedRows;
            _partition.Process(batch);
            if (!_silent && !_untold)
            {
                Met(before, end);
            }
        }

        if (_emitter is not null)
        {
            return await NextEmittedAsync().ConfigureAwait(false);
        }

        if (_silent && await NextToldAsync(end).ConfigureAwait(false))
        {
            return true;
        }

        if (_lanes is { } done)
        {
            _lanes = null;
            await done.DisposeAsync().ConfigureAwait(false);
        }

        Release();
        return false;
    }

    /// <summary>The question begun: the core's pass, or the scan of the rows, the first of them alone when the lanes may be worth the rest.</summary>
    private async ValueTask StartAsync()
    {
        ProjectionQuery projection = _query.Projection;
        ScanSource source = projection.Host.Source;
        projection.Host.Begin();
        _begun = true;

        // A group by with no aggregate; on a column the statistics say is sorted, a value
        // below the last one met never comes back, so the index forgets it.
        AggregationPlan plan = _query.Plan;
        for (int c = 0; c < plan.Keys.Length && _streaming < 0; c++)
        {
            _streaming = AggregationEngine.IsSorted(source, plan.Keys[c]) ? c : -1;
        }

        // The key's columns in the form they arrive in: a dictionary groups by code.
        ScanSpec spec = projection.SourceSpec(keepEncodings: true, out _) with
        {
            SinkDecodes = true,
            PositionsUnread = true,
            Options = projection.Host.Spec().Options with { Compact = false },
        };

        // The core reads the structures itself: for a key it may take, they wait for the lanes to be worth it.
        bool core = CoreTakes(projection);
        if (!core && Cuts(source, spec))
        {
            spec = await AnalyzedAsync(source, spec).ConfigureAwait(false);
        }

        RowRange[]? ranges = await RangesAsync(source, spec, core).ConfigureAwait(false);
        if (core && ranges is null)
        {
            StartCore(projection);
            return;
        }

        (ColumnShape[] columns, int[] inputs) = AggregationEngine.Columns(plan, []);
        _memory = QueryMemory.Start(source.Session);

        // Under a budget that would cut them, batches of new values a sixteenth of its ceiling at most,
        // which the index takes past it before it goes to the scratch.
        spec = AggregationEngine.Batched(spec, _memory, 1, plan.LanesSpill ? AggregationEngine.LaneRowBytes : 0);
        await AggregationEngine.AdmitAsync(_memory, 1, spec.Options.BatchRows, _cancellationToken).ConfigureAwait(false);

        // The statistics' bounds, as a group by takes them: an integer they bound is numbered by its
        // value, in pages, where without them it was hashed, twice as long at a million values
        // A sorted column keeps the index that forgets.
        KeyFacts? facts = _streaming < 0 ? await AggregationEngine.FactsAsync(source, plan.Keys, _cancellationToken).ConfigureAwait(false) : null;
        _spill = plan.LanesSpill ? new SpillScope(source.Session.Options, _memory) : null;
        _partition = new AggregationPartition(plan, [], columns, inputs, sorted: _streaming == 0 && plan.Keys.Length == 1, _streaming, facts: facts, memory: _memory)
        {
            Spill = _spill,
        };
        plan.Watch?.Invoke([_partition]);
        _outcome = new AggregationOutcome(plan, _partition.Slots, _partition.Keys, default);
        _spec = spec;
        if (ranges is not null && _partition.Keys!.Spills)
        {
            // The first rows on this thread, which answer as soon as one stream's would and show the values the column holds;
            // those the core may take are told once it is known not to.
            _index = () => new AggregationPartition(plan, [], columns, inputs, sorted: false, facts: facts, memory: _memory);
            _rest = ranges[1..];
            _firstRows = ranges[0].Length;
            _untold = core;
            spec = spec with { Rows = ranges[0] };
        }

        _inner = source.Rows.BatchesAsync(spec, projection.Counters).GetAsyncEnumerator(_cancellationToken);
    }

    /// <summary>
    /// The rows of <paramref name="spec"/> cut into the ranges lanes would take, in their order, after a first one of an
    /// eighth of <see cref="AggregationPlan.DistinctLanesFrom"/> rows, which says whether they do, a sixty-fourth for a key
    /// the <paramref name="core"/> may take, which reads them again; null for a question of one lane, of too few rows, of a
    /// sorted column, which one index forgets as it goes, or over a store whose reads are round trips, whose one stream
    /// reads ahead of its decode.
    /// </summary>
    private async ValueTask<RowRange[]?> RangesAsync(ScanSource source, ScanSpec spec, bool core)
    {
        if (!Cuts(source, spec))
        {
            return null;
        }

        long least = _query.Plan.DistinctLanesFrom;
        int degree = Degree(source, spec);
        RowRange[]? cuts = AggregationEngine.StreamingRanges(source, spec, degree)
            ?? (source is not FileScanSource && source.Tasks is { } tasks ? await tasks.PiecesAsync(spec, degree, _cancellationToken).ConfigureAwait(false) : null);
        cuts = Alive(cuts, spec.Analysis?.Live);
        if (cuts is null)
        {
            return null;
        }

        long rows = 0;
        for (int i = 0; i < cuts.Length; i++)
        {
            if (i > 0 && cuts[i].Start < cuts[i - 1].End)
            {
                return null;
            }

            rows += cuts[i].Length;
        }

        if (rows < least)
        {
            return null;
        }

        // The first range: the cuts up to the first rows asked for, the one they end in cut there when it goes far past them.
        long first = Math.Max(1, core ? least / 64 : least / 8);
        List<RowRange> ranges = [];
        int next = 0;
        long end = cuts[0].Start;
        for (long read = 0; read < first && next < cuts.Length; next++)
        {
            RowRange cut = cuts[next];
            long left = first - read;
            if (cut.Length > 2 * left)
            {
                end = cut.Start + left;
                ranges.Add(new RowRange(end, cut.End));
                next++;
                break;
            }

            read += cut.Length;
            end = cut.End;
        }

        ranges.Insert(0, new RowRange(cuts[0].Start, end));
        ranges.AddRange(cuts.AsSpan(next));
        return ranges.Count > 1 ? [.. ranges] : null;
    }

    /// <summary>
    /// <paramref name="spec"/> with the blocks a file's structures leave its filter, read once for the ranges and for all that
    /// read them.
    /// </summary>
    private async ValueTask<ScanSpec> AnalyzedAsync(ScanSource source, ScanSpec spec)
    {
        if (spec.Analysis is not null || spec.Filter is not { } filter || !spec.Options.UseStatistics || source is not FileScanSource file)
        {
            return spec;
        }

        BlockMask? live = await ZonePruningPlan
            .RefineAsync(
                file.File, file.File.LayoutTree, FunctionFieldExpr.Ranges(filter), _cancellationToken, steps: null, _query.Projection.Counters, spec.Options.UseIndexes)
            .ConfigureAwait(false);
        return spec with { Analysis = new ScanAnalysis(live) };
    }

    /// <summary>Whether the rows of <paramref name="spec"/> may be cut in ranges, before anything is read of them.</summary>
    private bool Cuts(ScanSource source, ScanSpec spec) =>
        Degree(source, spec) > 1 && _streaming < 0 && spec.Take is null && !spec.MatchesNothing
        && !(source.Statistics?.RowBound is long bound and >= 0 && bound < _query.Plan.DistinctLanesFrom)
        && source.Cost?.ReadsRoundTrips != true;

    /// <summary>
    /// The cuts from the first block the zones left alive to the last: rows the filter prunes whole before them would be taken
    /// for the first rows, and show it to keep none.
    /// </summary>
    private static RowRange[]? Alive(RowRange[]? cuts, BlockMask? live)
    {
        if (cuts is null || live is null)
        {
            return cuts;
        }

        int first = 0;
        while (first < live.BlockCount && !live.IsLive(first))
        {
            first++;
        }

        int last = live.BlockCount - 1;
        while (last > first && !live.IsLive(last))
        {
            last--;
        }

        if (first == live.BlockCount)
        {
            return null;
        }

        RowRange alive = new RowRange(live.BlockRange(first).Start, live.BlockRange(last).End);
        List<RowRange> left = [];
        foreach (RowRange cut in cuts)
        {
            if (cut.Intersect(alive) is { IsEmpty: false } rows)
            {
                left.Add(rows);
            }
        }

        return left.Count > 0 ? [.. left] : null;
    }

    private static int Degree(ScanSource source, ScanSpec spec) =>
        source.Session.DegreeOf(spec.Options.DegreeOfParallelism);

    /// <summary>
    /// The first rows read: the rest goes to lanes with an index each when the values met say that they spare this thread
    /// most of its rows, else to the core when it takes the key and its values are too many for one thread's index, the
    /// first rows read again there, else to this thread.
    /// </summary>
    private async ValueTask JudgeAsync(long end)
    {
        RowRange[] rest = _rest!;
        _rest = null;
        await _inner!.DisposeAsync().ConfigureAwait(false);
        _inner = null;
        ProjectionQuery projection = _query.Projection;
        ScanSource source = projection.Host.Source;
        ScanSpec spec = _spec!;
        AggregationPartition partition = _partition!;
        RowRange rows = new RowRange(rest[0].Start, rest[^1].End);
        int lanes = _silent ? 1 : LanesFor(rows, partition, Degree(source, spec), end);
        if (lanes == 1 && _untold && !FitsReader(partition))
        {
            await TakeCoreAsync().ConfigureAwait(false);
            return;
        }

        if (_untold)
        {
            _untold = false;
            Met(0, end);
        }

        bool admitted = false;
        if (lanes > 1)
        {
            // Not admitted, the budget is another query's meanwhile: this thread goes on with the lane it holds.
            spec = await AnalyzedAsync(source, spec).ConfigureAwait(false);
            admitted = AggregationEngine.TryAdmit(_memory!, ref lanes, spec.Options.BatchRows);
        }

        if (admitted)
        {
            _admitted = lanes;
            _lanes = new DistinctLanes(source, spec, projection.Counters, _memory!, _index!, rest, _admitted, _cancellationToken);
            _query.LastLanes = _admitted;
            return;
        }

        _inner = source.Rows.BatchesAsync(spec with { Rows = rows }, projection.Counters).GetAsyncEnumerator(_cancellationToken);
    }

    /// <summary>The lanes worth taking for <paramref name="rest"/>, or for the rows of it a window would read, from what the rows <paramref name="partition"/> met hold.</summary>
    private int LanesFor(RowRange rest, AggregationPartition partition, int degree, long end)
    {
        long read = _read;
        int met = partition.Keys!.Count;
        if (read == 0)
        {
            return 1;
        }

        // The filter keeps as many of the rows to come as it kept of the first.
        double rows = rest.Length * Math.Min(1, (double)read / _firstRows);
        if (end != long.MaxValue)
        {
            rows = Math.Min(rows, DistinctLanes.RowsBefore(DistinctLanes.Values(read, met), end) - read);
        }

        return rows < _query.Plan.DistinctLanesFrom / 2 ? 1 : DistinctLanes.Worth(read, met, partition.Footprint, rows, degree, _memory!);
    }

    /// <summary>
    /// Whether the values the first rows show the column to hold stay few enough for this thread's index, as those statistics
    /// bound do (<see cref="Bounded"/>): fewer than the rows read tell from a new value a row, 200 000 from 8 192 rows, in
    /// half the room the budget leaves. Measured on 2M rows of 100 000 decimals at four lanes: 22 ms here, 33 on the core.
    /// </summary>
    private bool FitsReader(AggregationPartition partition)
    {
        int met = partition.Keys!.Count;
        double values = DistinctLanes.Values(_read, met);
        return values < CoreValues && _memory!.CanGrow((long)(4 * values * partition.Footprint / Math.Max(met, 1)));
    }

    /// <summary>
    /// The values of the next range of rows taken into the index of those met, in their order; false after the last range.
    /// When a lane is refused its memory, or the index would be, the lanes go and this thread reads the rest.
    /// </summary>
    private async ValueTask<bool> FollowAsync(DistinctLanes lanes, long end)
    {
        GivenValues? given;
        try
        {
            given = await lanes.NextAsync().ConfigureAwait(false);
        }
        catch (VortexMemoryException)
        {
            await ReadAloneAsync(lanes).ConfigureAwait(false);
            return true;
        }

        if (given is null)
        {
            return false;
        }

        if (given.Buffer is not { } buffer)
        {
            lanes.Took(given);
            return true;
        }

        AggregationPartition partition = _partition!;
        if (partition.MustEvict(given.Count))
        {
            buffer.Release();
            await ReadAloneAsync(lanes).ConfigureAwait(false);
            return true;
        }

        int before = partition.Keys!.Count;
        partition.Learn(buffer.Written.Span, given.Count);
        lanes.Took(given);
        Met(before, end);
        return true;
    }

    /// <summary>The lanes let go with what they hold, and the rows from the first range not taken on read on this thread.</summary>
    private async ValueTask ReadAloneAsync(DistinctLanes lanes)
    {
        RowRange rest = lanes.Rest;
        _lanes = null;
        await lanes.DisposeAsync().ConfigureAwait(false);
        ScanSpec spec = _spec!;
        AggregationEngine.Dismiss(_memory!, _admitted, spec.Options.BatchRows);
        _inner = _query.Projection.Host.Source.Rows.BatchesAsync(spec with { Rows = rest }, _query.Projection.Counters).GetAsyncEnumerator(_cancellationToken);
    }

    /// <summary>The first rows' values, told to no one, let go with what they held of the budget, and the core's pass started over every row.</summary>
    private async ValueTask TakeCoreAsync()
    {
        _untold = false;
        _rest = null;
        if (_inner is { } inner)
        {
            _inner = null;
            await inner.DisposeAsync().ConfigureAwait(false);
        }

        _partition!.LetGo();
        _partition = null;
        _outcome = null;
        _index = null;
        _spill?.Dispose();
        _spill = null;
        _memory!.Dispose();
        _memory = null;
        StartCore(_query.Projection);
    }

    /// <summary>
    /// Past the scan, the values the spilled index met that no told run holds, part after part: each part's
    /// values read back, the told run's first, silently, then the others', a value new to the part told as
    /// it enters, inside the window. As few parts as keep one's values within a quarter of the room the
    /// budget leaves. False past the last part.
    /// </summary>
    private async ValueTask<bool> NextToldAsync(long end)
    {
        AggregationPartition partition = _partition!;
        if (_runs is null)
        {
            // The values met since the last run go to the scratch too, untold.
            await partition.EvictAsync(_cancellationToken).ConfigureAwait(false);
            _runs = [.. partition.Runs!];
            long bytes = 0;
            foreach (SpillRun run in _runs)
            {
                bytes += run.Bytes;
            }

            QueryMemory memory = _memory!;
            long room = Math.Max(memory.Ceiling / 16, memory.Ceiling - memory.Held);
            int bits = 0;
            while (bits < SpillRun.SectionBits && 4 * (bytes >> bits) > room)
            {
                bits++;
            }

            _span = HashSpan.Of(0, SpillRun.Sections >> bits);

            // A part's sections read a slice at a time, as a group by's spilled runs are: a part of several gigabytes, which
            // a large budget allows, read whole had its length past what one read takes.
            _readBytes = (int)Math.Clamp(room / 16, SpillBuffer.PageOf(memory, 1), 64L << 20);
        }

        while (_met < end)
        {
            if (_set is null)
            {
                if (_span.Sections.First == SpillRun.Sections)
                {
                    return false;
                }

                await ReadPartAsync().ConfigureAwait(false);
            }

            GroupKeys set = _set!;
            if (_next == set.Count)
            {
                LetPartGo();
                continue;
            }

            // The part's values new to it, a batch at a time, numbered as they entered: a run of numbers.
            int count = Math.Min(set.Count - _next, GroupBatches.Rows);
            long first = _met;
            _met += count;
            long low = Math.Max(_query.Skip, first);
            long high = Math.Min(end, _met);
            int from = _next;
            _next += count;
            if (high <= low)
            {
                continue;
            }

            int told = (int)(high - low);
            Scratch.Grow(ref _groups, told);
            for (int i = 0; i < told; i++)
            {
                _groups[i] = from + (int)(low - first) + i;
            }

            StructStore store = Store();
            store.Truncate(0);
            AggregationOutcome outcome = _told ??= new AggregationOutcome(_query.Plan, [], set, default);
            outcome.Over(set);
            ResultColumn[] columns = _query.Columns;
            for (int c = 0; c < columns.Length; c++)
            {
                columns[c].Append(outcome, store.Children[c], _groups.AsSpan(0, told));
            }

            _current?.Dispose();
            CanonicalArena own = _arena!;
            own.ResetKeepingBlocks();
            _current = RecordBatch.Over(own, store.Build(own, told), low - _query.Skip, _current);
            return true;
        }

        return false;
    }

    /// <summary>
    /// The next part of the runs read into a set of its own, from an account under the query's memory: the told run's values
    /// first, silently, then the others'; the values to tell, those past the told run's, are the set's last numbers.
    /// </summary>
    /// <remarks>
    /// Refused memory, it lets the set go, no value of it told yet, and waits for what it held and the block. Once nothing
    /// else goes on that would make the room, it reads half the part's sections, and one alone past the budget. As many again
    /// at a time once the room is back.
    /// </remarks>
    private async ValueTask ReadPartAsync()
    {
        using MemoryStep step = _memory!.Step();
        _ = await step.HoldAsync(SpillBuffer.PageOf(_memory, 1), _cancellationToken).ConfigureAwait(false);
        if (_span.Doubles && _memory.CanGrow(3 * _held))
        {
            _span = _span.Double;
        }

        bool past = false;
        while (true)
        {
            SpillBuffer? buffer = null;
            try
            {
                buffer = past ? SpillBuffer.Reading(_memory, lanes: 1) : new SpillBuffer(_memory, step);
                await ReadPartAsync(_span, buffer, step, past).ConfigureAwait(false);
                _setAccount!.Step = null;
                _held = _setAccount.Reserved;
                _span = _span.Next;
                return;
            }
            catch (VortexMemoryException refused) when (refused.Asked > 0)
            {
                long held = _setAccount?.Reserved ?? 0;
                LetPartGo();
                step.Refused(held, refused.Asked);
            }
            finally
            {
                buffer?.Release();
            }

            (int first, int end) = _span.Sections;
            if (end - first == 1)
            {
                past = !await step.HoldAsync(step.Asked, _cancellationToken).ConfigureAwait(false);
            }
            else if (!await step.RoomAsync(step.Asked, _cancellationToken).ConfigureAwait(false))
            {
                _span = _span.Half;
                step.Smaller();
            }
        }
    }

    private async ValueTask ReadPartAsync(HashSpan span, SpillBuffer buffer, MemoryStep step, bool overdraws)
    {
        (int first, int past) = span.Sections;
        _setAccount = new TableArrays(_memory!) { Exact = true, Step = step, Overdraws = overdraws };
        GroupKeys set = _partition!.Keys!.ForSpill(_setAccount);
        _set = set;
        SpillRun[] runs = _runs!;
        for (int r = 0; r < runs.Length; r++)
        {
            if (r == 1)
            {
                _next = set.Count;
            }

            // As many of the run's sections at a time as a read of _readBytes takes, one at least.
            SpillRun run = runs[r];
            int section = first;
            while (section < past)
            {
                int end = section + 1;
                while (end < past && run.Starts[end + 1] - run.Starts[section] <= _readBytes)
                {
                    end++;
                }

                int length = checked((int)(run.Starts[end] - run.Starts[section]));
                if (length > 0)
                {
                    await run.File.ReadAsync(run.Starts[section], buffer.Ensure(length), _cancellationToken).ConfigureAwait(false);
                    ReadSections(run, section, end, buffer.Span(length), set);
                }

                section = end;
            }
        }

        if (runs.Length == 1)
        {
            _next = set.Count;
        }
    }

    /// <summary>The values of sections [<paramref name="first"/>, <paramref name="past"/>) of a run, read back into <paramref name="set"/>.</summary>
    private void ReadSections(SpillRun run, int first, int past, ReadOnlySpan<byte> bytes, GroupKeys set)
    {
        SpillReader reader = new SpillReader(bytes);
        for (int section = first; section < past; section++)
        {
            int count = run.Counts[section];
            if (count == 0)
            {
                // A section no value fell in was written as no byte at all, not even where its null lies.
                continue;
            }

            Scratch.Grow(ref _open, count);
            set.ReadKeys(ref reader, _open.AsSpan(0, count));
        }
    }

    /// <summary>The part's set let go, with what its account held of the query's memory.</summary>
    private void LetPartGo()
    {
        _set = null;
        _setAccount?.LetGo();
        _setAccount = null;
        _next = 0;
    }

    private protected override async ValueTask LetGoAsync()
    {
        await StopCoreAsync().ConfigureAwait(false);
        if (_lanes is not null)
        {
            await _lanes.DisposeAsync().ConfigureAwait(false);
            _lanes = null;
        }

        Release();
        if (_inner is not null)
        {
            await _inner.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Whether the core's path takes the question, when the values are many lanes' work and need no early stop: a key the core
    /// holds, no component the statistics say is sorted, no window but a skip, several lanes.
    /// </summary>
    private bool CoreTakes(ProjectionQuery projection)
    {
        ScanSource source = projection.Host.Source;
        return _query.Plan.CoreDistinct && _streaming < 0 && _query.Take == long.MaxValue
            && Degree(source, projection.SourceSpec(keepEncodings: false, out _)) > 1
            && _query.Plan.CreateKeys(sorted: false, facts: null).EntryBytes != 0
            && !Bounded(AggregationEngine.Facts(source, _query.Keys), QueryMemoryBudget.Of(source.Session).CeilingBytes);
    }

    /// <summary>
    /// The core's path started. The pass runs on its own task, on the lean core: α at 1, a
    /// part's floor at 256 entries and its batches at a kilobyte, so that a part takes its values in as
    /// soon as it has a few (at the floor of 4 096 and batches of their default size, a part of 150 000
    /// values over 256 parts got its first entry at the end), its caches and batches sized on the
    /// budget, which it spills under. Each value is told as it enters its part's set, once.
    /// </summary>
    private void StartCore(ProjectionQuery projection)
    {
        ScanSpec spec = projection.SourceSpec(keepEncodings: false, out _);
        int degree = Degree(projection.Host.Source, spec);

        // The reader counts in the degree: its continuation goes through the pool's queue, which lanes
        // as many as its threads would hold until the pass is over.
        spec = spec with { Options = spec.Options with { DegreeOfParallelism = degree - 1 } };
        int batchRows = spec.Options.BatchRows > 0 ? spec.Options.BatchRows : GroupBatches.Rows;

        // The batches handed to the reader are held under the session's budget until it gives them back, the appliers
        // awaiting it past their bound (DistinctEmitter).
        _stopping = CancellationTokenSource.CreateLinkedTokenSource(_cancellationToken);
        CancellationToken token = _stopping.Token;
        _memory ??= QueryMemory.Start(projection.Host.Source.Session);
        _emitter = new DistinctEmitter(_query, batchRows, _memory);
        AggregationPlan plan = new AggregationPlan([], _query.Keys)
        {
            Core = true,
            CoreLanes = 1,
            CoreLean = true,
            Emitter = _emitter,
        };

        // The pass on a lane of the session's it holds, waited for holding none, its scan on the degree's other lanes: the
        // reader awaits what it emits.
        _pass = Execution.Lanes.RunHeldAsync(projection.Host.Source.Session.Lanes, () => new ValueTask(PassAsync(projection, spec, plan, token)), token);
    }

    /// <summary>The values the statistics allow the key at most, when they bound every component, past which the core's path pays.</summary>
    private const long CoreValues = 1L << 21;

    /// <summary>The bytes a value takes at most in the index of the reader's thread, its key and its slot.</summary>
    private const long IndexBytes = 32;

    /// <summary>
    /// Whether the statistics bound the key to <see cref="CoreValues"/> values or fewer, whose index
    /// fits in half the budget's <paramref name="ceiling"/>: on the reader's thread it stays in a core's
    /// cache, faster than the lanes' small caches that pass nearly every row to the parts; past the
    /// budget, it would fail where the core spills. Measured on 20M rows at fourteen lanes: a million
    /// values took the core ×1.30 the reader's thread, ten million ×0.44.
    /// </summary>
    private static bool Bounded(KeyFacts facts, long ceiling)
    {
        double values = 1;
        foreach (KeyBounds? bounds in facts.Bounds)
        {
            if (bounds is not { } known)
            {
                return false;
            }

            values *= (double)known.Max - known.Min + 1;
        }

        return values <= CoreValues && values * IndexBytes <= ceiling / 2;
    }

    /// <summary>
    /// The pass of the core's path: every value told as it enters its part's set, those of the parts
    /// spilled once they come back, or, when no lane's cache ever filled, every value of the lanes'
    /// tables merged at the end; the reader's stream then completed, with the failure if any.
    /// </summary>
    private async Task PassAsync(ProjectionQuery projection, ScanSpec spec, AggregationPlan plan, CancellationToken cancellationToken)
    {
        DistinctEmitter emitter = _emitter!;
        Exception? failure = null;
        try
        {
            AggregationOutcome outcome = await AggregationEngine.RunAsync(projection.Host.Source, spec, projection.Counters, plan, cancellationToken).ConfigureAwait(false);
            try
            {
                if (outcome.Parts is CoreParts parts)
                {
                    await parts.EmitSpilledAsync(cancellationToken).ConfigureAwait(false);
                }
                else if (plan.LastRun?.Core is null && outcome.Keys is { Count: > 0 } keys)
                {
                    await emitter.EmitAloneAsync(keys, 0, keys.Count, outcome.Memory, cancellationToken).ConfigureAwait(false);
                }

                _query.PeakValues = Math.Max(_query.PeakValues, plan.LastGroups);
                _query.LastCore = plan.LastRun?.Core;
            }
            finally
            {
                outcome.Delivered();
            }
        }
        catch (Exception caught)
        {
            failure = caught;
        }
        finally
        {
            emitter.Complete(failure);
        }
    }

    /// <summary>The next batch of the values told, past the window's skip, cut where it cuts one.</summary>
    private async ValueTask<bool> NextEmittedAsync()
    {
        DistinctEmitter emitter = _emitter!;

        // Waited for without the reader's lane, which the pass may be waiting for.
        while (await Execution.HeldLane.AwaitAsync(emitter.Emitted.WaitToReadAsync(_cancellationToken)).ConfigureAwait(false))
        {
            if (!emitter.Emitted.TryRead(out PartSlate? slate))
            {
                continue;
            }

            // Out of the channel: the batch the reader holds until the next is not one the appliers wait on.
            emitter.Taken(slate);
            long first = _position;
            _position += slate.Rows;
            int from = (int)Math.Clamp(_query.Skip - first, 0, slate.Rows);
            if (from == slate.Rows)
            {
                emitter.Give(slate);
                continue;
            }

            _current?.Dispose();
            if (_given is { } given)
            {
                emitter.Give(given);
            }

            _given = slate;
            _met = _position;
            if (from == 0)
            {
                _current = RecordBatch.Over(slate.Arena, slate.Root, first - _query.Skip, _current);
                return true;
            }

            CanonicalArena cut = _cut ??= new CanonicalArena(64, QueryMemory.AccountOf(_memory));
            cut.ResetKeepingBlocks();
            int root = CanonicalSlice.SliceAcross(slate.Arena, cut, slate.Root, from, slate.Rows - from);
            _current = RecordBatch.Over(cut, root, 0, _current);
            return true;
        }

        await StopCoreAsync().ConfigureAwait(false);
        Release();
        return false;
    }

    /// <summary>The core's pass stopped and awaited, its batches let go: none is written once the reader is done.</summary>
    private async ValueTask StopCoreAsync()
    {
        if (_pass is { } pass)
        {
            _pass = null;
            await _stopping!.CancelAsync().ConfigureAwait(false);

            // Called off just above: its cancellation is the end asked for, and any other end of it the reader's to meet.
            await pass.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (pass.Exception is { InnerException: not OperationCanceledException })
            {
                await pass.ConfigureAwait(false);
            }
        }

        _current?.Dispose();
        if (_given is { } given)
        {
            _given = null;
            _emitter!.Give(given);
        }

        if (_emitter is { } emitter)
        {
            _query.PeakEmitted = Math.Max(_query.PeakEmitted, emitter.PeakWaiting);
            emitter.Release();
        }

        _stopping?.Dispose();
        _stopping = null;
        _cut?.Reset();
    }

    /// <summary>The values from number <paramref name="before"/> on met, those inside the window to tell.</summary>
    private void Met(int before, long end)
    {
        int after = _partition!.Keys!.Count;
        _query.PeakValues = Math.Max(_query.PeakValues, after);
        long first = _met;
        _met += after - before;
        long low = Math.Max(_query.Skip, first);
        long high = Math.Min(end, _met);
        _forgets = after > before;
        if (high <= low)
        {
            Forget();
            return;
        }

        // The groups are numbered as they are met: the new ones are a run of numbers.
        _tellNext = before + (int)(low - first);
        _tellEnd = _tellNext + (int)(high - low);
        _tellAt = low - _query.Skip;
    }

    /// <summary>The next of the values to tell, a batch of them at most, as the current batch.</summary>
    private void Tell()
    {
        int count = Math.Min(_tellEnd - _tellNext, Math.Max(_spec!.Options.BatchRows, GroupBatches.Rows));
        Scratch.Grow(ref _groups, count);
        for (int i = 0; i < count; i++)
        {
            _groups[i] = _tellNext + i;
        }

        StructStore store = Store();
        store.Truncate(0);
        ResultColumn[] columns = _query.Columns;
        for (int c = 0; c < columns.Length; c++)
        {
            columns[c].Append(_outcome!, store.Children[c], _groups.AsSpan(0, count));
        }

        _current?.Dispose();
        CanonicalArena own = _arena!;
        own.ResetKeepingBlocks();
        int result = store.Build(own, count);
        _current = RecordBatch.Over(own, result, _tellAt, _current);
        _tellNext += count;
        _tellAt += count;
        if (_tellNext == _tellEnd)
        {
            Forget();
        }
    }

    /// <summary>
    /// On a key that streams, the values no row to come can hold again, forgotten once delivered:
    /// every one but the last met of the sorted component, and its null. The memory is then the
    /// values of one value of it, not every value met.
    /// </summary>
    private void Forget()
    {
        if (_streaming < 0 || !_forgets)
        {
            return;
        }

        AggregationPartition partition = _partition!;
        int count = partition.Keys!.Count;
        int last = partition.LastValueGroup;
        int nullComponent = partition.ComponentNull;
        Scratch.Grow(ref _open, count);
        int open = 0;
        for (int g = 0; g < count; g++)
        {
            int component = partition.ComponentOf(g);
            if (component == last || component == nullComponent)
            {
                _open[open++] = g;
            }
        }

        if (open < count)
        {
            partition.Carry(_open.AsSpan(0, open));
        }
    }

    private StructStore Store()
    {
        if (_store is not null)
        {
            return _store;
        }

        VortexSessionOptions options = _query.Session.Options;
        MemoryAccount account = QueryMemory.AccountOf(_memory);
        _store = (StructStore)ColumnStores.Create(VortexTypes.ToDType(_query.Schema, new DTypeArena()), account, options.Extensions);
        _arena = new CanonicalArena(64, account);
        return _store;
    }

    private void Release()
    {
        _current?.Dispose();
        _store?.Release();
        _arena?.Reset();
        Scratch.Return(ref _groups);
        Scratch.Return(ref _open);
        LetPartGo();
        _spill?.Dispose();

        // The partition's index back to the pool, as a group by's tables are: left to the collector, a distinct of millions
        // of values made its index anew at every query. Its account forgets it, the query's memory going back whole.
        _partition?.Delivered();
        _partition = null;
        _memory?.Dispose();
        if (_begun && !_ended)
        {
            _ended = true;
            _query.Projection.Host.End();
        }
    }
}

/// <summary>
/// The values of a <c>Distinct</c> its core tells as they enter their parts' sets: each applier copies
/// them into a batch of the result's columns of its
/// own, handed to the reader once full or once its part is applied, the reader delivering them as they
/// come. The batches are pooled: one delivered goes back for the next.
/// </summary>
internal sealed class DistinctEmitter : CoreEmitter
{
    private readonly DistinctQuery _query;
    private readonly int _batchRows;
    private readonly Channel<PartSlate> _emitted = Channel.CreateUnbounded<PartSlate>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Lock _gate = new Lock();
    private readonly Stack<PartSlate> _slates = [];
    private readonly DType _dtype;
    private readonly QueryMemory? _memory;
    private readonly long _mostWaiting;
    private readonly long _tranche;

    // What the tranches held and the appliers that wait for room are counted under.
    private readonly Lock _room = new Lock();
    private volatile bool _released;

    // The bytes of the batches in the channel, handed on and not given back by the reader; what the budget holds for
    // them, a tranche at a time; the most of them at once; and what the appliers waiting for room await, null when none
    // waits.
    private long _waiting;
    private long _reserved;
    private long _peak;
    private TaskCompletionSource? _freed;

    /// <summary>
    /// The bytes the budget is asked for at a time as the batches waiting pass what it holds: asked a batch at a time, the
    /// budget observed its state each time, and took the lean core's distinct of 4M values from 70 to 119 ms.
    /// </summary>
    private const long Tranche = 16L << 20;

    internal DistinctEmitter(DistinctQuery query, int batchRows, QueryMemory? memory = null)
    {
        _query = query;
        _batchRows = batchRows;
        _memory = memory;
        _mostWaiting = Math.Max(1, query.Plan.EmittedBytes);
        _tranche = Math.Min(Tranche, _mostWaiting);
        _dtype = VortexTypes.ToDType(query.Schema, new DTypeArena());
    }

    /// <summary>The most bytes of batches handed on and not given back at once.</summary>
    internal long PeakWaiting => Volatile.Read(ref _peak);

    /// <summary>The batches of values handed on, in the order they were.</summary>
    internal ChannelReader<PartSlate> Emitted => _emitted.Reader;

    internal override void Emit(CoreApplier applier, GroupKeys keys, int from, int to)
    {
        if (applier.Emission is not Emission emission)
        {
            emission = new Emission(_query.NewColumns());
            applier.Emission = emission;
        }

        Copy(emission, keys, from, to);
    }

    internal override void Flush(CoreApplier applier)
    {
        if (applier.Emission is Emission emission)
        {
            Publish(emission);
        }
    }

    internal override void EmitAlone(GroupKeys keys, int from, int to)
    {
        Emission emission = new Emission(_query.NewColumns());
        Copy(emission, keys, from, to);
        Publish(emission);
        Scratch.Return(ref emission.Groups);
    }

    /// <summary>
    /// The groups [<paramref name="from"/>, <paramref name="to"/>) of <paramref name="keys"/>, held under <paramref name="memory"/>,
    /// handed on a batch at a time, the reader waited for between two when they pass what may wait: a lane's whole table, where the pass took no core.
    /// </summary>
    internal async ValueTask EmitAloneAsync(GroupKeys keys, int from, int to, QueryMemory? memory, CancellationToken cancellationToken)
    {
        Emission emission = new Emission(_query.NewColumns());
        while (from < to)
        {
            int end = (int)Math.Min(to, (long)from + _batchRows);
            Copy(emission, keys, from, end);
            Publish(emission);
            from = end;
            await ReaderAsync(memory, cancellationToken).ConfigureAwait(false);
        }

        Scratch.Return(ref emission.Groups);
    }

    internal override bool Overflowing => !_released && Volatile.Read(ref _waiting) > Volatile.Read(ref _reserved);

    /// <summary>
    /// Completes once the batches waiting for the reader fit what the budget holds for them, a tranche more asked of it
    /// first: the applier awaits the reader to give batches back, as a bounded channel's writer would, rather than fail.
    /// It holds no thread meanwhile, and the result let go ends the wait.
    /// </summary>
    internal override ValueTask RoomAsync(CancellationToken cancellationToken) =>
        Overflowing ? WaitRoomAsync(cancellationToken) : ValueTask.CompletedTask;

    private async ValueTask WaitRoomAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            Task freed;
            lock (_room)
            {
                // Released, the result lets every tranche go under this lock: none is reserved after.
                while (!_released && Volatile.Read(ref _waiting) > _reserved && Grow())
                {
                }

                if (_released || Volatile.Read(ref _waiting) <= _reserved)
                {
                    return;
                }

                // Awaited before the bytes are read again, as a batch given back leaves the bytes before it reads the
                // awaited: one of the two sees the other.
                TaskCompletionSource awaited = _freed ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                Interlocked.MemoryBarrier();
                if (Volatile.Read(ref _waiting) <= _reserved)
                {
                    return;
                }

                freed = awaited.Task;
            }

            await Execution.HeldLane.AwaitAsync(new ValueTask(freed.WaitAsync(cancellationToken))).ConfigureAwait(false);
        }
    }

    /// <summary>The appliers waiting for room woken, to look again.</summary>
    private void Free()
    {
        lock (_room)
        {
            TaskCompletionSource? freed = _freed;
            _freed = null;
            freed?.TrySetResult();
        }
    }

    /// <summary>No value comes after those handed on, or the pass failed with <paramref name="failure"/>.</summary>
    internal void Complete(Exception? failure = null) => _emitted.Writer.TryComplete(failure);

    /// <summary>A batch back in the pool once delivered; let go once the result is.</summary>
    internal void Give(PartSlate slate)
    {
        LetGo(slate);
        lock (_gate)
        {
            if (!_released)
            {
                _slates.Push(slate);
                return;
            }
        }

        slate.Release();
    }

    /// <summary>Every batch let go, those pooled and those never read: the result is done, its pass with it.</summary>
    internal void Release()
    {
        lock (_gate)
        {
            _released = true;
        }

        Free();
        foreach (PartSlate slate in _slates)
        {
            slate.Release();
        }

        _slates.Clear();
        while (_emitted.Reader.TryRead(out PartSlate? unread))
        {
            LetGo(unread);
            unread.Release();
        }

        // The tranches the budget held for the batches that waited.
        lock (_room)
        {
            if (_reserved > 0)
            {
                _memory?.LetGo(_reserved);
                _reserved = 0;
            }
        }
    }

    /// <summary>
    /// <paramref name="slate"/> taken out of the channel by the reader: no longer waiting. Counted until given back, the
    /// batch the reader holds until it reads the next kept the appliers waiting on it, and the reader on them.
    /// </summary>
    internal void Taken(PartSlate slate) => LetGo(slate);

    /// <summary>
    /// <paramref name="slate"/> no longer waiting, the appliers that wait for room woken; the tranches the budget holds
    /// kept until the result is let go.
    /// </summary>
    private void LetGo(PartSlate slate)
    {
        if (slate.Held > 0)
        {
            // The awaited read after the bytes leave, as an applier reads the bytes after it sets what it awaits: one of
            // the two sees the other.
            Interlocked.Add(ref _waiting, -slate.Held);
            slate.Held = 0;
            if (Volatile.Read(ref _freed) is not null)
            {
                Free();
            }
        }
    }

    /// <summary>
    /// The budget asked for tranches more for a batch of <paramref name="bytes"/> past those waiting for the reader, up to
    /// the most the reader may have waiting, as long as it grants them. Never waits: a batch is handed on under its part's
    /// lock, and goes whatever its bytes; its applier waits for the reader at its next point free of locks
    /// (<see cref="RoomAsync"/>).
    /// </summary>
    private void Reserve(long bytes)
    {
        lock (_room)
        {
            // Released, the result lets every tranche go under this lock: none is reserved after.
            while (!_released && Volatile.Read(ref _waiting) + bytes > _reserved && Grow())
            {
            }
        }
    }

    /// <summary>
    /// A tranche more held for the batches waiting, under the lock, up to the most they may take: a quarter of it, and so
    /// on down to <see cref="LeastTranche"/>, when the budget refuses it, as a budget the core spills under does.
    /// Whether it was.
    /// </summary>
    private bool Grow()
    {
        for (long ask = Math.Min(_tranche, _mostWaiting - _reserved); ask > 0; ask = ask > LeastTranche ? Math.Max(LeastTranche, ask / 4) : 0)
        {
            if (_memory is null || _memory.TryGrow(ask))
            {
                _memory?.Measure(ask);
                Volatile.Write(ref _reserved, _reserved + ask);
                return true;
            }
        }

        return false;
    }

    /// <summary>The least tranche asked of a budget that refused larger ones.</summary>
    private const long LeastTranche = 256 << 10;

    /// <summary>The most bytes waiting raised to <paramref name="waiting"/> when past it.</summary>
    private void Peak(long waiting)
    {
        long seen;
        while (waiting > (seen = Volatile.Read(ref _peak)) && Interlocked.CompareExchange(ref _peak, waiting, seen) != seen)
        {
        }
    }

    /// <summary>The keys of groups [<paramref name="from"/>, <paramref name="to"/>) written into the applier's batch, handed on each time it fills.</summary>
    private void Copy(Emission emission, GroupKeys keys, int from, int to)
    {
        AggregationOutcome outcome = emission.Outcome ??= new AggregationOutcome(_query.Plan, [], keys, default);
        outcome.Over(keys);
        while (from < to)
        {
            PartSlate slate = emission.Slate ??= Begun();
            int count = Math.Min(to - from, _batchRows - slate.Rows);
            Scratch.Grow(ref emission.Groups, count);
            for (int i = 0; i < count; i++)
            {
                emission.Groups[i] = from + i;
            }

            slate.Append(emission.Columns, outcome, emission.Groups.AsSpan(0, count));
            from += count;
            if (slate.Rows == _batchRows)
            {
                Publish(emission);
            }
        }
    }

    /// <summary>The applier's batch, if it holds a value, built and handed on.</summary>
    private void Publish(Emission emission)
    {
        if (emission.Slate is not { Rows: > 0 } slate)
        {
            return;
        }

        emission.Slate = null;
        slate.Seal();

        // Counted until the reader gives it back: a reader slower than the appliers let the batches pile up in the
        // channel, uncounted, the whole result once the core's parts came back from the scratch one at a time.
        long bytes = slate.Arena.ByteSize(slate.Root);
        if (Volatile.Read(ref _waiting) + bytes > Volatile.Read(ref _reserved))
        {
            Reserve(bytes);
        }

        slate.Held = bytes;
        long waiting = Interlocked.Add(ref _waiting, bytes);
        if (waiting > Volatile.Read(ref _peak))
        {
            Peak(waiting);
        }

        if (!_emitted.Writer.TryWrite(slate))
        {
            Give(slate);
        }
    }

    /// <summary>A batch of the pool, or a new one, emptied.</summary>
    private PartSlate Begun()
    {
        PartSlate? slate;
        lock (_gate)
        {
            _slates.TryPop(out slate);
        }

        if (slate is null)
        {
            VortexSessionOptions options = _query.Session.Options;
            MemoryAccount account = QueryMemory.AccountOf(_memory);
            slate = new PartSlate((StructStore)ColumnStores.Create(_dtype, account, options.Extensions), new CanonicalArena(64, account));
        }

        slate.Begin();
        return slate;
    }

    /// <summary>What an applier writes with: its own columns, the batch it fills, and the groups of a copy.</summary>
    private sealed class Emission(ResultColumn[] columns)
    {
        internal ResultColumn[] Columns { get; } = columns;

        internal PartSlate? Slate;

        internal ScratchBlock<int> Groups;

        /// <summary>The outcome its copies read keys through, pointed at each sub-table's (<see cref="AggregationOutcome.Over"/>).</summary>
        internal AggregationOutcome? Outcome;
    }
}
