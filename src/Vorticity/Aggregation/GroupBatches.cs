using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Compute;
using Vorticity.Expressions;
using Vorticity.Layouts;
using Vorticity.Paging;
using Vorticity.Scanning;
using Vorticity.Types;
using Vorticity.Writing;

namespace Vorticity.Aggregating;

/// <summary>
/// A grouped query as the result it delivers: the plan it runs, and the columns of its result, one
/// per element of its <c>select</c>. Every reading of the result, values, records or batches, is a
/// stream of <see cref="GroupBatches"/>.
/// </summary>
internal sealed class AggregationQuery : ResultQuery
{
    private VortexSchema? _schema;

    // The record the result's columns are named and typed by, if any.
    private readonly (VortexSchema Record, Type Type)? _typed;

    internal AggregationQuery(AggregationHost host, AggregationPlan plan, IResultNode[] nodes, ColumnShape[] keys, VortexExpr? rows = null, GroupOperator[]? operators = null)
        : this(host, plan, nodes, keys, null, 0, long.MaxValue, rows, operators ?? [])
    {
    }

    private AggregationQuery(
        AggregationHost host, AggregationPlan plan, IResultNode[] nodes, ColumnShape[] keys, (VortexSchema Record, Type Type)? typed, long skip, long take, VortexExpr? rows,
        GroupOperator[] operators, bool exports = false)
    {
        Host = host;
        Plan = plan;
        Nodes = nodes;
        Keys = keys;
        _typed = typed;
        Exports = exports;
        Columns = NewColumns();
        Skip = skip;
        Take = take;
        RowFilter = rows;
        Operators = operators;
        ChosenReader = GroupSelection.ChosenReader(operators);
    }

    /// <summary>The conjuncts of the filters on groups that name only the key: they filter the rows.</summary>
    internal VortexExpr? RowFilter { get; }

    /// <summary>The question the query asks: an aggregate of its scan's rows by its keys, then its operators on its groups.</summary>
    internal LogicalQuery? Logical => Host.Spec().Query?.Aggregating(Plan, Operators);

    /// <summary>
    /// Whether the query gives its groups' states rather than their answers: a part's (<see cref="Partial"/>), whose columns
    /// are those of rows of states (<see cref="AggregationPartials.Columns"/>), and which the file statistics settle nothing of.
    /// </summary>
    internal bool Exports { get; }

    /// <summary>
    /// The same query giving its groups' states, a part's: no operator on its groups nor window, which the merge applies,
    /// its columns those of rows of states.
    /// </summary>
    /// <exception cref="NotSupportedException">A state does not answer one of its aggregates whole.</exception>
    internal AggregationQuery Partial()
    {
        AggregationPartials.Check(Plan);
        return new AggregationQuery(Host, Plan, Nodes, Keys, null, 0, long.MaxValue, RowFilter, [], exports: true);
    }

    /// <summary>
    /// The same query giving its groups' states over <paramref name="host"/>, a range an estimate draws, through a plan of its
    /// own: the ranges an estimate reads at once each run theirs, and a plan keeps what its last run did.
    /// </summary>
    internal AggregationQuery Ranged(AggregationHost host)
    {
        SymNode[] results = Array.ConvertAll(Nodes, static node => (SymNode)node);
        AggregationPlan plan = new AggregationPlan(results, Keys);
        if (plan.Aggregates.Length != Plan.Aggregates.Length)
        {
            throw new InvalidOperationException("A query whose operators read aggregates of their own runs no range of an estimate.");
        }

        return new AggregationQuery(host, plan, Nodes, Keys, null, 0, long.MaxValue, RowFilter, [], exports: true);
    }

    /// <summary>The same query over <paramref name="host"/>, a merge of its parts' partials, which applied its filter on the rows.</summary>
    internal AggregationQuery Merged(PartialsHost host) => new AggregationQuery(host, Plan, Nodes, Keys, _typed, Skip, Take, null, Operators);

    /// <summary>The same query, asked of <paramref name="host"/>.</summary>
    internal AggregationQuery Over(AggregationHost host) => new AggregationQuery(host, Plan, Nodes, Keys, _typed, Skip, Take, RowFilter, Operators);

    /// <summary>
    /// The rest of the query's result once a stream delivered its first groups: the same plan and columns over
    /// <paramref name="host"/>, the rows of the groups left, whose spec holds every filter on them.
    /// </summary>
    internal AggregationQuery Rest(AggregationHost host, GroupOperator[] operators, long skip, long take) =>
        new AggregationQuery(host, Plan, Nodes, Keys, _typed, skip, take, null, operators, Exports);

    /// <summary>
    /// The first operator on groups that reads a column of a chosen row, before which those columns
    /// are fetched for the groups left; the number of operators when none does, the columns being
    /// fetched then for the groups delivered.
    /// </summary>
    internal int ChosenReader { get; }

    /// <summary>
    /// The first operator on groups that reads a growth, before which the growths of the groups left are settled; the
    /// number of operators when none does, the growths being settled then for the groups delivered alone.
    /// </summary>
    internal int GrowthReader => GroupSelection.GrowthReader(Operators);

    /// <summary>
    /// The most groups the last run held at once: every group of a blocking one, the open ones and a
    /// batch's closed ones of a streaming one. Kept with the plan, which the query a record's columns
    /// read it through (<c>As</c>) shares.
    /// </summary>
    internal long PeakGroups => Plan.PeakGroups;

    /// <summary>What follows the group by before its <c>Select</c>, in the order written.</summary>
    internal GroupOperator[] Operators { get; }

    internal AggregationHost Host { get; }

    internal AggregationPlan Plan { get; }

    /// <summary>The elements of the selection, in order.</summary>
    internal IResultNode[] Nodes { get; }

    /// <summary>The columns of the group key; none for the aggregates of a whole scan.</summary>
    internal ColumnShape[] Keys { get; }

    internal ResultColumn[] Columns { get; }

    /// <summary>The groups the result passes over before its first, in the order they are delivered.</summary>
    internal long Skip { get; }

    /// <summary>The groups the result delivers at most; <see cref="long.MaxValue"/> for every one.</summary>
    internal long Take { get; }

    /// <summary>Whether a result in parts is gathered before it is delivered (<see cref="PartRows"/>): an order or a window falls on the rows of every part, or the rows their groups chose are read once for all of them.</summary>
    internal bool GathersParts => Array.Exists(Operators, static op => op is GroupOrder or GroupWindow) || PartRows.ReadsLate(this);

    /// <summary>The result's columns, by name and type.</summary>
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

    internal override VortexSession Session => Host.Source.Session;

    internal override ScanCounters Counters => Host.Counters;

    internal override ResultQuery As(VortexSchema record, Type type) => Typed(record, type);

    internal override ResultQuery Limit(long skip, long take)
    {
        (long from, long count) = Within(Skip, Take, skip, take);
        return new AggregationQuery(Host, Plan, Nodes, Keys, _typed, from, count, RowFilter, Operators);
    }

    internal override IVortexRecord? RecordOf(int column) => Columns[column].Record;

    /// <summary>The same query, its result's columns named and typed by the members of a record, in order.</summary>
    internal AggregationQuery Typed(VortexSchema record, Type type)
    {
        if (record.Count != Nodes.Length)
        {
            throw new VortexSchemaException(
                $"{type.Name} has {record.Count} members and the selection {Nodes.Length} elements: a record takes the elements in order, one member each.");
        }

        return new AggregationQuery(Host, Plan, Nodes, Keys, (record, type), Skip, Take, RowFilter, Operators);
    }

    /// <summary>
    /// The result's columns, made anew: each keeps what it reads a batch of groups with, and a worker that
    /// builds the batches of a part builds with a set of its own.
    /// </summary>
    internal ResultColumn[] NewColumns()
    {
        if (Exports)
        {
            return AggregationPartials.Columns(Plan, Keys);
        }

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

    /// <summary>The result's batches: the query runs when the first is asked for.</summary>
    internal override IAsyncEnumerator<RecordBatch> BatchesAsync(CancellationToken cancellationToken) => GroupsAsync(cancellationToken);

    /// <summary>
    /// The result's batches: as the groups close, on a key that streams, or one its zones prove final
    /// as the read goes when they nearly sort; once the pass has run, on any other.
    /// </summary>
    internal IAsyncEnumerator<RecordBatch> GroupsAsync(CancellationToken cancellationToken) =>
        Plan.HoldsGroups ? new GroupBatches(this, cancellationToken)
        : States is { } states ? new StatesOrStreams(this, states, cancellationToken)
        : StreamedAsync(cancellationToken);

    /// <summary>The groups of a pass that takes no states: as they close on a key that streams, once the pass has run otherwise.</summary>
    internal IAsyncEnumerator<RecordBatch> StreamedAsync(CancellationToken cancellationToken) =>
        StreamingGroupBatches.Streaming(this) >= 0 ? new StreamingGroupBatches(this, cancellationToken)
        : ZoneFinality.Candidate(this) ? new ZoneDecidedGroups(this, cancellationToken)
        : new GroupBatches(this, cancellationToken);

    /// <summary>
    /// What the pass would take as states in place of rows (<see cref="StateRequest"/>), when its source
    /// keeps states of some of its rows; null otherwise. States come with their objects rather than in the
    /// order a key streams in, so a pass that takes them delivers its groups once it has run.
    /// </summary>
    private StateRequest? States =>
        Host.Source.States is not null && Host.Spec().Options.UseSynopses
            ? StateRequest.Of(Plan, new AggregateSlot?[Plan.Aggregates.Length], top: null)
            : null;

    internal override GroupMetrics? Grouping => Plan.Grouped ? Plan.Metrics() : null;

    internal override async ValueTask<ScanPlan> ExplainAsync(bool analyze, CancellationToken cancellationToken)
    {
        ScanPlan scan = await Host.ExplainAsync(Plan, analyze, cancellationToken, RowFilter, Operators).ConfigureAwait(false);
        return Plan.Grouped ? scan with { Grouping = GroupPlans.Of(this) } : scan;
    }

    /// <summary>Each element's column of its own type, named <c>Item1</c> and on as a tuple's elements are.</summary>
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
/// The batches of a grouped result that waits for the end of the pass: its groups, a table's or a packet's of them at a time,
/// their order's when it has one, cut by its window.
/// </summary>
/// <remarks>The batch a reader holds goes back to the lane that built it as the reader comes for the next one.</remarks>
internal sealed class GroupBatches : ResultBatches
{
    /// <summary>The rows of a batch, when the scan sets none.</summary>
    internal const int Rows = 65_536;

    private readonly AggregationQuery _query;
    private readonly CancellationToken _cancellationToken;
    private readonly int _batchRows;

    // The rows of the result's stream before these groups, those of the groups a stream gave first.
    private readonly long _before;

    private WorkOwner? _owner;
    private ResultParts? _parts;
    private RecordBatch? _current;
    private bool _done;

    // The batch the reader holds, and the one cut out of it by the window; the rows met so far, before the window.
    private PartSlate? _given;
    private CanonicalArena? _cut;
    private long _position;
    private long _skip;
    private long _take;

    // The rows of every part in the order they are asked for in, when the query orders them or cuts them midway.
    private PartRows? _rows;
    private IAsyncEnumerator<RecordBatch>? _sorted;

    internal GroupBatches(AggregationQuery query, CancellationToken cancellationToken, long before = 0)
    {
        _before = before;
        _query = query;
        _cancellationToken = cancellationToken;
        int asked = query.Host.Spec().Options.BatchRows;
        _batchRows = asked > 0 ? asked : Rows;
        (_skip, _take) = (query.Skip, query.Take);
    }

    internal override Work? Work => _done ? null : _owner?.Work;

    internal override RecordBatch Built => _current!;

    internal override ValueTask<bool> BuildAsync() =>
        _done ? new ValueTask<bool>(false)
        : _parts is null ? StartAsync()
        : _sorted is not null ? NextSortedAsync()
        : NextPartAsync();

    public override ValueTask DisposeAsync()
    {
        ReaderIsDone();
        return EndAsync();
    }

    /// <summary>Runs the pass, then gives the first batch.</summary>
    [AsyncMethodBuilder(typeof(Vorticity.Execution.KeptAsyncMethodBuilder<>))]
    private async ValueTask<bool> StartAsync()
    {
        long started = Stopwatch.GetTimestamp();
        PartBuilder builder = new PartBuilder(_query, _batchRows);
        _owner = new WorkOwner(QueryMemoryBudget.Start(_query.Session));
        _parts = await _query.Host.RunAsync(_query, builder, _owner.Work, _cancellationToken).ConfigureAwait(false);
        bool first;
        if (!_parts.IsWhole && builder.Rows() is { } rows)
        {
            _rows = rows;
            (_skip, _take) = (0, long.MaxValue);
            _sorted = await rows.RowsAsync(new PartsRead(_parts, _cancellationToken), _owner.Work, _cancellationToken).ConfigureAwait(false);
            _query.Plan.LastSortedGroups = rows.Orders ? rows.Sorted : 0;
            first = await NextSortedAsync().ConfigureAwait(false);
        }
        else
        {
            if (_parts.IsWhole)
            {
                (_skip, _take) = (0, long.MaxValue);
            }

            first = await NextPartAsync().ConfigureAwait(false);
        }

        _query.Plan.LastFirstBatchTicks = Stopwatch.GetTimestamp() - started;
        return first;
    }

    /// <summary>The next batch of the rows in order, past the operators and the window.</summary>
    [AsyncMethodBuilder(typeof(Vorticity.Execution.KeptAsyncMethodBuilder<>))]
    private async ValueTask<bool> NextSortedAsync()
    {
        _current?.Dispose();
        if (!await _sorted!.MoveNextAsync().ConfigureAwait(false))
        {
            await EndAsync().ConfigureAwait(false);
            return false;
        }

        _cancellationToken.ThrowIfCancellationRequested();
        RecordBatch batch = _sorted.Current;
        if (_current is null)
        {
            _current = batch.Rebased(_before + _position);
        }
        else
        {
            _current.RebindRebased(batch, _before + _position);
        }

        _position += batch.RowCount;
        return true;
    }

    /// <summary>The next batch of the parts, cut by the window; none past its end, which stops the lanes that build ahead.</summary>
    [AsyncMethodBuilder(typeof(Vorticity.Execution.KeptAsyncMethodBuilder<>))]
    private async ValueTask<bool> NextPartAsync()
    {
        while (_take == long.MaxValue || _position < _skip + _take)
        {
            GiveBack();
            if (await _parts!.NextAsync(_cancellationToken).ConfigureAwait(false) is not { } slate)
            {
                break;
            }

            _given = slate;
            if (Cut(slate))
            {
                _cancellationToken.ThrowIfCancellationRequested();
                return true;
            }
        }

        await EndAsync().ConfigureAwait(false);
        return false;
    }

    /// <summary>The rows of <paramref name="slate"/> within the window, as the current batch; false when it has none.</summary>
    private bool Cut(PartSlate slate)
    {
        long first = _position;
        _position += slate.Rows;
        int from = (int)Math.Clamp(_skip - first, 0, slate.Rows);
        int until = _take == long.MaxValue ? slate.Rows : (int)Math.Clamp(_skip + _take - first, from, slate.Rows);
        if (from == until)
        {
            return false;
        }

        long start = _before + first + from - _skip;
        if (from == 0 && until == slate.Rows)
        {
            _current = RecordBatch.Over(slate.Arena, slate.Root, start, _current);
            return true;
        }

        // A view of the rows left, over the same values.
        CanonicalArena cut = _cut ??= new CanonicalArena(64, _owner!.Work.Own.Account);
        cut.ResetKeepingBlocks();
        int root = CanonicalSlice.SliceAcross(slate.Arena, cut, slate.Root, from, until - from);
        _current = RecordBatch.Over(cut, root, start, _current);
        return true;
    }

    /// <summary>The batch the reader came back from goes back to its lane.</summary>
    private void GiveBack()
    {
        _current?.Dispose();
        if (_given is { } given)
        {
            _given = null;
            given.Give();
        }
    }

    /// <summary>Ends the query, however far it was read: its lanes, then all it held.</summary>
    private async ValueTask EndAsync()
    {
        if (_done)
        {
            return;
        }

        _done = true;
        GiveBack();
        _cut?.Reset();
        _sorted = null;
        if (_rows is not null)
        {
            await _rows.DisposeAsync().ConfigureAwait(false);
            _rows = null;
        }

        if (_parts is { } parts)
        {
            await parts.StopAsync().ConfigureAwait(false);
        }

        if (_owner is not null)
        {
            _query.Plan.Ended(_owner.Work);
            _owner.Dispose();
        }
    }

    /// <summary>
    /// The nodes a batch of <paramref name="columns"/> columns takes in its arena: its root, and for each column its values and
    /// its validity, a text's node over both.
    /// </summary>
    internal static int ResultNodes(int columns) => Math.Max(4, 1 + (2 * columns));

    /// <summary>The batches of the parts one after the other, for the operators past each part's own to read.</summary>
    private sealed class PartsRead(ResultParts parts, CancellationToken cancellationToken) : IAsyncEnumerator<RecordBatch>
    {
        private PartSlate? _slate;
        private RecordBatch? _current;
        private long _read;

        public RecordBatch Current => _current!;

        public async ValueTask<bool> MoveNextAsync()
        {
            GiveBack();
            if (await parts.NextAsync(cancellationToken).ConfigureAwait(false) is not { } slate)
            {
                return false;
            }

            _slate = slate;
            _current = RecordBatch.Over(slate.Arena, slate.Root, _read, _current);
            _read += slate.Rows;
            return true;
        }

        public ValueTask DisposeAsync()
        {
            GiveBack();

            // Read to the end, or no further: the lanes that build ahead stop.
            return parts.StopAsync();
        }

        private void GiveBack()
        {
            _current?.Dispose();
            if (_slate is { } slate)
            {
                _slate = null;
                slate.Give();
            }
        }
    }
}
