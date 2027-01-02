using System;
using System.Threading;
using Vorticity.Aggregating;
using Vorticity.Arrays;
using Vorticity.Arrays.Decoders.Canonical;
using Vorticity.Buffers;
using Vorticity.Execution;
using Vorticity.Expressions;
using Vorticity.Layouts;
using Vorticity.Scanning;
using Vorticity.Types;

namespace Vorticity.Compute;

/// <summary>
/// Evaluates a filter over a decoded batch, producing one three-valued truth per row; a row is
/// selected only when the whole expression comes out true. The scratch one operand needs while the
/// other is evaluated is rented from the shared pool rather than taken from the arena, because it
/// dies with the call while the arena's blocks live until the batch is disposed.
/// </summary>
/// <remarks>
/// One of these belongs to one scan, because some of what a filter needs is worth computing once
/// for the whole file rather than once per batch: an <c>IN</c> hashes its candidates, and a scan of
/// a million rows in eight-thousand-row batches would otherwise hash them a hundred and twenty
/// times. The prepared state is keyed by the expression node it belongs to and never outlives the
/// scan.
///
/// A conjunction or a disjunction evaluates its right side only over the rows its left side left
/// open: not at all when it decided every row, and over those rows alone, gathered from the columns
/// the right side reads, when they are few enough for the gather to cost less than the rows it
/// spares.
///
/// A filter that is a conjunction of several predicates judges them in an order of its own (spec B,
/// 5): the cheapest a row it rules out first, by the price of judging it, numbers before bytes, over
/// the share of the rows it ruled out, observed batch after batch. A conjunction gives the same
/// truth in any order, so only the work changes.
/// </remarks>
internal sealed class FilterEvaluator
{
    /// <summary>
    /// How deep a filter expression may nest. The tree comes from the caller rather than from a
    /// file, so evaluation is capped like anything else read from outside: generous for anything
    /// written by hand or by a query planner, and far below what recursion here can survive.
    /// </summary>
    internal const int MaxDepth = 64;

    private readonly VortexExpr _filter;


    /// <summary>
    /// The columns the filter reads, when it can be evaluated on them alone, planned by the first
    /// split that asks rather than by every split.
    /// </summary>
    /// <remarks>
    /// One reference, published whole, because the lanes of a scan race here: a mask read half
    /// written, or as its default, reads every column, which the filter's own pass must not.
    /// </remarks>
    private volatile FilterColumns? _columns;

    /// <summary>The share of a split's rows the filter kept, per mille, smoothed over the splits so far; -1 before the first.</summary>
    private int _keptShare = -1;

    /// <summary>Whether the scan's second passes read the projection whole and gather what the filter kept.</summary>
    private bool _keepsMost;

    /// <summary>The smoothed share, per mille, from which a scan reading the kept rows alone reads them whole instead.</summary>
    private const int EnterMostPerMille = 330;

    /// <summary>The smoothed share, per mille, under which a scan reading whole goes back to the kept rows alone.</summary>
    private const int LeaveMostPerMille = 270;

    // The filter's conjuncts, when it is a conjunction of two to MostConjuncts predicates, in the order written; null
    // otherwise.
    private readonly VortexExpr[]? _conjuncts;

    // The price of judging a row of each conjunct, in tenths of a nanosecond: a number's comparison or a null check is
    // cheap, a predicate on bytes, lists or a set of candidates (Costly) about fifteen times as dear (spec B, 2.1).
    private readonly int[]? _prices;

    // The share of the rows each conjunct judged that it ruled out, per mille, smoothed over the batches; -1 before the
    // first, which sets it whole and is ranked an even share till then. Lanes race on it, as on _keptShare: a lost update
    // moves a share by one batch's weight.
    private readonly int[]? _shares;

    // The order the conjuncts are judged in, four bits a place, the first in the lowest bits: read whole, written whole.
    private long _order;

    /// <summary>The most conjuncts whose order the evaluator keeps; a longer conjunction is judged as written.</summary>
    private const int MostConjuncts = 16;

    /// <summary>The least share, per mille, a conjunct's price is divided by: one that rules nothing out still has a rank.</summary>
    private const int LeastShare = 16;

    /// <summary>Prepares an evaluator for one filter, for the length of one scan.</summary>
    /// <param name="filter">The expression every call will evaluate.</param>
    internal FilterEvaluator(VortexExpr filter)
        : this(filter, reorders: true)
    {
    }

    /// <summary>
    /// Prepares an evaluator for one filter: for a scan, which orders a conjunction's predicates by what it learns batch
    /// after batch, with <paramref name="reorders"/>; for one batch, which judges them as written and keeps nothing, without.
    /// </summary>
    private FilterEvaluator(VortexExpr filter, bool reorders)
    {
        _filter = filter;
        if (reorders && filter is LogicalExpr { IsAnd: true })
        {
            System.Collections.Generic.List<VortexExpr> conjuncts = [];
            GroupPredicates.Conjuncts(filter, conjuncts);
            if (conjuncts.Count <= MostConjuncts)
            {
                _conjuncts = [.. conjuncts];
                _prices = new int[conjuncts.Count];
                _shares = new int[conjuncts.Count];
                for (int c = 0; c < conjuncts.Count; c++)
                {
                    _prices[c] = Costly(conjuncts[c]) ? 30 : 2;
                    _shares[c] = -1;
                }

                Reorder();
            }
        }
    }

    /// <summary>
    /// The zone maps the scan's pruning read, when it read any: a split whose every row they prove
    /// the filter selects is delivered without evaluating it. Held here rather than on the scan so
    /// that only a filtered scan carries the reference.
    /// </summary>
    internal ZonePruner? Zones { get; init; }

    /// <summary>The expression this evaluator answers.</summary>
    internal VortexExpr Filter => _filter;

    /// <summary>
    /// The columns of the root struct the filter reads, when it can be evaluated on them alone and a
    /// split it rejects whole can be delivered without reading anything else.
    /// </summary>
    /// <param name="root">The file's dtype.</param>
    /// <param name="shape">The dtype of the batches the scan delivers.</param>
    /// <param name="variants">
    /// Whether a filter of a variant is read in two passes: where its pass reads keys of a variant the projection reads
    /// whole. A variant both passes read by its keys is decoded by each, and judged in one pass; a filter that reads no
    /// variant is judged first, the rows it keeps alone put back together from the variants the batch holds.
    /// </param>
    /// <param name="columns">The filter's columns, each whole.</param>
    /// <returns>
    /// Whether the filter reads only fields of a non-nullable root struct, each named by itself, and
    /// every column of the batch has a zero-row form.
    /// </returns>
    internal bool TryOwnColumns(DType root, DType shape, bool variants, out Layouts.FieldMask columns)
    {
        FilterColumns planned = _columns ??= FilterColumns.Plan(_filter, root, shape, variants);
        columns = planned.Mask;
        return !ReferenceEquals(planned, FilterColumns.None);
    }

    /// <summary>
    /// Whether the second pass of a split the filter kept <paramref name="count"/> of
    /// <paramref name="rows"/> rows of reads the projection whole and gathers them, rather than
    /// reading the kept rows alone.
    /// </summary>
    /// <param name="count">The rows the filter kept, neither none nor all.</param>
    /// <param name="rows">The split's rows.</param>
    /// <remarks>
    /// <para>
    /// Measured on 64 bit-packed integer columns, a filter keeping the same share of every split:
    /// reading the kept rows alone takes 61 % less time than reading every row and gathering at
    /// 5 %, 34 % less at 10 %, 8 % less at 20 %, as much at 25 to 30 %, and more from there up.
    /// </para>
    /// <para>
    /// The choice is the scan's rather than each split's: made on the share kept so far, smoothed,
    /// and changed only past a margin on either side of the crossing. Splits of one chunk read
    /// both ways decode it twice -- the kept rows of the first ones block by block, then all of it
    /// for the first one read whole -- which cost 14 % more than either way alone on a filter
    /// keeping 30 % of every split. The lanes of a scan race on the two fields; a lost update moves
    /// the share by one split's weight, and each lane reads a choice one of them made.
    /// </para>
    /// </remarks>
    internal bool KeepsMost(int count, int rows)
    {
        int share = (int)(count * 1_000L / rows);
        int held = _keptShare;
        int smoothed = held < 0 ? share : ((held * 7) + share) / 8;
        bool most = _keepsMost ? smoothed >= LeaveMostPerMille : smoothed >= EnterMostPerMille;
        _keptShare = smoothed;
        _keepsMost = most;
        return most;
    }

    /// <summary>The rows of a thousand the filter kept so far, smoothed over the splits; all of them before the first.</summary>
    internal int KeptPerMille => _keptShare is >= 0 and int share ? share : ScanReach.Mille;

    /// <summary>The columns a filter reads, or <see cref="None"/> when it is not evaluated on them alone.</summary>
    private sealed class FilterColumns
    {
        internal static readonly FilterColumns None = new FilterColumns(default);

        private const int StackFields = 256;

        private FilterColumns(Layouts.FieldMask mask)
        {
            Mask = mask;
        }

        internal Layouts.FieldMask Mask { get; }

        internal static FilterColumns Plan(VortexExpr filter, DType root, DType shape, bool variants)
        {
            if (root.Kind != DTypeKind.Struct || root.IsNullable || !CanonicalFill.Builds(shape))
            {
                return None;
            }

            int fieldCount = root.FieldCount;
            Span<bool> stack = stackalloc bool[StackFields];
            Scratch<bool> named = new Scratch<bool>(fieldCount, stack);
            try
            {
                Span<bool> marks = named.Span;
                marks.Clear();
                Marker marker = new Marker(root, marks);
                if (!Scanning.ScanBuilder.VisitFields(filter, ref marker))
                {
                    return None;
                }

                int count = marks.Count(true);
                if (count == 0 || (!variants && !CanonicalFill.CanBuild(shape) && NamesVariant(root, marks)))
                {
                    return None;
                }

                if (count == 1)
                {
                    return new FilterColumns(Layouts.FieldMask.Single(marks.IndexOf(true)));
                }

                int[] fields = new int[count];
                int next = 0;
                for (int f = 0; f < fieldCount; f++)
                {
                    if (marks[f])
                    {
                        fields[next++] = f;
                    }
                }

                return new FilterColumns(Layouts.FieldMask.Subset(new Layouts.FieldMaskNode(fields, null)));
            }
            finally
            {
                named.Dispose();
            }
        }
    }

    /// <summary>Whether a field of <paramref name="root"/> marked in <paramref name="marks"/> holds a variant.</summary>
    private static bool NamesVariant(DType root, ReadOnlySpan<bool> marks)
    {
        for (int f = 0; f < marks.Length; f++)
        {
            if (marks[f] && !CanonicalFill.CanBuild(root.GetField(f)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Marks the root fields a filter names, and stops at a path that is not one.</summary>
    private ref struct Marker : Scanning.ScanBuilder.IFieldVisitor
    {
        private readonly DType _root;
        private readonly Span<bool> _named;

        internal Marker(DType root, Span<bool> named)
        {
            _root = root;
            _named = named;
        }

        public bool Visit(FieldExpr field)
        {
            byte[][] segments = field.SegmentsUtf8;
            int index = segments.Length == 1 ? _root.IndexOfField(segments[0]) : -1;
            if (index < 0)
            {
                return false;
            }

            _named[index] = true;
            return true;
        }
    }


    /// <summary>
    /// Evaluates <paramref name="filter"/> once, keeping nothing. For a caller that has one batch
    /// to answer rather than a scan's worth.
    /// </summary>
    /// <param name="filter">The expression.</param>
    /// <param name="arena">The arena holding the decoded batch.</param>
    /// <param name="rootIndex">The batch's root node, a struct for a tabular file.</param>
    /// <param name="rows">The batch's row count.</param>
    /// <param name="destination">Receives one <see cref="Trilean"/> state per row.</param>
    /// <exception cref="ArgumentException">A field path names nothing in the batch's schema.</exception>
    /// <exception cref="NotSupportedException">A column's type is not one the filter supports.</exception>
    internal static void Evaluate(
        VortexExpr filter, CanonicalArena arena, int rootIndex, int rows, Span<byte> destination)
    {
        new FilterEvaluator(filter, reorders: false).Evaluate(arena, rootIndex, rows, destination);
    }

    /// <summary>
    /// Selects the rows of <paramref name="batch"/> <paramref name="filter"/> is true for, its selection replaced by theirs,
    /// written in its own arena: a batch found whole that a filter then keeps rows of.
    /// </summary>
    internal static void Select(RecordBatch batch, VortexExpr filter)
    {
        int rows = batch.RowCount;
        Block<byte> states = Blocks.Rent<byte>(rows);
        try
        {
            Evaluate(filter, batch.Arena, batch.RootIndex, rows, states);
            int words = Math.Max((rows + 63) >> 6, 1);
            VortexBuffer selection = batch.Arena.Allocate(words * sizeof(ulong), sizeof(ulong), out Span<byte> bytes);
            Span<ulong> kept = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ulong>(bytes);

            // The states compared 64 at a time, each word of the selection written whole, and counted by its popcount; the
            // one word of a batch of no row, which no compare writes, cleared.
            kept[^1] = 0;
            int selected = Trilean.ToWords(states, Trilean.True, equal: true, kept);
            batch.Select(selection, selected);
        }
        finally
        {
            Blocks.Return(states);
        }
    }

    /// <summary>
    /// Evaluates this evaluator's filter over the batch rooted at <paramref name="rootIndex"/>.
    /// </summary>
    /// <param name="arena">The arena holding the decoded batch.</param>
    /// <param name="rootIndex">The batch's root node, a struct for a tabular file.</param>
    /// <param name="rows">The batch's row count.</param>
    /// <param name="destination">Receives one <see cref="Trilean"/> state per row.</param>
    /// <exception cref="ArgumentException">A field path names nothing in the batch's schema.</exception>
    /// <exception cref="NotSupportedException">A column's type is not one the filter supports.</exception>
    internal void Evaluate(CanonicalArena arena, int rootIndex, int rows, Span<byte> destination)
    {
        if (_conjuncts is not null)
        {
            EvaluateConjuncts(arena, rootIndex, rows, destination);
            return;
        }

        Evaluate(_filter, arena, rootIndex, rows, default, destination, 0);
    }

    /// <summary>
    /// Evaluates this evaluator's filter over the one column it reads, decoded on its own rather
    /// than as the field of a struct: every field the filter names is that column.
    /// </summary>
    /// <param name="arena">The arena holding the column.</param>
    /// <param name="column">The column's node.</param>
    /// <param name="rows">The column's row count.</param>
    /// <param name="destination">Receives one <see cref="Trilean"/> state per row.</param>
    /// <remarks>
    /// A struct of the one column would need a dtype of its own, derived per scan in the scan's
    /// dtype arena, whose first struct node makes it allocate its field tables.
    /// </remarks>
    internal void EvaluateColumn(CanonicalArena arena, int column, int rows, Span<byte> destination)
    {
        if (_conjuncts is not null)
        {
            EvaluateConjuncts(arena, ~column, rows, destination);
            return;
        }

        Evaluate(_filter, arena, ~column, rows, default, destination, 0);
    }

    /// <summary>
    /// Judges the filter's conjuncts in their order (<see cref="Reorder"/>): the first over every row, each next over the
    /// rows the ones before left open, alone when they are few enough, as a conjunction's right side is; none once every
    /// row is ruled out. Notes the share each one ruled out, and orders them again for the next batch.
    /// </summary>
    private void EvaluateConjuncts(CanonicalArena arena, int rootIndex, int rows, Span<byte> destination)
    {
        VortexExpr[] conjuncts = _conjuncts!;
        long order = Atomic.Read(ref _order);
        int first = (int)(order & 15);
        Evaluate(conjuncts[first], arena, rootIndex, rows, default, destination, 1);
        int evaluated = destination.Length;
        int ruledOut = destination.Count(Trilean.False);
        Observe(first, ruledOut, evaluated);
        AndFrom(1, conjuncts, order, arena, rootIndex, rows, destination, ruledOut);
        Reorder();
    }

    /// <summary>
    /// The conjunction of <paramref name="destination"/>, a state a row that another filter gave, with this filter's: judged for the
    /// rows it leaves open alone when they are few. For a batch whose columns are <see cref="Evaluate(CanonicalArena, int, int, Span{byte})"/>'s,
    /// or <see cref="EvaluateColumn"/>'s when <paramref name="alone"/>.
    /// </summary>
    internal void And(CanonicalArena arena, int rootIndex, int rows, bool alone, Span<byte> destination)
    {
        int root = alone ? ~rootIndex : rootIndex;
        int ruledOut = destination.Count(Trilean.False);
        if (_conjuncts is { } conjuncts)
        {
            AndFrom(0, conjuncts, Atomic.Read(ref _order), arena, root, rows, destination, ruledOut);
            Reorder();
            return;
        }

        AndFrom(0, _single ??= [_filter], order: 0, arena, root, rows, destination, ruledOut);
    }

    // The filter as the one conjunct it is, for a filter that is no conjunction.
    private VortexExpr[]? _single;

    // The filter's steps, looked for by the first lane that judges a split: the lanes race on it, and make the same twice at most.
    // Here rather than in the scan, which weighs nothing more without a filter.
    private FilterSteps? _steps;
    private bool _stepsKnown;

    /// <summary>The two steps the filter is judged in over the file of <paramref name="tree"/>, the scan's; null when it is judged at once.</summary>
    internal FilterSteps? StepsOver(LayoutTree tree)
    {
        if (!Volatile.Read(ref _stepsKnown))
        {
            _steps = FilterSteps.For(_filter, tree);
            Volatile.Write(ref _stepsKnown, true);
        }

        return _steps;
    }

    /// <summary>The conjuncts from <paramref name="from"/> on in <paramref name="order"/>, over the rows those before left open, <paramref name="ruledOut"/> being closed.</summary>
    private void AndFrom(
        int from, VortexExpr[] conjuncts, long order, CanonicalArena arena, int rootIndex, int rows, Span<byte> destination, int ruledOut)
    {
        int evaluated = destination.Length;
        Block<byte> right = default;
        try
        {
            for (int place = from; place < conjuncts.Length; place++)
            {
                int next = (int)((order >> (4 * place)) & 15);
                int few = evaluated / (Costly(conjuncts[next]) ? CostlyOpenDivisor : CheapOpenDivisor);

                // The rows left open, counted already: the first conjunct's by its count of false states, each next's by
                // the conjunction that counts them as it combines. Counted again here, they took a pass over every state
                // when few were open, the case a selective first conjunct makes.
                int open = evaluated - ruledOut;
                if (open == 0)
                {
                    break;
                }

                Blocks.Ensure(ref right, evaluated);
                Span<byte> other = right.AsSpan(0, evaluated);
                if (open <= few)
                {
                    EvaluateOpen(conjuncts[next], arena, rootIndex, rows, default, destination, Trilean.False, open, other, 1);
                }
                else
                {
                    Evaluate(conjuncts[next], arena, rootIndex, rows, default, other, 2);
                }

                int now = Trilean.AndCountingFalse(destination, other);
                Observe(next, now - ruledOut, evaluated - ruledOut);
                ruledOut = now;
            }
        }
        finally
        {
            Blocks.Return(right);
        }
    }

    /// <summary>Notes that conjunct <paramref name="conjunct"/>, judged over <paramref name="judged"/> open rows, ruled out <paramref name="ruledOut"/> of them.</summary>
    private void Observe(int conjunct, int ruledOut, int judged)
    {
        if (judged > 0 && _shares is not null)
        {
            int share = (int)(ruledOut * 1_000L / judged);
            int held = _shares[conjunct];
            _shares[conjunct] = held < 0 ? share : ((held * 7) + share) / 8;
        }
    }

    /// <summary>
    /// Orders the conjuncts by what judging one costs a row it rules out, the least first: its price over the share it rules
    /// out, ties in the order written.
    /// </summary>
    private void Reorder()
    {
        int count = _conjuncts!.Length;
        Span<int> ranked = stackalloc int[MostConjuncts];
        Span<long> prices = stackalloc long[MostConjuncts];
        Span<long> shares = stackalloc long[MostConjuncts];
        for (int c = 0; c < count; c++)
        {
            prices[c] = _prices![c];
            int share = _shares![c];
            shares[c] = Math.Max(share < 0 ? 500 : share, LeastShare);
            int at = c;

            // a's price over its share comes before b's when a's price times b's share is the lesser.
            while (at > 0 && prices[c] * shares[ranked[at - 1]] < prices[ranked[at - 1]] * shares[c])
            {
                ranked[at] = ranked[at - 1];
                at--;
            }

            ranked[at] = c;
        }

        long order = 0;
        for (int place = 0; place < count; place++)
        {
            order |= (long)ranked[place] << (4 * place);
        }

        Atomic.Write(ref _order, order);
    }

    /// <summary>
    /// The hashed candidates for this <c>IN</c> against this column, built once per scan.
    /// </summary>
    /// <param name="membership">The expression node, which is what the set belongs to.</param>
    /// <param name="arena">The arena holding the decoded batch.</param>
    /// <param name="column">The resolved column.</param>
    /// <returns><see langword="null"/> when an OR of equalities is the better answer.</returns>
    /// <remarks>
    /// Keyed by the column's kind as well: a candidate above <c>i64::MaxValue</c> shares its bits
    /// with a negative value, and a float or a decimal is keyed as an integer is not, so a set built
    /// for one kind of column would answer wrongly for another. Within a scan the schema fixes it,
    /// so the rebuild is a guard rather than a cost.
    /// </remarks>
    private CandidateSet? PreparedFor(InExpr membership, CanonicalArena arena, int column)
    {
        CandidateKind kind = ComparisonKernels.CandidatesFor(arena, column);
        return kind == CandidateKind.None ? null : membership.SetFor(kind);
    }

    /// <summary>
    /// Evaluates <paramref name="filter"/> over the rows of <paramref name="selection"/>, or over every
    /// row of the batch when it is empty, one state per row evaluated into
    /// <paramref name="destination"/>.
    /// </summary>
    /// <remarks>
    /// A selection comes from a logical node whose left side left few rows open: its right side is
    /// evaluated over those rows alone, each column it reads gathered at them first.
    /// </remarks>
    private void Evaluate(
        VortexExpr filter, CanonicalArena arena, int rootIndex, int rows, ReadOnlySpan<int> selection,
        Span<byte> destination, int depth)
    {
        if (depth > MaxDepth)
        {
            throw new ArgumentException(
                $"A filter expression nests deeper than {MaxDepth} levels.", nameof(filter));
        }

        switch (filter.Kind)
        {
            case ExprKind.Comparison:
            {
                ComparisonExpr comparison = (ComparisonExpr)filter;
                int column = Column(arena, rootIndex, comparison.Field, rows, selection);
                if (!AnswerKept(filter, arena, column, destination, new Compared(comparison.Op, comparison.Value)))
                {
                    ComparisonKernels.Compare(arena, column, comparison.Op, comparison.Value, destination);
                }

                return;
            }

            case ExprKind.ColumnComparison:
            {
                ColumnComparisonExpr columns = (ColumnComparisonExpr)filter;
                int left = Column(arena, rootIndex, columns.Left, rows, selection);
                int right = Column(arena, rootIndex, columns.Right, rows, selection);
                ComparisonKernels.CompareColumns(arena, left, columns.Op, right, destination);
                return;
            }

            case ExprKind.StringMatch:
            {
                StringMatchExpr match = (StringMatchExpr)filter;
                int column = Column(arena, rootIndex, match.Field, rows, selection);
                if (!AnswerKept(filter, arena, column, destination, new Matched(match.Op, match.Pattern, match.Escape)))
                {
                    ComparisonKernels.StringMatch(
                        arena, column, match.Op, match.Pattern, match.Escape, destination);
                }

                return;
            }

            case ExprKind.ListContains:
            {
                ListContainsExpr contains = (ListContainsExpr)filter;
                int column = Column(arena, rootIndex, contains.Field, rows, selection);
                ListKernels.Contains(arena, column, contains.Value, destination);
                return;
            }

            case ExprKind.NullCheck:
            {
                NullCheckExpr check = (NullCheckExpr)filter;
                int column = Column(arena, rootIndex, check.Field, rows, selection);
                ComparisonKernels.NullCheck(arena, column, check.IsNull, destination);
                return;
            }

            case ExprKind.In:
            {
                InExpr membership = (InExpr)filter;
                int column = Column(arena, rootIndex, membership.Field, rows, selection);
                CandidateSet? prepared = PreparedFor(membership, arena, column);
                if (AnswerKept(filter, arena, column, destination, new Member(membership.Literals, prepared)))
                {
                    return;
                }

                Block<byte> scratch = Blocks.Rent<byte>(destination.Length);
                try
                {
                    ComparisonKernels.In(arena, column, membership.Literals, destination, scratch, prepared);
                }
                finally
                {
                    Blocks.Return(scratch);
                }

                return;
            }

            case ExprKind.Not:
                Evaluate(((NotExpr)filter).Operand, arena, rootIndex, rows, selection, destination, depth + 1);
                Trilean.Not(destination);
                return;

            case ExprKind.Logical:
                EvaluateLogical((LogicalExpr)filter, arena, rootIndex, rows, selection, destination, depth);
                return;

            case ExprKind.VariantPath:
                Evaluate(((VariantFilterExpr)filter).Inner, arena, rootIndex, rows, selection, destination, depth + 1);
                return;

            case ExprKind.TupleIn:
                EvaluateTuples((TupleInExpr)filter, arena, rootIndex, rows, selection, destination);
                return;

            default:
                // A bare field or literal is not a predicate. The expression factories make this
                // unreachable from the public API; the throw keeps another node kind from being
                // evaluated as something it is not.
                throw new ArgumentException(
                    $"A filter's root must be a predicate, not a {filter.Kind}.", nameof(filter));
        }
    }

    /// <summary>
    /// Answers <paramref name="leaf"/> over a dictionary whose values are retained from the answers
    /// its values got at an earlier batch of the lane, kept in the batch's arena, or answers the
    /// values and keeps their answers there for the batches after.
    /// </summary>
    /// <returns>
    /// False when the column is not a dictionary of retained values, the batch's arena keeps
    /// nothing, or its values outnumber the rows answered so far: the kernel answers it then.
    /// </returns>
    /// <remarks>
    /// Answers already kept are spread over any number of rows, since spreading them costs a row
    /// each. Values fewer than the batch's rows are answered at once, as the kernel would; more
    /// values than that are answered once the lane has answered as many rows of the chunk one by
    /// one, so that the chunk never costs more than twice what knowing its length would have cost:
    /// a scan that filters reads batches of a zone, fewer rows than many dictionaries hold.
    /// </remarks>
    private static bool AnswerKept<TAnswer>(
        VortexExpr leaf, CanonicalArena arena, int column, Span<byte> destination, in TAnswer answer)
        where TAnswer : struct, IValuesAnswer
    {
        if (arena is not RetainingArena lane)
        {
            return false;
        }

        int storage = ComparisonKernels.Unwrap(arena, column);
        if (!EncodedAnswers.IsEncoded(arena, storage))
        {
            return false;
        }

        bool fewer = EncodedAnswers.TryValues(arena, storage, destination.Length, out int values, out int count);
        CanonicalOrigin origin = arena.OriginOf(values);
        if (!origin.IsKnown)
        {
            return false;
        }

        if (!lane.TryKept(leaf, origin, out ReadOnlySpan<byte> answers))
        {
            if (!fewer && lane.Spend(leaf, origin, destination.Length) < count)
            {
                return false;
            }

            Span<byte> into = lane.KeepFor(leaf, count);
            answer.Answer(arena, values, into);
            lane.Keep(leaf, origin);
            answers = into;
        }

        EncodedAnswers.Expand(arena, storage, answers, destination);
        return true;
    }

    /// <summary>A predicate answered over the values of a dictionary, one state per value.</summary>
    private interface IValuesAnswer
    {
        void Answer(CanonicalArena arena, int values, Span<byte> answers);
    }

    private readonly struct Compared(ComparisonOp op, FilterLiteral literal) : IValuesAnswer
    {
        public void Answer(CanonicalArena arena, int values, Span<byte> answers) =>
            ComparisonKernels.Compare(arena, values, op, literal, answers);
    }

    private readonly struct Matched(StringMatchOp op, FilterLiteral pattern, byte escape) : IValuesAnswer
    {
        public void Answer(CanonicalArena arena, int values, Span<byte> answers) =>
            ComparisonKernels.StringMatch(arena, values, op, pattern, escape, answers);
    }

    private readonly struct Member(FilterLiteral[] literals, CandidateSet? prepared) : IValuesAnswer
    {
        public void Answer(CanonicalArena arena, int values, Span<byte> answers)
        {
            Block<byte> scratch = Blocks.Rent<byte>(answers.Length);
            try
            {
                ComparisonKernels.In(arena, values, literals, answers, scratch, prepared);
            }
            finally
            {
                Blocks.Return(scratch);
            }
        }
    }

    /// <summary>
    /// The share of open rows under which a logical node's right side is evaluated over them alone,
    /// as a divisor of the rows its left side was evaluated over: a pattern, a string comparison,
    /// a list or a membership costs enough a row to gather from a fraction of the rows, a numeric
    /// comparison or a null check only from a sliver.
    /// </summary>
    private const int CostlyOpenDivisor = 2;

    /// <inheritdoc cref="CostlyOpenDivisor"/>
    private const int CheapOpenDivisor = 32;

    /// <summary>
    /// <c>left AND right</c> or <c>left OR right</c>: the right side is not evaluated when the left
    /// one decided every row, and over the rows it left open alone when they are few enough.
    /// </summary>
    private void EvaluateLogical(
        LogicalExpr logical, CanonicalArena arena, int rootIndex, int rows, ReadOnlySpan<int> selection,
        Span<byte> destination, int depth)
    {
        Evaluate(logical.Left, arena, rootIndex, rows, selection, destination, depth + 1);

        // A left side false on a row decides a conjunction there, and one true a disjunction,
        // whatever the right side says. The count reads the states a vector at a time, and stops
        // once past what the right side is evaluated over alone.
        byte decided = logical.IsAnd ? Trilean.False : Trilean.True;
        int evaluated = destination.Length;
        int few = evaluated / (Costly(logical.Right) ? CostlyOpenDivisor : CheapOpenDivisor);
        int open = OpenUpTo(destination, decided, few);
        if (open == 0)
        {
            return;
        }

        Block<byte> right = Blocks.Rent<byte>(evaluated);
        try
        {
            Span<byte> other = right;
            if (open <= few)
            {
                EvaluateOpen(logical.Right, arena, rootIndex, rows, selection, destination, decided, open, other, depth);
            }
            else
            {
                Evaluate(logical.Right, arena, rootIndex, rows, selection, other, depth + 1);
            }

            if (logical.IsAnd)
            {
                Trilean.And(destination, other);
            }
            else
            {
                Trilean.Or(destination, other);
            }
        }
        finally
        {
            Blocks.Return(right);
        }
    }

    /// <summary>
    /// Evaluates <paramref name="filter"/>, a right side, over the <paramref name="open"/> rows its
    /// left side's <paramref name="states"/> did not decide, into <paramref name="other"/> at their
    /// places; every other place gets the state that leaves the left side's decision as it is.
    /// </summary>
    private void EvaluateOpen(
        VortexExpr filter, CanonicalArena arena, int rootIndex, int rows, ReadOnlySpan<int> selection,
        ReadOnlySpan<byte> states, byte decided, int open, Span<byte> other, int depth)
    {
        // The places and the batch rows in one block, the answers in another.
        Block<int> positions = Blocks.Rent<int>(selection.IsEmpty ? open : 2 * open);
        Block<byte> answers = Blocks.Rent<byte>(open);
        try
        {
            // The open rows, found in one pass of vector compares: a search from each to the next cost a call a row, 8 % of a
            // question of one service's routes under 5xx (2026-11-08).
            Span<int> at = positions.AsSpan(0, open);
            int found = RowIndices.Except(states, decided, at);
            if (found != open)
            {
                // Short of the count, the places past those found are a pooled block's earlier bytes, which the evaluation
                // below would take for rows.
                throw new InvalidOperationException($"The filter's states hold {found} open rows of the {open} counted.");
            }

            // Where each open row is in the batch: its place itself, or the batch row the selection had
            // there when this node already evaluates a selection.
            ReadOnlySpan<int> gathered = at;
            if (!selection.IsEmpty)
            {
                Span<int> selected = positions.AsSpan(open, open);
                for (int n = 0; n < open; n++)
                {
                    selected[n] = selection[at[n]];
                }

                gathered = selected;
            }

            Span<byte> answered = answers;
            Evaluate(filter, arena, rootIndex, rows, gathered, answered, depth + 1);

            other.Fill(decided == Trilean.False ? Trilean.True : Trilean.False);
            for (int n = 0; n < open; n++)
            {
                other[at[n]] = answered[n];
            }
        }
        finally
        {
            Blocks.Return(positions);
            Blocks.Return(answers);
        }
    }

    /// <summary>
    /// How many of <paramref name="states"/> are not <paramref name="decided"/>: exactly when they are
    /// <paramref name="limit"/> or fewer, and some number past it otherwise. The count stops at the
    /// stretch of states that takes it past, or at one whose share of open states, carried over
    /// every state, would take it twice past: a right side evaluated over every row is what the
    /// evaluation did before, so stopping early on a share that misleads costs nothing it had.
    /// </summary>
    /// <remarks>
    /// The stretches start short and double, so that a batch the left side left mostly open, which
    /// the right side is evaluated over whole, pays for a few vectors of states rather than a stretch.
    /// </remarks>
    private static int OpenUpTo(ReadOnlySpan<byte> states, byte decided, int limit)
    {
        const int FirstStretch = 64;
        const int Stretch = 512;
        int open = 0;
        int start = 0;
        for (int length = FirstStretch; start < states.Length; length = Math.Min(2 * length, Stretch))
        {
            ReadOnlySpan<byte> stretch = states.Slice(start, Math.Min(length, states.Length - start));
            open += stretch.Length - stretch.Count(decided);
            start += stretch.Length;
            if (open > limit || (long)open * states.Length > 2L * limit * start)
            {
                return Math.Max(open, limit + 1);
            }
        }

        return open;
    }

    /// <summary>The columns of a tuple whose scratch <see cref="EvaluateTuples"/> keeps on the stack.</summary>
    private const int StackArity = 64;

    /// <summary>
    /// Answers whether each row's values of <paramref name="tuples"/>' columns are one of its tuples: by the tuples' set,
    /// built once for the kinds of the columns' storage, encoded columns materialized; with no set for a kind, a list, a
    /// boolean, a wide decimal, as the <c>OR</c> of each tuple's <c>AND</c> of equalities.
    /// </summary>
    private static void EvaluateTuples(
        TupleInExpr tuples, CanonicalArena arena, int rootIndex, int rows, ReadOnlySpan<int> selection, Span<byte> destination)
    {
        // On the stack for a tuple of a few columns, a block of the pool past them: the filter's, of any arity.
        int arity = tuples.Arity;
        using Scratch<int> nodeScratch = new Scratch<int>(arity, stackalloc int[StackArity]);
        using Scratch<int> columnScratch = new Scratch<int>(arity, stackalloc int[StackArity]);
        using Scratch<CandidateKind> kindScratch = new Scratch<CandidateKind>(arity, stackalloc CandidateKind[StackArity]);
        Span<int> nodes = nodeScratch.Span;
        Span<int> columns = columnScratch.Span;
        Span<CandidateKind> kinds = kindScratch.Span;
        for (int column = 0; column < arity; column++)
        {
            nodes[column] = Column(arena, rootIndex, tuples.Fields[column], rows, selection);
            int storage = ComparisonKernels.Unwrap(arena, nodes[column]);
            if (EncodedAnswers.IsEncoded(arena, storage))
            {
                storage = arena.MaterializeEncoded(storage);
            }

            columns[column] = storage;
            kinds[column] = ComparisonKernels.CandidatesFor(arena, storage);
        }

        if (tuples.SetFor(kinds) is { } set)
        {
            set.Apply(arena, columns, destination);
            return;
        }

        Block<byte> rented = Blocks.Rent<byte>(destination.Length * 2);
        try
        {
            Span<byte> tuple = rented.AsSpan(0, destination.Length);
            Span<byte> value = rented.AsSpan(destination.Length, destination.Length);
            Trilean.Fill(destination, Trilean.False);
            for (int t = 0; t < tuples.Count; t++)
            {
                ReadOnlySpan<FilterLiteral> values = tuples.Tuple(t);
                Trilean.Fill(tuple, Trilean.True);
                for (int column = 0; column < arity; column++)
                {
                    ComparisonKernels.Compare(arena, nodes[column], ComparisonOp.Equal, values[column], value);
                    Trilean.And(tuple, value);
                }

                Trilean.Or(destination, tuple);
            }
        }
        finally
        {
            Blocks.Return(rented);
        }
    }

    /// <summary>
    /// Whether <paramref name="filter"/> reads bytes, lists or a set of candidates, whose cost a row
    /// is what makes evaluating it over a gathered part of the rows pay.
    /// </summary>
    private static bool Costly(VortexExpr filter) => filter.Kind switch
    {
        ExprKind.StringMatch or ExprKind.ListContains or ExprKind.In or ExprKind.ColumnComparison or ExprKind.TupleIn => true,
        ExprKind.Comparison => ((ComparisonExpr)filter).Value.Kind == FilterLiteralKind.Bytes,
        ExprKind.Not => Costly(((NotExpr)filter).Operand),
        ExprKind.Logical => Costly(((LogicalExpr)filter).Left) || Costly(((LogicalExpr)filter).Right),
        _ => false,
    };

    /// <summary>
    /// The column <paramref name="field"/> names, over the rows of <paramref name="selection"/> when
    /// there is one, gathered from the batch's column at them.
    /// </summary>
    private static int Column(CanonicalArena arena, int rootIndex, FieldExpr field, int rows, ReadOnlySpan<int> selection)
    {
        int column = Resolve(arena, rootIndex, field, rows);
        return selection.IsEmpty ? column : CanonicalFilter.Apply(arena, column, selection);
    }

    /// <summary>
    /// Walks a dotted path from the batch rooted at <paramref name="rootIndex"/> to the column
    /// <paramref name="field"/> names.
    /// </summary>
    /// <param name="arena">The arena holding the decoded batch.</param>
    /// <param name="rootIndex">
    /// The batch's root node, or the complement of the one column the filter reads when it was
    /// decoded on its own.
    /// </param>
    /// <param name="field">The path.</param>
    /// <param name="rows">The batch's row count, which the column must have.</param>
    /// <returns>The column's node.</returns>
    /// <exception cref="ArgumentException">The path names nothing in the batch's schema.</exception>
    /// <remarks>
    /// Allocation-free: the segments were encoded when the expression was built, and
    /// <see cref="DType.IndexOfField(ReadOnlySpan{byte})"/> resolves interned names to handles
    /// rather than comparing strings.
    /// </remarks>
    internal static int Resolve(CanonicalArena arena, int rootIndex, FieldExpr field, int rows)
    {
        if (rootIndex < 0)
        {
            // The one column the filter reads, evaluated on its own: see EvaluateColumn.
            int only = ~rootIndex;
            if (arena.GetNode(only).Length != rows)
            {
                throw new ArgumentException(
                    $"'{field.Path}' has {arena.GetNode(only).Length} rows in a batch of {rows}.", nameof(field));
            }

            return field switch
            {
                FunctionFieldExpr alone => alone.Apply(arena, only),
                MappedFieldExpr mapped => mapped.Apply(arena, only),
                VariantFieldExpr path => path.Apply(arena, only),
                _ => only,
            };
        }

        int current = rootIndex;
        byte[][] segments = field.SegmentsUtf8;

        // A batch of states carries a path's values as a column of their own, under the path's text: read as
        // they are, with nothing left to extract.
        if (field is VariantFieldExpr carried && arena.GetNode(rootIndex) is { Kind: CanonicalKind.Struct } states
            && states.DType.IndexOfField(carried.TextUtf8) is >= 0 and int place)
        {
            int values = MaskedBy(arena, states.GetFieldIndex(place), states.Validity);
            if (arena.GetNode(values).Length != rows)
            {
                throw new ArgumentException($"'{carried.Text}' has {arena.GetNode(values).Length} rows in a batch of {rows}.", nameof(field));
            }

            return values;
        }

        for (int i = 0; i < segments.Length; i++)
        {
            // An extension can wrap a struct; unwrapping before descending is what lets a path
            // reach through one.
            current = ComparisonKernels.Unwrap(arena, current);
            CanonicalNode node = arena.GetNode(current);

            if (node.Kind != CanonicalKind.Struct)
            {
                throw new ArgumentException(
                    $"'{field.Path}' descends into a {node.Kind} column, which has no fields.",
                    nameof(field));
            }

            // A variant is held as a struct of its metadata and its value, which are not fields of
            // the schema: its fields are its values', which a path does not name.
            if (node.DType.Kind == DTypeKind.Variant)
            {
                throw new ArgumentException(
                    $"'{field.Path}' descends into a Variant column, which has no fields.",
                    nameof(field));
            }

            int index = node.DType.IndexOfField(segments[i]);
            if (index < 0)
            {
                throw new ArgumentException(
                    $"'{field.Path}' names a field the batch's schema does not have.", nameof(field));
            }

            current = MaskedBy(arena, node.GetFieldIndex(index), node.Validity);
        }

        CanonicalNode column = arena.GetNode(current);
        if (column.Length != rows)
        {
            throw new ArgumentException(
                $"'{field.Path}' has {column.Length} rows in a batch of {rows}.", nameof(field));
        }

        // A value expression reads the column through its function, applied where the block lies,
        // and a variant's path through its extraction.
        return field switch
        {
            FunctionFieldExpr function => function.Apply(arena, current),
            MappedFieldExpr mapped => mapped.Apply(arena, current),
            VariantFieldExpr path => path.Apply(arena, current),
            _ => current,
        };
    }

    /// <summary>The dtype of the validity bitmaps made here; a bitmap's own dtype is never read.</summary>
    private static readonly DType BitmapType = new DTypeArena().Bool(Nullability.NonNullable);

    /// <summary>
    /// A struct's field as a filter reads it: null wherever the struct is, whatever its own buffer
    /// holds there.
    /// </summary>
    /// <remarks>
    /// A field is read through the struct's own validity, so a filter on `person.name` cannot match
    /// a row whose `person` is null by whatever that row's field buffer happens to hold. A struct
    /// with no null costs nothing here; one with nulls re-publishes the field over the same buffers
    /// with the two validities intersected.
    /// </remarks>
    /// <param name="arena">The batch's arena.</param>
    /// <param name="child">The field's node.</param>
    /// <param name="parent">The struct's validity.</param>
    /// <returns>The field's node, or its masked re-publication.</returns>
    internal static int MaskedBy(CanonicalArena arena, int child, Validity parent)
    {
        ValidityMask outer = ValidityMask.From(arena, parent);
        if (outer.AllValid)
        {
            return child;
        }

        CanonicalNode field = arena.GetNode(child);
        CanonicalNode storage = field;
        while (storage.Kind == CanonicalKind.Extension)
        {
            storage = arena.GetNode(storage.StorageIndex);
        }

        int rows = field.Length;
        ValidityMask own = ValidityMask.From(arena, storage.Validity);
        Validity validity = Validity.AllInvalid;
        if (!outer.AllInvalid && !own.AllInvalid)
        {
            // A word of 64 rows at a time, the two bitmaps read at their offsets and and-ed, where each row tested both; each
            // byte of the bitmap written, none cleared before.
            VortexBuffer bits = arena.AllocateUninitialized(Math.Max((rows + 7) / 8, 1), 1, out Span<byte> raw);
            for (int first = 0; first < rows; first += 64)
            {
                int span = Math.Min(64, rows - first);
                ulong word = BitWords.Load(outer.Bits, outer.BitOffset + first) & BitWords.Mask(span);
                if (!own.AllValid)
                {
                    word &= BitWords.Load(own.Bits, own.BitOffset + first);
                }

                for (int b = 0; b < (span + 7) >> 3; b++)
                {
                    raw[(first >> 3) + b] = (byte)(word >> (8 * b));
                }
            }

            validity = Validity.Bitmap(arena.AddBool(BitmapType, rows, Validity.NonNullable, bits, 0));
        }

        return CanonicalRewrap.WithValidity(arena, child, field.DType, validity, rows);
    }
}
