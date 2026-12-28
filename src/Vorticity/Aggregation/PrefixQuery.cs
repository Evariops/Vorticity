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
using Vorticity.Expressions;
using Vorticity.Indexes;
using Vorticity.Layouts;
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

    internal override IAsyncEnumerator<RecordBatch> BatchesAsync(CancellationToken cancellationToken) => RunAsync(cancellationToken).GetAsyncEnumerator(cancellationToken);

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

    private async IAsyncEnumerable<RecordBatch> RunAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using QueryMemory memory = QueryMemory.Start(_host.Source.Session);
        PrefixTable table;
        _host.Begin();
        try
        {
            using QueryMemory.Doing running = memory.Runs();
            table = await FoldAsync(memory, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _host.End();
        }

        MemoryAccount account = QueryMemory.AccountOf(memory);
        CanonicalArena arena = new CanonicalArena(GroupBatches.ResultNodes(_nodes.Length) + 8, account);
        StructStore? store = null;
        Block<int> kept = default;
        RecordBatch? current = null;
        try
        {
            int count = Keep(table, memory, account, ref kept, cancellationToken);
            long from = Math.Min(_skip, count);
            long until = _take == long.MaxValue ? count : Math.Min(count, from + _take);
            if (_order is not null)
            {
                Order(table, kept.AsSpan(0, count), memory, _orderAggregate, _order.Descending, _lists.Length, until, cancellationToken);
            }

            store = (StructStore)ColumnStores.Create(VortexTypes.ToDType(_schema, new DTypeArena()), account, _host.Source.Session.Options.Extensions);
            for (long first = from; first < until; first += BatchGroups)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int n = (int)Math.Min(BatchGroups, until - first);
                store.Truncate(0);
                Build(table, store, kept.AsSpan((int)first, n));
                current?.Dispose();
                arena.ResetKeepingBlocks();
                current = RecordBatch.Over(arena, store.Build(arena, n), first - from, current);
                yield return current;
            }
        }
        finally
        {
            current?.Dispose();
            Blocks.Return(memory, kept);
            store?.Release();
            arena.Reset();
            table.Release();
        }
    }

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

    /// <summary>
    /// The table of every part's rows: the parts folded side by side on the session's lanes, a table a lane, the tables
    /// merged, and the trees of paths of the objects they answer folded in, those objects' rows left unread.
    /// </summary>
    private async ValueTask<PrefixTable> FoldAsync(QueryMemory memory, CancellationToken cancellationToken)
    {
        ScanSpec spec = Spec().Under(memory);
        VortexSession session = _host.Source.Session;
        int degree = spec.Options.DegreeOfParallelism > 0 ? spec.Options.DegreeOfParallelism : session.Options.MaxDegreeOfParallelism;
        PathAnswer? trees = await TreesAsync(spec, cancellationToken).ConfigureAwait(false);
        LastTrees = trees?.Rows.Count ?? 0;
        RowRange[] ranges = degree > 1 && spec.Take is null
            ? await AggregationPartials.RowPartsAsync(_host.Source, spec, FoldParts, cancellationToken).ConfigureAwait(false)
            : [];
        bool cut = false;
        if (trees is { Rows.Count: > 0 })
        {
            // The rows left to read, a range each, every one read alone; none when the trees answer every object.
            RowRange whole = new RowRange(0, _host.Source.Statistics?.RowBound is long bound and >= 0 ? bound : long.MaxValue);
            ranges = Unanswered(ranges.Length > 0 ? ranges : [whole], trees.Rows);
            cut = true;
        }

        Stack<PrefixTable> free = new Stack<PrefixTable>();
        List<PrefixTable> made = [];
        try
        {
            if (ranges.Length <= 1)
            {
                PrefixTable alone = new PrefixTable(_measures.Length, memory);
                made.Add(alone);
                if (!cut || ranges.Length == 1)
                {
                    await FoldPartAsync(alone, cut ? spec with { Rows = ranges[0] } : spec, cancellationToken).ConfigureAwait(false);
                }
            }
            else
            {
                ScanSpec lane = spec with { Options = spec.Options with { DegreeOfParallelism = 1 } };
                await Execution.Lanes.ForAsync(
                    session.Lanes,
                    ranges.Length,
                    Math.Min(degree, ranges.Length),
                    async (i, token) =>
                    {
                        PrefixTable? table;
                        lock (free)
                        {
                            if (!free.TryPop(out table))
                            {
                                table = new PrefixTable(_measures.Length, memory);
                                made.Add(table);
                            }
                        }

                        try
                        {
                            await FoldPartAsync(table, lane with { Rows = ranges[i] }, token).ConfigureAwait(false);
                        }
                        finally
                        {
                            lock (free)
                            {
                                free.Push(table);
                            }
                        }
                    },
                    cancellationToken).ConfigureAwait(false);
            }

            // Each table folded into the first and given back as it is: the others' prefixes found in it by their paths.
            PrefixTable merged = made[0];
            while (made.Count > 1)
            {
                cancellationToken.ThrowIfCancellationRequested();
                PrefixTable next = made[^1];
                merged.Merge(next);
                made.RemoveAt(made.Count - 1);
                next.Release();
            }

            PathNumbers numbers = default;
            foreach (PathAnswered answered in trees?.Trees ?? [])
            {
                // The emitter's own node is the question's root: its prefixes are the emitter's paths.
                PathTrees.Fold(merged, 0, answered.Counts, answered.Tree, answered.MeasureOf, ref numbers);
            }

            made.Clear();
            return merged;
        }
        catch
        {
            foreach (PrefixTable table in made)
            {
                table.Release();
            }

            throw;
        }
    }

    private async ValueTask FoldPartAsync(PrefixTable table, ScanSpec spec, CancellationToken cancellationToken)
    {
        Folder folder = new Folder(this);
        try
        {
            await foreach (RecordBatch batch in _host.Source.Rows.BatchesAsync(spec, _host.Counters).WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                folder.Fold(table, batch);
            }
        }
        finally
        {
            folder.Release();
        }
    }

    /// <summary>What a lane folds its batches with: the measures of a batch widened to 128 bits, and the bytes of an element of the path.</summary>
    private sealed class Folder(PrefixQuery query)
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

        /// <summary>Folds each row the batch selects into every prefix of its lists.</summary>
        internal void Fold(PrefixTable table, RecordBatch batch)
        {
            CanonicalArena arena = batch.Arena;
            int rows = batch.RowCount;
            ColumnShape[] lists = query._lists;
            PrefixList first = new PrefixList(arena, FilterEvaluator.Resolve(arena, batch.RootIndex, lists[0].Field, rows));
            PrefixList second = lists.Length > 1 ? new PrefixList(arena, FilterEvaluator.Resolve(arena, batch.RootIndex, lists[1].Field, rows)) : default;
            PrefixList third = lists.Length > 2 ? new PrefixList(arena, FilterEvaluator.Resolve(arena, batch.RootIndex, lists[2].Field, rows)) : default;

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
            ReadOnlySpan<ulong> selection = batch.SelectionWords;
            _previousCount = 0;
            for (int r = 0; r < rows; r++)
            {
                if (!selection.IsEmpty && ((selection[r >> 6] >> (r & 63)) & 1) == 0)
                {
                    continue;
                }

                ReadAhead(r, first.Range(r), lists.Length > 1 ? second.Range(r) : default, lists.Length > 2 ? third.Range(r) : default, in first, in second, in third, lists.Length);
                if (_ahead == AheadRows || _elements >= AheadElements)
                {
                    FoldAhead(table, stack, values, width);
                }
            }

            FoldAhead(table, stack, values, width);
            stack.CloseTo(table, 0);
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

        /// <summary>Folds the rows read ahead, in their order, each through every prefix of its lists.</summary>
        private void FoldAhead(PrefixTable table, PathStack stack, ReadOnlySpan<Int128> values, int width)
        {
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
    /// The nodes the filter on groups keeps, the root, the empty prefix, first, in the order the table made them, into
    /// <paramref name="kept"/>: their number. The filter is judged a window of nodes at a time, over a batch of the
    /// aggregates it reads.
    /// </summary>
    private int Keep(PrefixTable table, QueryMemory memory, MemoryAccount account, ref Block<int> kept, CancellationToken cancellationToken)
    {
        int groups = table.Count;
        kept = Blocks.Rent<int>(memory, groups, "prefix groups");
        if (_filter is null)
        {
            for (int g = 0; g < groups; g++)
            {
                kept[g] = g;
            }

            return groups;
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
        try
        {
            Scratch.Grow(ref states, Math.Min(BatchGroups, groups));
            int count = 0;
            for (int first = 0; first < groups; first += BatchGroups)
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

            return count;
        }
        finally
        {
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
        PrefixTable table, Span<int> nodes, QueryMemory memory, PrefixAggregate aggregate, bool descending, int lists, long keep, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Block<long> values = default;
        Block<int> depths = default;
        PathOrder order = new PathOrder(table, lists);
        try
        {
            // Within the try: when the budget refuses the second, the first goes back with the refusal.
            values = Blocks.Rent<long>(memory, table.Count, "order of prefix groups");
            depths = Blocks.Rent<int>(memory, table.Count, "order of prefix groups");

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
                _ = GroupSort.TopK(nodes, nodeOrder, (int)keep, memory, cancellationToken);
            }
            else
            {
                nodes.Sort(nodeOrder);
            }
        }
        finally
        {
            order.Release();
            Blocks.Return(memory, depths);
            Blocks.Return(memory, values);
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

                ReadOnlySpan<byte> a = table.Element(left[i]);
                ReadOnlySpan<byte> b = table.Element(right[i]);
                for (int c = 0; c < lists; c++)
                {
                    bool validA = PrefixTable.Component(a, c, out ReadOnlySpan<byte> bytesA);
                    bool validB = PrefixTable.Component(b, c, out ReadOnlySpan<byte> bytesB);
                    int byElement = validA != validB ? (validA ? 1 : -1) : bytesA.SequenceCompareTo(bytesB);
                    if (byElement != 0)
                    {
                        return byElement;
                    }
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

    /// <summary>Appends a row a node of <paramref name="nodes"/> to the result's columns: the key's lists, then each aggregate.</summary>
    private void Build(PrefixTable table, StructStore store, ReadOnlySpan<int> nodes)
    {
        ScratchBlock<int> path = default;
        try
        {
            for (int c = 0; c < _nodes.Length; c++)
            {
                ColumnStore column = store.Children[c];
                if (_nodes[c] is IKeyNode key)
                {
                    ListStore list = (ListStore)column;
                    foreach (int node in nodes)
                    {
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
                            AppendElement(list.Elements, table.Element(at), key.Component);
                        }

                        list.EndList();
                    }
                }
                else
                {
                    FixedStore values = (FixedStore)column;
                    PrefixAggregate aggregate = _elements[c];
                    foreach (int node in nodes)
                    {
                        values.Append(Value(table, node, aggregate));
                    }
                }
            }
        }
        finally
        {
            Scratch.Return(ref path);
        }
    }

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
