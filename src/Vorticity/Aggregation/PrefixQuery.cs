using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Compute;
using Vorticity.Execution;
using Vorticity.Expressions;
using Vorticity.Indexes;
using Vorticity.Layouts;
using Vorticity.Paging;
using Vorticity.Scanning;
using Vorticity.Types;
using Vorticity.Writing;

namespace Vorticity.Aggregating;

/// <summary>What a prefix group's aggregate counts: the rows or a measure's sum, over the rows through the prefix or those that end at it.</summary>
/// <param name="Measure">The measure summed, -1 for a count of rows.</param>
/// <param name="Ending">Whether it reads the rows whose lists end at the prefix.</param>
/// <param name="Unsigned">Whether it is the sum of an unsigned column, delivered as an unsigned long, as a group by sums one.</param>
internal readonly record struct PrefixAggregate(int Measure, bool Ending, bool Unsigned = false);

/// <summary>The order of a prefix scan's groups: by an aggregate, ties broken by the prefixes from the root, the shorter first.</summary>
/// <param name="Aggregate">The aggregate the groups are in the order of.</param>
/// <param name="Descending">Whether the largest come first.</param>
internal sealed record PrefixOrder(IResultNode Aggregate, bool Descending);

/// <summary>
/// The groups of <c>GroupByPrefixes</c>: every prefix of the rows' lists a group, read from the rows. The scan is cut into
/// parts at its chunks or objects, the parts folded side by side on the session's lanes into tables of prefixes, a table a
/// lane, the tables merged, the groups kept by the filter on groups, then delivered a batch of 64 Ki groups at a time: the
/// key's lists, then each aggregate.
/// </summary>
/// <remarks>
/// A table the memory has no room for is laid out in pages and begun anew (<see cref="PrefixLane"/>). The prefixes then come
/// back a piece at a time (<see cref="PrefixPieces"/>), each piece filtered and delivered as the one table is; an order sorts
/// the groups of every piece (<see cref="ExternalSort"/>).
/// Every aggregate is exact: counts of rows, and sums of integer columns in 128 bits, delivered in 64 and checked. A key of
/// one to three lists of text, binary or numbers, walked together: a row's lists of one length.
/// </remarks>
internal sealed class PrefixQuery : ResultQuery
{
    /// <summary>The most parts the rows are folded in, as a batch aggregator's: fixed, whatever the degree.</summary>
    private const int FoldParts = 64;

    /// <summary>The groups a result's batch holds at most.</summary>
    private const int BatchGroups = 1 << 16;

    /// <summary>The share of the nodes a window reaches at most, one in this many, for a heap of it to order them: past it, a sort of them all.</summary>
    private const int HeapShare = 8;

    /// <summary>The lists a key holds at most.</summary>
    internal const int MostLists = 3;

    private readonly AggregationHost _host;
    private readonly ColumnShape[] _lists;
    private readonly ListEnd _end;
    private readonly ColumnShape[] _measures;
    private readonly IResultNode[] _nodes;
    private readonly PrefixAggregate[] _elements;
    private readonly VortexExpr? _filter;
    private readonly ResultFieldExpr[] _filterFields;
    private readonly PrefixAggregate[] _filterAggregates;
    private readonly PrefixOrder? _order;
    private readonly PrefixAggregate _orderAggregate;
    private readonly VortexSchema _schema;
    private readonly long _skip;
    private readonly long _take;

    internal PrefixQuery(
        AggregationHost host, ColumnShape[] lists, ListEnd end, IResultNode[] nodes, VortexExpr? filter, ResultFieldExpr[] filterFields, PrefixOrder? order,
        long skip, long take)
        : this(host, lists, end, nodes, filter, filterFields, order, null, skip, take)
    {
    }

    private PrefixQuery(
        AggregationHost host, ColumnShape[] lists, ListEnd end, IResultNode[] nodes, VortexExpr? filter, ResultFieldExpr[] filterFields, PrefixOrder? order,
        VortexSchema? schema, long skip, long take)
    {
        _host = host;
        _lists = lists;
        _end = end;
        _nodes = nodes;
        _filter = filter;
        _filterFields = filterFields;
        _order = order;
        _skip = skip;
        _take = take;

        // The measures every sum reads, once each, in the order they are met.
        List<ColumnShape> measures = [];
        _elements = new PrefixAggregate[nodes.Length];
        for (int i = 0; i < nodes.Length; i++)
        {
            _elements[i] = nodes[i] is IKeyNode ? default : AggregateOf(nodes[i], measures);
        }

        _filterAggregates = new PrefixAggregate[filterFields.Length];
        for (int i = 0; i < filterFields.Length; i++)
        {
            _filterAggregates[i] = AggregateOf(filterFields[i].Result ?? throw NotAggregate(filterFields[i].Path), measures);
        }

        _orderAggregate = order is null ? default : AggregateOf(order.Aggregate, measures);
        _measures = [.. measures];
        _schema = schema ?? Natural();
    }

    internal override VortexSchema Schema => _schema;

    internal override VortexSession Session => _host.Source.Session;

    internal override ScanCounters Counters => _host.Counters;

    internal override ValueTask<ScanPlan> ExplainAsync(bool analyze, CancellationToken cancellationToken) =>
        _host.Source.PlanAsync(Spec(), analyze, cancellationToken);

    internal override ResultQuery As(VortexSchema record, Type type)
    {
        if (record.Count != _nodes.Length)
        {
            throw new VortexSchemaException(
                $"{type.Name} has {record.Count} members and the selection {_nodes.Length} elements: a record takes the elements in order, one member each.");
        }

        for (int i = 0; i < _nodes.Length; i++)
        {
            VortexType natural = _schema[i].Type.NonNullable;
            VortexType member = record[i].Type.NonNullable;
            bool takes = natural.Kind == VortexTypeKind.List
                ? member.Kind == VortexTypeKind.List && member.ElementType!.NonNullable.Equals(natural.ElementType!.NonNullable)
                : member.Equals(natural);
            if (!takes)
            {
                throw new VortexSchemaException(
                    $"Element {i + 1} of the selection, {_nodes[i]}, is a column of {natural}, which member '{record[i].Name}' of {type.Name}, a column of {record[i].Type}, does not take.");
            }
        }

        return new PrefixQuery(_host, _lists, _end, _nodes, _filter, _filterFields, _order, record, _skip, _take);
    }

    internal override ResultQuery Limit(long skip, long take)
    {
        (long from, long count) = Within(_skip, _take, skip, take);
        return new PrefixQuery(_host, _lists, _end, _nodes, _filter, _filterFields, _order, _schema, from, count);
    }

    internal override IAsyncEnumerator<RecordBatch> BatchesAsync(CancellationToken cancellationToken) => new PrefixBatches(this, cancellationToken);

    /// <summary>The scan's spec, reading the key's lists and the measures, nothing else.</summary>
    private ScanSpec Spec()
    {
        FieldMaskBuilder mask = new FieldMaskBuilder();
        foreach (ColumnShape list in _lists)
        {
            mask.Include(list.Column.FieldPath);
        }

        foreach (ColumnShape measure in _measures)
        {
            mask.Include(measure.Column.FieldPath);
        }

        ScanSpec spec = _host.Spec();
        return spec with
        {
            Projection = mask.Build(),
            KeepEncodings = false,
            PositionsUnread = true,
            OrderPath = null,
            Descending = false,
            Options = spec.Options with { Compact = false },
        };
    }

    /// <summary>The aggregate <paramref name="node"/> stands for, its measure added to <paramref name="measures"/> when new.</summary>
    private static PrefixAggregate AggregateOf(IResultNode node, List<ColumnShape> measures)
    {
        if (node is not IAggregateNode aggregate)
        {
            throw NotAggregate(node.ToString() ?? "a result");
        }

        bool ending = ReferenceEquals(aggregate.Filter, RowFilter.Ending);
        if (aggregate.Filter is not null && !ending)
        {
            throw new NotSupportedException(
                $"'{node}' reads a filtered group: a prefix group's aggregates read every row through the prefix, or those that end at it (g.Ending).");
        }

        if (aggregate.Kind == AggregateKind.Count && aggregate.Input is null)
        {
            return new PrefixAggregate(-1, ending);
        }

        if (aggregate.Kind == AggregateKind.Sum && aggregate.Input is { Kind: StorageKind.Primitive } input && input.PType.IsInteger()
            && (node is AggregateNode<long> || (node is AggregateNode<ulong> && input.PType.IsUnsignedInteger())))
        {
            int at = measures.FindIndex(m => m.Is(input));
            if (at < 0)
            {
                at = measures.Count;
                measures.Add(input);
            }

            return new PrefixAggregate(at, ending, Unsigned: node is AggregateNode<ulong>);
        }

        throw new NotSupportedException(
            $"'{node}' is not an aggregate a prefix group answers: it counts its rows and sums integer columns, a signed one's as a long and an unsigned one's as an unsigned long, over the rows through the prefix or those that end at it.");
    }

    private static InvalidOperationException NotAggregate(string what) =>
        new InvalidOperationException($"'{what}' is neither the group's key nor an aggregate of it.");

    /// <summary>
    /// The result's columns as a tuple's elements are named: each list of the key of its column's type, each aggregate a long,
    /// the sum of an unsigned column an unsigned long.
    /// </summary>
    private VortexSchema Natural()
    {
        VortexField[] fields = new VortexField[_nodes.Length];
        for (int i = 0; i < _nodes.Length; i++)
        {
            fields[i] = _nodes[i] is IKeyNode key
                ? new VortexField(TupleNames.Item(i), _lists[key.Component].Type.NonNullable)
                : new VortexField(TupleNames.Item(i), _elements[i].Unsigned ? VortexType.UInt64 : VortexType.Int64);
        }

        return VortexSchema.Create(fields);
    }

    /// <summary>
    /// The value of <paramref name="aggregate"/> for <paramref name="node"/> of <paramref name="table"/>: the bits of an unsigned
    /// long for the sum of an unsigned column, which its column holds as they are.
    /// </summary>
    private static long Value(PrefixTable table, int node, PrefixAggregate aggregate)
    {
        if (aggregate.Measure < 0)
        {
            return aggregate.Ending ? table.EndingRows(node) : table.Rows(node);
        }

        Int128 sum = aggregate.Ending ? table.EndingSums(node)[aggregate.Measure] : table.Sums(node)[aggregate.Measure];
        if (aggregate.Unsigned)
        {
            return sum >= 0 && sum <= ulong.MaxValue
                ? unchecked((long)(ulong)sum)
                : throw new OverflowException($"A prefix group's sum of {sum} passes an unsigned 64-bit integer.");
        }

        return sum >= long.MinValue && sum <= long.MaxValue
            ? (long)sum
            : throw new OverflowException($"A prefix group's sum of {sum} passes a 64-bit integer.");
    }

    /// <summary>
    /// The batches of the groups: the rows folded when the first is asked for, then the groups built as they are asked for.
    /// </summary>
    private sealed class PrefixBatches(PrefixQuery query, CancellationToken cancellationToken) : ResultBatches
    {
        private WorkOwner? _owner;
        private PrefixRuns? _runs;
        private PrefixLane? _whole;
        private PrefixPieces? _pieces;
        private IAsyncEnumerator<RecordBatch>? _rows;
        private bool _done;

        internal override Work? Work => _done ? null : _owner?.Work;

        internal override RecordBatch Built => _rows!.Current;

        internal override async ValueTask<bool> BuildAsync()
        {
            if (_done)
            {
                return false;
            }

            if (_rows is null)
            {
                await RunAsync().ConfigureAwait(false);
            }

            if (await _rows!.MoveNextAsync().ConfigureAwait(false))
            {
                return true;
            }

            await StopAsync().ConfigureAwait(false);
            return false;
        }

        private async ValueTask RunAsync()
        {
            AggregationHost host = query._host;
            Work work = (_owner = new WorkOwner(QueryMemoryBudget.Start(host.Source.Session))).Work;
            PrefixRuns runs = _runs = new PrefixRuns(work, query._measures.Length, query._lists.Length);
            host.Begin();
            try
            {
                _whole = await query.FoldAsync(runs, cancellationToken).ConfigureAwait(false);
                query.LastRuns = runs.Written;
            }
            finally
            {
                host.End();
            }

            PrefixPieces pieces = _pieces = _whole is { } whole ? new PrefixPieces(whole) : new PrefixPieces(runs);
            _rows = (query._order is not null && !pieces.IsWhole
                ? query.SortedAsync(pieces, work, cancellationToken)
                : query.RowsAsync(pieces, work, sorts: false, cancellationToken)).GetAsyncEnumerator(cancellationToken);
        }

        public override ValueTask DisposeAsync()
        {
            ReaderIsDone();
            return StopAsync();
        }

        private async ValueTask StopAsync()
        {
            _done = true;
            if (_rows is not null)
            {
                await _rows.DisposeAsync().ConfigureAwait(false);
                _rows = null;
            }

            _pieces?.Dispose();
            _whole?.Dispose();
            _runs?.Dispose();
            _owner?.Dispose();
        }
    }

    /// <summary>The columns a batch of groups is built in, and the batch over them: one at a time, its reader's until the next.</summary>
    private sealed class BatchStore(VortexSchema schema, Room room, VortexSessionOptions options) : IDisposable
    {
        private readonly CanonicalArena _arena = new CanonicalArena(GroupBatches.ResultNodes(schema.Count), room.Account);
        private RecordBatch? _batch;

        /// <summary>The rows of a batch at most: fewer once the memory had no room for as many.</summary>
        private int _most = BatchGroups;

        /// <summary>The columns.</summary>
        internal StructStore Columns { get; } = (StructStore)ColumnStores.Create(VortexTypes.ToDType(schema, new DTypeArena()), room.Account, options.Extensions);

        /// <summary>The batch before is its reader's no more.</summary>
        internal void GiveBack() => _batch?.Dispose();

        /// <summary>
        /// A batch of the first <paramref name="rows"/> rows <paramref name="build"/> writes, as many as it says it wrote, of
        /// the first of the result being at <paramref name="start"/>: built again, once the lane has waited for the room, when it
        /// is refused some.
        /// </summary>
        internal async ValueTask<RecordBatch> BuildAsync(int rows, long start, Func<int, int> build, CancellationToken cancellationToken)
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int asked = Math.Min(rows, _most);
                if (!await room.FitAsync(cancellationToken).ConfigureAwait(false))
                {
                    _most = asked == 1 ? throw room.TooMuch() : asked / 2;
                    room.Smaller();
                    continue;
                }

                try
                {
                    Columns.Truncate(0);
                    int built = build(asked);
                    _arena.ResetKeepingBlocks();
                    _batch = RecordBatch.Over(_arena, Columns.Build(_arena, built), start, _batch);
                    room.Settle();
                    return _batch;
                }
                catch (VortexMemoryException) when (room.IsRefused)
                {
                    Columns.Release();
                    _arena.Reset();
                }
            }
        }

        /// <summary>Lets the batch and its columns go.</summary>
        public void Dispose()
        {
            _batch?.Dispose();
            Columns.Release();
            _arena.Reset();
        }
    }

    /// <summary>
    /// The groups of <paramref name="pieces"/> the filter keeps, in the order asked and its window when one table holds them;
    /// or, when <paramref name="sorts"/>, those of each piece that can be among the first of the order, with what they sort by
    /// (<see cref="SortedAsync"/>).
    /// </summary>
    private async IAsyncEnumerable<RecordBatch> RowsAsync(
        PrefixPieces pieces, Work work, bool sorts, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using Room room = work.OpenRoom();
        MemoryAccount account = room.Account;
        using BatchStore store = new BatchStore(sorts ? Sorted() : _schema, room, _host.Source.Session.Options);
        Block<int> kept = default;
        long reach = _order is null || _take > long.MaxValue - _skip ? long.MaxValue : _skip + _take;
        long skip = sorts ? 0 : _skip;
        long take = sorts ? long.MaxValue : _take;
        long given = 0;
        try
        {
            while (take > 0 && await pieces.NextAsync(cancellationToken).ConfigureAwait(false))
            {
                PrefixTable table = pieces.Table;
                (kept, int count) = await room.DoAsync(() => Keep(table, pieces.First, account, cancellationToken), cancellationToken).ConfigureAwait(false);
                if (_order is not null)
                {
                    int among = (int)Math.Min(count, reach);
                    if (!sorts || among < count)
                    {
                        (Block<int> ranked, int all) = (kept, count);
                        _ = await room.DoAsync(
                            () =>
                            {
                                Order(table, ranked.AsSpan(0, all), account, _orderAggregate, _order.Descending, _lists.Length, among, cancellationToken);
                                return true;
                            },
                            cancellationToken).ConfigureAwait(false);
                    }

                    count = among;
                }

                int first = (int)Math.Min(skip, count);
                skip -= first;
                int until = first + (int)Math.Min(take, count - first);
                take -= take == long.MaxValue ? 0 : until - first;
                while (first < until)
                {
                    // The paths of a batch weigh what they are long, however few rows that is.
                    int from = first;
                    Block<int> nodes = kept;
                    RecordBatch batch = await store.BuildAsync(
                        until - first, given, rows => Build(table, store.Columns, nodes.AsSpan(from, rows), work.BatchBytes, sorts), cancellationToken).ConfigureAwait(false);
                    first += batch.RowCount;
                    given += batch.RowCount;
                    yield return batch;
                    store.GiveBack();
                }

                Blocks.Return(account, kept);
                kept = default;
            }
        }
        finally
        {
            Blocks.Return(account, kept);
        }
    }

    /// <summary>The result's columns, then what an order sorts by past one table: the aggregate, the prefix's depth, and its hash.</summary>
    private VortexSchema Sorted()
    {
        int columns = _schema.Count;
        VortexField[] fields = new VortexField[columns + 3];
        for (int c = 0; c < columns; c++)
        {
            fields[c] = _schema[c];
        }

        fields[columns] = new VortexField("$order", _orderAggregate.Unsigned ? VortexType.UInt64 : VortexType.Int64);
        fields[columns + 1] = new VortexField("$depth", VortexType.Int64);
        fields[columns + 2] = new VortexField("$hash", VortexType.UInt64);
        return VortexSchema.Create(fields);
    }

    /// <summary>
    /// The groups of <paramref name="pieces"/>, those of each that can be among the first, sorted by the order over all of
    /// them, and the window: what one table orders alone.
    /// </summary>
    private async IAsyncEnumerable<RecordBatch> SortedAsync(PrefixPieces pieces, Work work, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        VortexSchema schema = Sorted();
        int columns = _schema.Count;
        SortKey[] keys = new SortKey[schema.Count - columns];
        for (int k = 0; k < keys.Length; k++)
        {
            VortexField field = schema[columns + k];
            keys[k] = new SortKey(new ColumnFieldExpr(field.Name), field.Type, Descending: k == 0 && _order!.Descending);
        }

        int[] delivered = new int[columns];
        for (int c = 0; c < columns; c++)
        {
            delivered[c] = c;
        }

        ExternalSort sort = new ExternalSort(_host.Source.Session, schema, keys, delivered, work, GroupBatches.Rows);
        await using (sort.ConfigureAwait(false))
        {
            await foreach (RecordBatch batch in RowsAsync(pieces, work, sorts: true, cancellationToken).ConfigureAwait(false))
            {
                await sort.AddAsync(batch, cancellationToken).ConfigureAwait(false);
            }

            pieces.Dispose();
            IAsyncEnumerator<RecordBatch> sorted = sort.SortedAsync(cancellationToken);
            await using (sorted.ConfigureAwait(false))
            {
                SteppedRows windowed = new SteppedRows(sorted, [new GroupWindow(_skip, _take)], hidden: 0, delivered: null, work, cancellationToken);
                await using (windowed.ConfigureAwait(false))
                {
                    while (await windowed.MoveNextAsync().ConfigureAwait(false))
                    {
                        yield return windowed.Current;
                    }
                }
            }
        }
    }

    /// <summary>The runs the last run laid out in pages, for want of memory.</summary>
    internal int LastRuns { get; private set; }

    /// <summary>The objects the last run answered by their trees of paths, with no row read.</summary>
    internal int LastTrees { get; private set; }

    /// <summary>
    /// The source's trees of paths that answer the question, when the key's lists and the measures are top-level columns and
    /// the scan reads its rows whole; null when none answers.
    /// </summary>
    private async ValueTask<PathAnswer?> TreesAsync(ScanSpec spec, CancellationToken cancellationToken)
    {
        if (_host.Source.Paths is not { } paths || spec.Rows is not null || spec.Take is not null || !spec.Options.UseSynopses)
        {
            return null;
        }

        int[] lists = new int[_lists.Length];
        for (int i = 0; i < lists.Length; i++)
        {
            if (_lists[i].Column.FieldPath is not [int field])
            {
                return null;
            }

            lists[i] = field;
        }

        int[] measures = new int[_measures.Length];
        for (int i = 0; i < measures.Length; i++)
        {
            if (_measures[i].Column.FieldPath is not [int field])
            {
                return null;
            }

            measures[i] = field;
        }

        return await paths.AnswerPathsAsync(spec, new PathQuestion(lists, _end, measures), _host.Counters, cancellationToken).ConfigureAwait(false);
    }


    /// <summary>The rows of <paramref name="parts"/> the trees did not answer, in order, a part cut around each object they answered.</summary>
    private static RowRange[] Unanswered(RowRange[] parts, IReadOnlyList<RowRange> answered)
    {
        RowRange[] sorted = [.. answered];
        Array.Sort(sorted, static (a, b) => a.Start.CompareTo(b.Start));
        List<RowRange> left = [];
        foreach (RowRange part in parts)
        {
            long at = part.Start;
            foreach (RowRange taken in sorted)
            {
                if (taken.End <= at || taken.Start >= part.End)
                {
                    continue;
                }

                if (taken.Start > at)
                {
                    left.Add(new RowRange(at, taken.Start));
                }

                at = Math.Max(at, taken.End);
            }

            if (at < part.End)
            {
                left.Add(new RowRange(at, part.End));
            }
        }

        return [.. left];
    }

    private int Degree(ScanSpec spec) =>
        _host.Source.Session.DegreeOf(spec.Options.DegreeOfParallelism);

    /// <summary>
    /// The lane whose table holds every prefix: the parts folded side by side on the session's lanes, a table a lane, the tables
    /// merged, and the trees of paths of the objects they answer folded in, those objects' rows left unread. Null when the
    /// memory does not hold it: every prefix is then in <paramref name="runs"/>.
    /// </summary>
    private async ValueTask<PrefixLane?> FoldAsync(PrefixRuns runs, CancellationToken cancellationToken)
    {
        Work work = runs.Work;
        ScanSpec spec = Spec().Under(work);
        VortexSession session = _host.Source.Session;
        int degree = Degree(spec);
        PathAnswer? trees = await TreesAsync(spec, cancellationToken).ConfigureAwait(false);
        LastTrees = trees?.Rows.Count ?? 0;
        RowRange[] ranges = degree > 1 && spec.Take is null
            ? await AggregationPartials.RowPartsAsync(_host.Source, spec, FoldParts, cancellationToken).ConfigureAwait(false)
            : [];
        bool cut = false;
        if (trees is { Rows.Count: > 0 })
        {
            // The rows a tree answers are read by no part: a source read whole is cut like one read in parts, up to its last row.
            RowRange whole = new RowRange(0, _host.Source.Statistics?.RowBound is long bound and >= 0 ? bound : long.MaxValue);
            ranges = Unanswered(ranges.Length > 0 ? ranges : [whole], trees.Rows);
            cut = true;
        }

        Stack<PrefixLane> free = new Stack<PrefixLane>();
        List<PrefixLane> made = [];
        PrefixLane? kept = null;
        try
        {
            if (ranges.Length <= 1)
            {
                PrefixLane alone = new PrefixLane(runs);
                made.Add(alone);
                if (!cut || ranges.Length == 1)
                {
                    await FoldPartAsync(alone, cut ? spec with { Rows = ranges[0] } : spec, cancellationToken).ConfigureAwait(false);
                }
            }
            else
            {
                // As many lanes as the memory has room for.
                int lanes = work.Lanes(Math.Min(degree, ranges.Length), AggregationEngine.LanePages);
                ScanSpec lane = spec with { Options = spec.Options with { DegreeOfParallelism = 1 } };
                await Lanes.ForAsync(
                    session.Lanes,
                    ranges.Length,
                    lanes,
                    async (i, token) =>
                    {
                        PrefixLane? own;
                        lock (free)
                        {
                            if (!free.TryPop(out own))
                            {
                                own = new PrefixLane(runs);
                                made.Add(own);
                            }
                        }

                        try
                        {
                            await FoldPartAsync(own, lane with { Rows = ranges[i] }, token).ConfigureAwait(false);
                        }
                        finally
                        {
                            lock (free)
                            {
                                free.Push(own);
                            }
                        }
                    },
                    cancellationToken).ConfigureAwait(false);
            }

            kept = await MergeAsync(made, trees, runs, cancellationToken).ConfigureAwait(false);
            return kept;
        }
        finally
        {
            foreach (PrefixLane lane in made)
            {
                if (lane != kept)
                {
                    lane.Dispose();
                }
            }
        }
    }

    /// <summary>
    /// The lanes' tables folded into the first, the others' prefixes found in it by their paths, then
    /// <paramref name="trees"/>; or every one laid out in <paramref name="runs"/>, once one was, or when the others hold more
    /// than may be kept in memory while the first grows. The first, when its table holds every prefix, and stays in memory.
    /// </summary>
    private static async ValueTask<PrefixLane?> MergeAsync(List<PrefixLane> made, PathAnswer? trees, PrefixRuns runs, CancellationToken cancellationToken)
    {
        PrefixLane first = made[0];
        long others = 0;
        for (int lane = 1; lane < made.Count; lane++)
        {
            others += made[lane].Space.Present;
        }

        bool joins = runs.Count == 0 && others <= runs.Work.Sure / 2;
        for (int lane = made.Count - 1; lane > 0; lane--)
        {
            if (joins)
            {
                await first.TakeAsync(made[lane], cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await made[lane].Space.EmptyAsync(cancellationToken).ConfigureAwait(false);
            }

            made[lane].Dispose();
            made.RemoveAt(lane);
        }

        if (trees is not null)
        {
            await first.TakeAsync(trees.Trees, cancellationToken).ConfigureAwait(false);
        }

        return await first.StaysAsync(cancellationToken).ConfigureAwait(false) ? first : null;
    }

    /// <summary>Folds the rows of <paramref name="spec"/> into the table of <paramref name="lane"/>.</summary>
    private async ValueTask FoldPartAsync(PrefixLane lane, ScanSpec spec, CancellationToken cancellationToken)
    {
        Folder folder = new Folder(this);
        lane.Folder = folder;
        try
        {
            await foreach (RecordBatch batch in _host.Source.Rows.BatchesAsync(spec, _host.Counters).WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                // Begun within a step: the table may be laid out between two, and what the folder keeps of it with it.
                bool isOpen = false;
                await lane.FoldAsync(
                    table =>
                    {
                        if (!isOpen)
                        {
                            folder.Open(batch);
                            isOpen = true;
                        }

                        folder.Fold(table, batch);
                    },
                    cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            lane.Folder = null;
            folder.Release();
        }
    }

    /// <summary>What a lane folds its batches with: the measures of a batch widened to 128 bits, and the bytes of an element of the path.</summary>
    private sealed class Folder(PrefixQuery query) : IPrefixFolder
    {
        private ScratchBlock<Int128> _values;

        // The path's levels, which the next row takes up as far as its elements are those of the row before: a stack met again,
        // or one of the same roots, then neither hashed, probed nor written.
        private PathStack? _stack;

        // The rows read ahead of their fold and the elements each adds to the path of the row before it, by their numbers,
        // with the hash of the path each ends: what the table is asked for before the first of them is folded.
        private readonly (int Row, int Shared, int Elements)[] _rows = new (int, int, int)[AheadRows];
        private int _ahead;
        private ScratchBlock<int> _numbers;
        private ScratchBlock<ulong> _hashes;
        private int _elements;

        // The elements of the batch by what names them there, and those read ahead that it had not met: composed end to end,
        // each with its hash and the slot it is met at. The complement of its place among them is its number until the table
        // gives it one.
        private readonly MetElements _met = new MetElements(query._lists.Length);
        private ScratchBlock<byte> _composed;
        private ScratchBlock<NewElement> _new;
        private ScratchBlock<ulong> _newHashes;
        private int _newElements;

        // The hash of each prefix of the last row read ahead, the root's first, and the row's lists.
        private ScratchBlock<ulong> _path;
        private int _previousCount;
        private (int Start, int Count) _previous0;
        private (int Start, int Count) _previous1;
        private (int Start, int Count) _previous2;

        /// <summary>The rows read ahead at most, and the elements from which a row is the last read ahead.</summary>
        private const int AheadRows = 128;
        private const int AheadElements = 256;

        internal void Release()
        {
            Scratch.Return(ref _values);
            Scratch.Return(ref _composed);
            Scratch.Return(ref _new);
            Scratch.Return(ref _newHashes);
            Scratch.Return(ref _numbers);
            Scratch.Return(ref _hashes);
            _met.Release();
            Scratch.Return(ref _path);
            _stack?.Release();
        }

        // The row of the batch to read next.
        private int _next;

        /// <summary>Begins <paramref name="batch"/>, whose rows <see cref="Fold"/> then folds.</summary>
        internal void Open(RecordBatch batch)
        {
            CanonicalArena arena = batch.Arena;
            int rows = batch.RowCount;

            // The measures, each widened to 128 bits once a batch, row by row, a null as nothing added.
            ColumnShape[] measures = query._measures;
            int width = measures.Length;
            Scratch.Grow(ref _values, Math.Max(1, rows * width));
            Span<Int128> values = _values.AsSpan(0, Math.Max(1, rows * width));
            for (int m = 0; m < width; m++)
            {
                Measure(arena, FilterEvaluator.Resolve(arena, batch.RootIndex, measures[m].Field, rows), measures[m].PType, values, m, width, rows);
            }

            // The root's level open for the batch, every row's; each level written once its rows are gone by.
            PathStack stack = _stack ??= new PathStack(width);
            stack.Push(0);
            _met.Next();
            _previousCount = 0;
            _next = 0;
        }

        /// <summary>
        /// Folds each row the batch begun selects into every prefix of its lists. When <paramref name="table"/> is refused the
        /// memory to grow, called again it goes on where it was: with the room, or in another table once this one is left
        /// (<see cref="Leave"/>).
        /// </summary>
        internal void Fold(PrefixTable table, RecordBatch batch)
        {
            CanonicalArena arena = batch.Arena;
            int rows = batch.RowCount;
            ColumnShape[] lists = query._lists;
            PrefixList first = new PrefixList(arena, FilterEvaluator.Resolve(arena, batch.RootIndex, lists[0].Field, rows));
            PrefixList second = lists.Length > 1 ? new PrefixList(arena, FilterEvaluator.Resolve(arena, batch.RootIndex, lists[1].Field, rows)) : default;
            PrefixList third = lists.Length > 2 ? new PrefixList(arena, FilterEvaluator.Resolve(arena, batch.RootIndex, lists[2].Field, rows)) : default;
            ReadOnlySpan<ulong> selection = batch.SelectionWords;
            for (; _next < rows; _next++)
            {
                int r = _next;
                if (!selection.IsEmpty && ((selection[r >> 6] >> (r & 63)) & 1) == 0)
                {
                    continue;
                }

                if (_ahead == AheadRows || _elements >= AheadElements)
                {
                    FoldAhead(table);
                }

                ReadAhead(r, first.Range(r), lists.Length > 1 ? second.Range(r) : default, lists.Length > 2 ? third.Range(r) : default, in first, in second, in third, lists.Length);
            }

            FoldAhead(table);
            _stack!.CloseTo(table, 0);
        }

        /// <summary>
        /// Leaves <paramref name="table"/>, about to be laid out and emptied: the open path closed into it, and the rows read
        /// ahead read again, their elements known by its numbers.
        /// </summary>
        public void Leave(PrefixTable table)
        {
            if (_stack is not { Levels: > 0 } stack)
            {
                // Between two batches, it keeps nothing.
                return;
            }

            stack.CloseTo(table, 0);
            stack.Push(0);
            _next = _ahead > 0 ? _rows[0].Row : _next;
            _ahead = 0;
            _elements = 0;
            _newElements = 0;
            _previousCount = 0;
            _met.Next();
        }

        /// <summary>The elements row <paramref name="row"/> does not share with the row read before it, from the root's end, named and hashed.</summary>
        private void ReadAhead(
            int row, (int Start, int Count) range0, (int Start, int Count) range1, (int Start, int Count) range2,
            in PrefixList first, in PrefixList second, in PrefixList third, int lists)
        {
            int count = range0.Count;
            if ((lists > 1 && range1.Count != count) || (lists > 2 && range2.Count != count))
            {
                throw new VortexSchemaException(
                    $"A prefix group's lists are walked together, element by element: a row holds lists of {count}, {range1.Count} and {range2.Count} elements.");
            }

            // The elements this row shares with the last one, from the root's end: their levels stay open.
            // Those of equal views or numbers told several at once, the others one at a time, from where those end.
            bool last = query._end == ListEnd.Last;
            int d = 0;
            int shared = Math.Min(count, _previousCount);
            while (d < shared)
            {
                int alike = first.Alike(range0.Start + (last ? count - d : d), _previous0.Start + (last ? _previousCount - d : d), shared - d, last);
                if (lists > 1 && alike > 0)
                {
                    alike = second.Alike(range1.Start + (last ? count - d : d), _previous1.Start + (last ? _previousCount - d : d), alike, last);
                }

                if (lists > 2 && alike > 0)
                {
                    alike = third.Alike(range2.Start + (last ? count - d : d), _previous2.Start + (last ? _previousCount - d : d), alike, last);
                }

                d += alike;
                if (d == shared)
                {
                    break;
                }

                int at = last ? count - 1 - d : d;
                int was = last ? _previousCount - 1 - d : d;
                if (!first.Same(range0.Start + at, _previous0.Start + was) || (lists > 1 && !second.Same(range1.Start + at, _previous1.Start + was))
                    || (lists > 2 && !third.Same(range2.Start + at, _previous2.Start + was)))
                {
                    break;
                }

                d++;
            }

            _previousCount = count;
            _previous0 = range0;
            _previous1 = range1;
            _previous2 = range2;
            _rows[_ahead++] = (row, d, count - d);
            Scratch.GrowKeeping(ref _path, count + 1);
            Scratch.GrowKeeping(ref _hashes, _elements + count - d);
            Scratch.GrowKeeping(ref _numbers, _elements + count - d);
            _path[0] = 0;
            for (; d < count; d++)
            {
                int at = last ? count - 1 - d : d;
                ulong hash = Named(range0.Start + at, range1.Start + at, range2.Start + at, in first, in second, in third, lists, out int number);
                hash = PrefixTable.HashOf(_path[d], hash);
                _path[d + 1] = hash;
                _hashes[_elements] = hash;
                _numbers[_elements++] = number;
            }
        }

        /// <summary>
        /// The hash of an element, of those of the lists at <paramref name="at0"/>, <paramref name="at1"/> and
        /// <paramref name="at2"/>, and its number: the table's, or the complement of its place among the new ones.
        /// </summary>
        private ulong Named(
            int at0, int at1, int at2, in PrefixList first, in PrefixList second, in PrefixList third, int lists, out int number)
        {
            int slot = _met.Slot(first.Name(at0), lists > 1 ? second.Name(at1) : default, lists > 2 ? third.Name(at2) : default, out bool met);
            if (met)
            {
                (ulong known, number) = _met.At(slot);
                return known;
            }

            int start = _newElements == 0 ? 0 : _new[_newElements - 1].End;
            int size = PrefixTable.Compose(ref _composed, start, at0, at1, at2, in first, in second, in third, lists);
            ulong hash = PrefixTable.HashOf(_composed.AsSpan(start, size));
            Scratch.GrowKeeping(ref _new, _newElements + 1);
            Scratch.GrowKeeping(ref _newHashes, _newElements + 1);
            _new[_newElements] = new NewElement { End = start + size, Slot = slot };
            _newHashes[_newElements] = hash;
            number = ~_newElements++;
            _met.Set(slot, hash, number);
            return hash;
        }

        /// <summary>
        /// Makes the room in <paramref name="table"/> for what the rows read ahead may add to it, or for what they do: looked
        /// for once there is not for as many nodes as they have elements, most of which it may hold.
        /// </summary>
        private void Reserve(PrefixTable table)
        {
            if (table.HasRoom(_elements, _newElements, _newElements == 0 ? 0 : _new[_newElements - 1].End))
            {
                return;
            }

            int lacking = 0;
            long bytes = 0;
            int start = 0;
            for (int i = 0; i < _newElements; i++)
            {
                int end = _new[i].End;
                if (!table.HoldsElement(_newHashes[i]))
                {
                    lacking++;
                    bytes += end - start;
                }

                start = end;
            }

            table.Reserve(table.NotHeld(_hashes.AsSpan(0, _elements)), lacking, bytes);
        }

        /// <summary>Folds the rows read ahead, in their order, each through every prefix of its lists; none when the table is refused the room for them.</summary>
        private void FoldAhead(PrefixTable table)
        {
            if (_ahead == 0)
            {
                return;
            }

            Reserve(table);

            PathStack stack = _stack!;
            int width = query._measures.Length;
            ReadOnlySpan<Int128> values = _values.AsSpan();
            if (_newElements > 0)
            {
                table.FetchElements(_newHashes.AsSpan(0, _newElements));
                int start = 0;
                for (int i = 0; i < _newElements; i++)
                {
                    ref NewElement made = ref _new.AsSpan()[i];
                    made.Number = table.Number(_newHashes[i], _composed.AsSpan(start, made.End - start));
                    _met.Renumber(made.Slot, ~i, made.Number);
                    start = made.End;
                }
            }

            table.Fetch(_hashes.AsSpan(0, _elements));
            int element = 0;
            foreach ((int row, int shared, int elements) in _rows.AsSpan(0, _ahead))
            {
                stack.CloseTo(table, 1 + shared);
                stack.Reserve(elements);
                for (int end = element + elements; element < end; element++)
                {
                    int number = _numbers[element];
                    stack.Push(table.Child(stack.Top, _hashes[element], number >= 0 ? number : _new[~number].Number));
                }

                // Through every level, written as each closes, and ending at the deepest.
                ReadOnlySpan<Int128> measured = values.Slice(row * width, width);
                stack.Add(measured);
                table.FoldEnding(stack.Top, measured);
            }

            _ahead = 0;
            _elements = 0;
            _newElements = 0;
        }

        /// <summary>An element composed: where its bytes end, the slot it is met at, and its number once the table gave it one.</summary>
        private struct NewElement
        {
            internal int End;
            internal int Slot;
            internal int Number;
        }
    }

    /// <summary>
    /// Widens measure <paramref name="m"/> of every row into its place of <paramref name="into"/>, a null as 0: to 128 bits,
    /// where the sums are kept, so that every integer type, an unsigned 64-bit value past the signed range included, adds
    /// exactly.
    /// </summary>
    internal static void Measure(CanonicalArena arena, int node, PType ptype, Span<Int128> into, int m, int width, int rows)
    {
        int canonical = EncodedForms.Canonical(arena, node);
        ReadOnlySpan<ulong> validity = ArenaWords.Validity(arena, canonical);
        ReadOnlySpan<byte> bytes = arena.GetNode(canonical).Values.Span;
        switch (ptype)
        {
            case PType.I8: Widen<sbyte>(bytes, validity, into, m, width, rows); break;
            case PType.I16: Widen<short>(bytes, validity, into, m, width, rows); break;
            case PType.I32: Widen<int>(bytes, validity, into, m, width, rows); break;
            case PType.U8: Widen<byte>(bytes, validity, into, m, width, rows); break;
            case PType.U16: Widen<ushort>(bytes, validity, into, m, width, rows); break;
            case PType.U32: Widen<uint>(bytes, validity, into, m, width, rows); break;
            case PType.U64: Widen<ulong>(bytes, validity, into, m, width, rows); break;
            default: Widen<long>(bytes, validity, into, m, width, rows); break;
        }
    }

    private static void Widen<T>(ReadOnlySpan<byte> bytes, ReadOnlySpan<ulong> validity, Span<Int128> into, int m, int width, int rows)
        where T : unmanaged, IBinaryInteger<T>
    {
        ReadOnlySpan<T> values = MemoryMarshal.Cast<byte, T>(bytes)[..rows];
        for (int r = 0; r < rows; r++)
        {
            bool valid = validity.IsEmpty || ((validity[r >> 6] >> (r & 63)) & 1) != 0;
            into[(r * width) + m] = valid ? Int128.CreateTruncating(values[r]) : Int128.Zero;
        }
    }

    /// <summary>
    /// The nodes from <paramref name="start"/> on that the filter on groups keeps, the root, the empty prefix, first, in the
    /// order the table made them, in a block of <paramref name="account"/>, and their number. The filter is judged a window of
    /// nodes at a time, over a batch of the aggregates it reads.
    /// </summary>
    private (Block<int> Kept, int Count) Keep(PrefixTable table, int start, MemoryAccount account, CancellationToken cancellationToken)
    {
        int groups = table.Count;
        Block<int> kept = Blocks.Rent<int>(account, groups - start);
        if (_filter is null)
        {
            for (int g = start; g < groups; g++)
            {
                kept[g - start] = g;
            }

            return (kept, groups - start);
        }

        VortexField[] fields = new VortexField[_filterFields.Length];
        for (int i = 0; i < fields.Length; i++)
        {
            fields[i] = new VortexField(_filterFields[i].Path, _filterFields[i].Result!.Column(_filterFields[i].Path, []).Type);
        }

        StructStore store = (StructStore)ColumnStores.Create(VortexTypes.ToDType(VortexSchema.Create(fields), new DTypeArena()), account, _host.Source.Session.Options.Extensions);
        CanonicalArena arena = new CanonicalArena(GroupBatches.ResultNodes(fields.Length), account);
        FilterEvaluator evaluator = new FilterEvaluator(_filter);
        ScratchBlock<byte> states = default;
        bool isDone = false;
        try
        {
            Scratch.Grow(ref states, Math.Min(BatchGroups, groups - start));
            int count = 0;
            for (int first = start; first < groups; first += BatchGroups)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int n = Math.Min(BatchGroups, groups - first);
                store.Truncate(0);
                for (int f = 0; f < fields.Length; f++)
                {
                    FixedStore column = (FixedStore)store.Children[f];
                    for (int g = first; g < first + n; g++)
                    {
                        column.Append(Value(table, g, _filterAggregates[f]));
                    }
                }

                arena.ResetKeepingBlocks();
                int root = store.Build(arena, n);
                evaluator.Evaluate(arena, root, n, states.AsSpan(0, n));
                for (int i = 0; i < n; i++)
                {
                    if (states[i] == Trilean.True)
                    {
                        kept[count++] = first + i;
                    }
                }
            }

            isDone = true;
            return (kept, count);
        }
        finally
        {
            if (!isDone)
            {
                Blocks.Return(account, kept);
            }

            Scratch.Return(ref states);
            store.Release();
            arena.Reset();
        }
    }

    /// <summary>
    /// Puts <paramref name="nodes"/> in the order's: by the aggregate, ties broken by the prefixes themselves, element by
    /// element from the root, a prefix before those it starts, so that the order is the same however the lanes met them. The
    /// first <paramref name="keep"/> alone are wanted, and alone in their place after it.
    /// </summary>
    internal static void Order(
        PrefixTable table, Span<int> nodes, MemoryAccount account, PrefixAggregate aggregate, bool descending, int lists, long keep, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Block<long> values = default;
        Block<int> depths = default;
        PathOrder order = new PathOrder(table, lists);
        try
        {
            values = Blocks.Rent<long>(account, table.Count);
            depths = Blocks.Rent<int>(account, table.Count);

            // Each node's depth, a parent made before its children in every table, merged ones too.
            depths[0] = 0;
            for (int node = 1; node < table.Count; node++)
            {
                depths[node] = depths[table.Parent(node)] + 1;
            }

            // An unsigned sum's bits with the sign flipped, which orders as a long as the sum does as an unsigned one.
            long flip = aggregate.Unsigned ? long.MinValue : 0;
            foreach (int node in nodes)
            {
                values[node] = Value(table, node, aggregate) ^ flip;
            }

            // A window of a few of the nodes is taken from a heap of them, which most nodes are compared with once.
            NodeOrder nodeOrder = new NodeOrder(table, values, depths, descending, order);
            if (keep <= nodes.Length / HeapShare)
            {
                _ = GroupSort.TopK(nodes, nodeOrder, (int)keep, account, cancellationToken);
            }
            else
            {
                nodes.Sort(nodeOrder);
            }
        }
        finally
        {
            order.Release();
            Blocks.Return(account, depths);
            Blocks.Return(account, values);
        }
    }

    /// <summary>
    /// The order of nodes by a value a node; ties by depth, a prefix before what it starts, so that a window of the first
    /// holds the parents of what it holds; then by the hash of their paths, which depends on the paths alone; then, for two
    /// paths of one hash, by the paths themselves. The same order at every degree, a tie settled in constant time.
    /// </summary>
    private readonly struct NodeOrder(PrefixTable table, Block<long> values, Block<int> depths, bool descending, PathOrder paths) : IComparer<int>
    {
        public int Compare(int x, int y)
        {
            if (x == y)
            {
                return 0;
            }

            int byValue = values[x].CompareTo(values[y]);
            if (byValue != 0)
            {
                return descending ? -byValue : byValue;
            }

            int byDepth = depths[x].CompareTo(depths[y]);
            if (byDepth != 0)
            {
                return byDepth;
            }

            int byHash = table.PathHash(x).CompareTo(table.PathHash(y));
            return byHash != 0 ? byHash : paths.Compare(x, y);
        }
    }

    /// <summary>
    /// The order of nodes by their paths from the root, element by element: each list's element in turn, a null first, then
    /// by its bytes; a prefix before what it starts. What breaks a tie of two paths of one hash.
    /// </summary>
    private sealed class PathOrder(PrefixTable table, int lists)
    {
        private ScratchBlock<int> _left;
        private ScratchBlock<int> _right;

        public int Compare(int x, int y)
        {
            ReadOnlySpan<int> left = Path(x, ref _left);
            ReadOnlySpan<int> right = Path(y, ref _right);
            int common = Math.Min(left.Length, right.Length);
            for (int i = 0; i < common; i++)
            {
                if (table.NumberOf(left[i]) == table.NumberOf(right[i]))
                {
                    continue;
                }

                int byElement = PrefixTable.CompareElements(table.Element(left[i]), table.Element(right[i]), lists);
                if (byElement != 0)
                {
                    return byElement;
                }
            }

            return left.Length.CompareTo(right.Length);
        }

        /// <summary>The nodes from the root's child down to <paramref name="node"/>.</summary>
        private ReadOnlySpan<int> Path(int node, ref ScratchBlock<int> scratch)
        {
            int depth = 0;
            for (int at = node; at > 0; at = table.Parent(at))
            {
                depth++;
            }

            Scratch.Grow(ref scratch, Math.Max(1, depth));
            Span<int> path = scratch.AsSpan(0, depth);
            int i = depth;
            for (int at = node; at > 0; at = table.Parent(at))
            {
                path[--i] = at;
            }

            return path;
        }

        internal void Release()
        {
            Scratch.Return(ref _left);
            Scratch.Return(ref _right);
        }
    }

    /// <summary>
    /// Appends a row a node of <paramref name="nodes"/> to the result's columns, the key's lists, then each aggregate, then,
    /// when <paramref name="sorts"/>, what an order sorts them by: the first of them, until their paths weigh
    /// <paramref name="most"/> bytes.
    /// </summary>
    /// <returns>The rows appended, one at least.</returns>
    private int Build(PrefixTable table, StructStore store, ReadOnlySpan<int> nodes, long most, bool sorts)
    {
        ScratchBlock<int> path = default;
        try
        {
            // The first list tells how many rows the paths leave: the others, of the same paths, take as many.
            bool cut = false;
            for (int c = 0; c < _nodes.Length; c++)
            {
                if (_nodes[c] is IKeyNode key)
                {
                    ListStore list = (ListStore)store.Children[c];
                    long bytes = 0;
                    for (int row = 0; row < nodes.Length; row++)
                    {
                        int node = nodes[row];
                        // The path from the node up to the root, the node first: a prefix from the list's last end is in the
                        // list's own order that way, one from its first end the other way round.
                        int depth = 0;
                        for (int at = node; at > 0; at = table.Parent(at))
                        {
                            depth++;
                        }

                        Scratch.Grow(ref path, Math.Max(1, depth));
                        Span<int> walk = path.AsSpan(0, depth);
                        int i = 0;
                        for (int at = node; at > 0; at = table.Parent(at))
                        {
                            walk[i++] = at;
                        }

                        if (_end == ListEnd.First)
                        {
                            walk.Reverse();
                        }

                        list.BeginList();
                        foreach (int at in walk)
                        {
                            ReadOnlySpan<byte> element = table.Element(at);
                            AppendElement(list.Elements, element, key.Component);
                            bytes += element.Length + ViewBytes;
                        }

                        list.EndList();
                        if (!cut && bytes >= most)
                        {
                            nodes = nodes[..(row + 1)];
                        }
                    }

                    cut = true;
                }
            }

            for (int c = 0; c < _nodes.Length; c++)
            {
                if (_nodes[c] is not IKeyNode)
                {
                    Append((FixedStore)store.Children[c], _elements[c], nodes);
                }
            }

            if (sorts)
            {
                Append((FixedStore)store.Children[_nodes.Length], _orderAggregate, nodes);
                FixedStore depths = (FixedStore)store.Children[_nodes.Length + 1];
                FixedStore hashes = (FixedStore)store.Children[_nodes.Length + 2];
                foreach (int node in nodes)
                {
                    long depth = 0;
                    for (int at = node; at > 0; at = table.Parent(at))
                    {
                        depth++;
                    }

                    depths.Append(depth);
                    hashes.Append(table.PathHash(node));
                }
            }

            return nodes.Length;

            void Append(FixedStore values, PrefixAggregate aggregate, ReadOnlySpan<int> rows)
            {
                foreach (int node in rows)
                {
                    values.Append(Value(table, node, aggregate));
                }
            }
        }
        finally
        {
            Scratch.Return(ref path);
        }
    }

    /// <summary>What an element of a path takes in a batch beside its bytes: its view.</summary>
    private const int ViewBytes = 16;

    /// <summary>Appends component <paramref name="component"/> of a node's element to a list's elements.</summary>
    private static void AppendElement(ColumnStore elements, ReadOnlySpan<byte> element, int component)
    {
        if (!PrefixTable.Component(element, component, out ReadOnlySpan<byte> bytes))
        {
            elements.AppendNull();
            return;
        }

        switch (elements)
        {
            case VarBinStore text:
                text.Append(bytes);
                break;
            case FixedStore numbers:
                numbers.AppendBytes(bytes);
                break;
            default:
                throw new NotSupportedException($"A prefix group's list of {elements.DType} is not delivered: a key's lists hold text, binary or numbers.");
        }
    }
}
