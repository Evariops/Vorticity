using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Compute;
using Vorticity.Execution;
using Vorticity.Expressions;
using Vorticity.Types;

namespace Vorticity.Aggregating;

/// <summary>
/// The groups a blocking pass keeps on each lane when the query takes the first <c>k</c> groups of
/// an order on the key, or on a column's largest or smallest value: the <c>k</c> best groups the lane
/// has met, trimmed back to <c>k</c> once they pass one and a half times as many, by the ranking the
/// result itself uses.
/// </summary>
/// <remarks>
/// <para>
/// Exact, whatever the order the rows come in. A key dropped lies past the <c>k</c>-th best the lane
/// holds, and that one only gets better as keys come, so a key dropped never comes back into the top:
/// a group made for it again is dropped again, and the groups kept hold every one of their rows. A key
/// of the whole top has fewer than <c>k</c> better ones on its own lane, so it is kept there, and the
/// lanes' groups merged hold the whole top.
/// </para>
/// <para>
/// On a column's largest value, from the largest, or its smallest, from the smallest, a group dropped
/// held a value past the <c>k</c>-th best: made again, it
/// enters the top only with a better value than every one it held, so the rows it lost change nothing
/// of it; the query reads nothing else of its groups. Once a lane holds <c>k</c> groups, a row whose
/// value lies past the <c>k</c>-th best changes none of them, nor makes one: the lane drops it before
/// grouping it. One pass, no table of every group.
/// </para>
/// <para>
/// On anything else its groups hold, a sum or a count, only where the key is sorted (<see cref="ClosedOf"/>): a value's
/// rows lie together, so that every group of a range of rows has all of its own once the next begins, but the first and
/// the last the range met, whose rows the ranges beside it may hold. Those stay, whatever they hold, and rank against
/// none until the lanes merge; of the others, the <c>k</c> best stay. A table of every group, filled on each lane and
/// merged, was most of such a question's time, and gained nothing from more lanes.
/// </para>
/// </remarks>
internal sealed class KeyTop
{
    /// <summary>The most groups a top keeps: past it, ranking every lane's groups at each trim costs more than holding them.</summary>
    internal const long MostKept = 100_000;

    /// <summary>The most groups with no aggregate, which nothing trims.</summary>
    private const long MostMet = 1L << 28;

    private readonly AggregationQuery _query;
    private readonly GroupOrder? _order;
    private readonly int _keep;
    private readonly int _ceiling;
    private long _peak;

    // The tightest edge a lane's trim has set (TopEdge), or the ranking of its closed groups, long.MaxValue before any: a key
    // no row passes, nor group.
    private long _sharedEdge = long.MaxValue;

    // The value past which no row changes the top, the tightest any lane's trim has set, for the reads about to start.
    private readonly Lock _gate = new Lock();
    private FilterLiteral? _bound;

    // Whether the order is a column's largest value, from the largest, or its smallest, from the smallest.
    private readonly bool _extreme;

    /// <summary>
    /// The groups a top of closed groups lets come past those it keeps before it judges them, or <see cref="ClosedTimes"/>
    /// as many as it keeps: those of a short batch or two, whose table stays in a core's cache. A batch that brings more is
    /// judged whole.
    /// </summary>
    private const int ClosedAhead = 8_192;

    /// <summary>
    /// How many times the groups it keeps come before it judges them: every judging moves those kept, which twice as many
    /// halves, and past four the table leaves the cache for what is left to win.
    /// </summary>
    private const int ClosedTimes = 4;

    /// <summary>
    /// The rows after which it judges fewer: a group may hold a set of its values, of which a lane then keeps the best
    /// groups' alone.
    /// </summary>
    private const int ClosedRows = 1 << 20;

    /// <summary>
    /// The most groups a top of closed groups keeps: on several lanes, whose merge of every group it saves; on one, where it
    /// only saves the table its misses. Past them, moving the groups kept costs what it saves.
    /// </summary>
    internal const int MostClosed = 20_000;

    internal const int MostClosedAlone = 1_000;

    /// <summary>The groups it judges at a range's end, whose lane may read no other: those the merge would take in.</summary>
    private const int ClosedAtEnd = 1_024;

    private KeyTop(AggregationQuery query, GroupOrder? order, int keep, bool extreme, bool closed = false)
    {
        _query = query;
        _order = order;
        _keep = keep;
        _ceiling = keep + ((keep + 1) / 2);
        _extreme = extreme;
        Descending = order is { } ordered && ordered.Keys[0].Descending;
        Closed = closed;
        _narrows = !extreme && !closed && order is not null && query.Keys.Length == 1 && order.Keys.Length == 1;
    }

    /// <summary>
    /// Whether the top keeps the groups first met, for a window with no order before it: exact on one
    /// lane alone, since lanes would each keep groups the others drop.
    /// </summary>
    internal bool FirstMet => _order is null;

    /// <summary>Whether the groups first met are all there is to know: their query computes nothing over their rows.</summary>
    internal bool EndsRead => FirstMet && _query.Plan.Aggregates.Length == 0;

    /// <summary>The groups the top keeps.</summary>
    internal int Kept => _keep;

    /// <summary>Whether the top ranks the groups of a sorted key that have every one of their rows (<see cref="ClosedOf"/>).</summary>
    internal bool Closed { get; }

    // Whether the order is the one key's alone, which a lane's frontier compares a row's key to.
    private readonly bool _narrows;

    /// <summary>Whether the order's first column, the one a frontier compares to, goes from the greatest down.</summary>
    internal bool Descending { get; }

    /// <summary>The groups the lanes held at most, summed: what the pass held at once at worst.</summary>
    internal long Peak => Atomic.Read(ref _peak);

    /// <summary>
    /// The tightest edge any lane's trim has set on a column's extreme, which narrows the rows of every
    /// lane; null before a lane held <c>k</c> groups.
    /// </summary>
    /// <remarks>
    /// A lane that holds <c>k</c> groups whose values reach an edge holds <c>k</c> distinct keys whose
    /// values, over every lane together, reach it as well, since a key's extreme only gets better as its
    /// rows come. A row past the edge, on whichever lane, then changes no group of the top: were it its
    /// key's best, <c>k</c> keys would beat that key. So every lane drops what the best of them drops,
    /// where each, waiting for its own <c>k</c> groups, would keep, on 32 lanes, most of its rows.
    /// </remarks>
    internal long? SharedEdge
    {
        get
        {
            // A row says nothing of what its group will hold, but on an extreme.
            long edge = Closed ? long.MaxValue : Atomic.Read(ref _sharedEdge);
            return edge == long.MaxValue ? null : edge;
        }
    }

    /// <summary>
    /// The top of <paramref name="query"/>, or null: its first operator orders the groups on their key
    /// alone, or on a column's extreme alone (<see cref="Extreme"/>), and the windows that follow it at
    /// once, the result's own after them when nothing else comes, reach no further than its first
    /// <see cref="MostKept"/> groups. Anything else first, a filter on the groups, could take groups out
    /// of the top the trims kept.
    /// </summary>
    internal static KeyTop? Of(AggregationQuery query)
    {
        GroupOperator[] operators = query.Operators;
        if (!query.Plan.Grouped || operators.Length == 0 || operators[0] is not GroupOrder order)
        {
            return null;
        }

        bool extreme = Extreme(query, order);
        foreach (OrderKey key in order.Keys)
        {
            if (key.Field.Component < 0 && !extreme)
            {
                return null;
            }
        }

        long reach = Reach(query, 1);
        return reach is > 0 and <= MostKept ? new KeyTop(query, order, (int)reach, extreme) : null;
    }

    /// <summary>
    /// The top of <paramref name="query"/> over a file whose one key the statistics say is sorted, on an order of what its
    /// groups hold, or null. Filters on the groups may come before the order: a group with every one of its rows passes
    /// them or never will.
    /// </summary>
    /// <remarks>
    /// Not on a custom aggregate, whose answer the caller's own code gives once a group; nor where the order or a filter
    /// before it reads a chosen row's columns, or a growth, neither known before the pass is over.
    /// </remarks>
    internal static KeyTop? ClosedOf(AggregationQuery query, ScanSource source)
    {
        GroupOperator[] operators = query.Operators;
        AggregationPlan plan = query.Plan;
        int at = Array.FindIndex(operators, static op => op is not GroupFilter);
        if (at < 0 || operators[at] is not GroupOrder order || plan.Keys.Length != 1 || plan.HoldsGroups || query.Exports || GroupSelection.ChosenReader(operators) <= at
            || Array.Exists(plan.Aggregates, static aggregate => aggregate.Kind == AggregateKind.Custom)
            || source is not FileScanSource || !AggregationEngine.IsSorted(source, plan.Keys[0]))
        {
            return null;
        }

        long reach = Reach(query, at + 1);
        return reach is > 0 and <= MostClosed ? new KeyTop(query, order, (int)reach, extreme: false, closed: true) : null;
    }

    /// <summary>
    /// The groups of an order the windows at once after it can reach, from operator <paramref name="first"/> on, the
    /// result's own after them when nothing else comes: each passes over its skip from where the one before it starts, and
    /// keeps its take from there.
    /// </summary>
    private static long Reach(AggregationQuery query, int first)
    {
        GroupOperator[] operators = query.Operators;
        long start = 0;
        long reach = long.MaxValue;
        int o = first;
        for (; o < operators.Length && operators[o] is GroupWindow window; o++)
        {
            (start, reach) = Narrowed(start, reach, window.Skip, window.Take);
        }

        return o == operators.Length ? Narrowed(start, reach, query.Skip, query.Take).Reach : reach;
    }

    /// <summary>
    /// Whether <paramref name="order"/> is an integer column's largest value of each group alone, from
    /// the largest, or its smallest, from the smallest, and the query reads nothing else of its groups —
    /// no other aggregate, no chosen row — but their key. A group's extreme
    /// then only gets better as its rows come, a null last whichever the direction; a float's would not,
    /// its NaN first from the largest and passed over once a number comes.
    /// </summary>
    private static bool Extreme(AggregationQuery query, GroupOrder order)
    {
        AggregationPlan plan = query.Plan;
        if (!plan.TopOnExtremes || order.Keys.Length != 1 || plan.Aggregates.Length != 1 || plan.Chosen.Length > 0)
        {
            return false;
        }

        OrderKey key = order.Keys[0];
        return key.Field.Result is IAggregateNode node
            && node.Identity.Equals(plan.Aggregates[0].Identity)
            && node.Input is { Kind: StorageKind.Primitive, PType: PType.I8 or PType.I16 or PType.I32 or PType.I64 or PType.U8 or PType.U16 or PType.U32 or PType.U64 }
            && (node.Kind == AggregateKind.Max ? key.Descending : node.Kind == AggregateKind.Min && !key.Descending);
    }

    /// <summary>
    /// The top of <paramref name="query"/> that keeps the groups first met, or null: windows open the
    /// operators, or the result's own closes none, and reach no further than <see cref="MostKept"/>
    /// groups, which come in no order promised. On one lane, a group made once the top is full is
    /// dropped, again whenever its key comes back, and those kept hold every one of their rows. With no aggregate
    /// there is nothing to read of them once they are met: any number of them, and the read ends with the last.
    /// </summary>
    internal static KeyTop? FirstOf(AggregationQuery query)
    {
        GroupOperator[] operators = query.Operators;
        if (!query.Plan.Grouped || (operators.Length > 0 && operators[0] is not GroupWindow))
        {
            return null;
        }

        long reach = Reach(query, 0);
        return reach > 0 && reach <= (query.Plan.Aggregates.Length == 0 ? MostMet : MostKept) ? new KeyTop(query, null, (int)reach, extreme: false) : null;
    }

    /// <summary>A window of <paramref name="skip"/> and <paramref name="take"/> over the groups from <paramref name="start"/> on, of which those before <paramref name="reach"/> are left.</summary>
    internal static (long Start, long Reach) Narrowed(long start, long reach, long skip, long take)
    {
        long from = skip > long.MaxValue - start ? long.MaxValue : start + skip;
        long to = take == long.MaxValue || take > long.MaxValue - from ? long.MaxValue : from + take;
        return (from, Math.Min(reach, to));
    }

    /// <summary>
    /// Trims <paramref name="partition"/> back to its <c>k</c> best groups once it holds more than
    /// one and a half times as many, or more than <c>k</c> when <paramref name="final"/>: its pass,
    /// or a range of it, is over.
    /// </summary>
    internal void Trim(AggregationPartition partition, bool final)
    {
        GroupKeys keys = partition.Keys!;
        int count = keys.Count;
        partition.PeakGroups = Math.Max(partition.PeakGroups, count);
        if (Closed)
        {
            TrimClosed(partition, count, final);
        }
        else if (_order is null)
        {
            // The first met are the first numbered: the others go.
            if (count > (final ? _keep : _ceiling))
            {
                partition.Keep(Numbers.Upto(_keep));
                partition.HasDropped = true;
            }
        }
        else if (count > (final ? _keep : _ceiling))
        {
            // The order's scratch, a word or two of each group a trim holds, for as long as the trim lasts: no page of the table.
            Block<int> groups = Blocks.Rent<int>(count);
            try
            {
                for (int g = 0; g < count; g++)
                {
                    groups[g] = g;
                }

                AggregationOutcome outcome = new AggregationOutcome(_query.Plan, partition.Slots, keys, default);
                (Block<int> best, int keptCount) = GroupSelection.InOrder(_query, outcome, _order, groups, count, _keep, CancellationToken.None);

                // In the order they were met, as the groups of a lane are numbered; the worst kept,
                // numbered again with them, is the frontier no later row past it joins; on an extreme,
                // its value, read before the groups are numbered again.
                int worst = best[keptCount - 1];
                partition.TopEdge = _extreme && keptCount == _keep ? Edge(outcome, worst) : null;
                if (partition.TopEdge is long edge)
                {
                    Tighten(edge);
                }

                if (keptCount == _keep)
                {
                    BoundBy(_narrows ? keys.LiteralOf(worst) : partition.TopEdge is long value ? FilterLiteral.From(Descending ? ~value : value) : null);
                }

                Span<int> kept = best.AsSpan(0, keptCount);
                kept.Sort();
                partition.Keep(kept);
                partition.TopFrontier = _narrows && keptCount == _keep ? kept.BinarySearch(worst) : -1;

                Blocks.Return(best);
            }
            finally
            {
                Blocks.Return(groups);
            }
        }

        if (final)
        {
            // Each lane counts once, at its fullest, however many ranges it reads.
            Atomic.Add(ref _peak, partition.PeakGroups - partition.PeakCounted);
            partition.PeakCounted = partition.PeakGroups;
        }
    }

    /// <summary>
    /// Judges the groups <paramref name="partition"/>, of <paramref name="count"/>, met since the last time, once they are
    /// enough: of those that have every one of their rows, the filters before the order drop some, and the worst of the
    /// <c>k</c> best any lane ranked most of the others, by one comparison each. The rest stay, and rank once they pass
    /// one and a half times <c>k</c>. The groups still open stay whatever they hold: the first and the last of each range,
    /// the one the lane is at, and the null.
    /// </summary>
    private void TrimClosed(AggregationPartition partition, int count, bool final)
    {
        int judged = partition.JudgedGroups;
        int met = count - judged;
        if (met < Math.Max(final ? ClosedAtEnd : ClosedAhead, ClosedTimes * judged) && (partition.RowsSinceTrim < ClosedRows || met <= judged / 4))
        {
            return;
        }

        Block<int> groups = Blocks.Rent<int>(count);
        Block<int> best = default;
        try
        {
            AggregationOutcome outcome = new AggregationOutcome(_query.Plan, partition.Slots, partition.Keys, default);
            ReadOnlySpan<int> open = partition.OpenGroups();
            int closed = Without(open, judged, count, groups);
            closed = Reaching(outcome, groups, Passing(partition, outcome, groups, closed));
            closed += Without(open, 0, judged, groups.AsSpan(closed));
            ReadOnlySpan<int> left = groups.AsSpan(0, closed);
            if (closed > _ceiling)
            {
                (best, int ranked) = GroupSelection.InOrder(_query, outcome, _order!, groups, closed, _keep, CancellationToken.None);
                left = best.AsSpan(0, ranked);
                if (Edge(outcome, best[ranked - 1]) is long edge)
                {
                    Tighten(edge);
                }
            }

            // In the order they were met, as the groups of a lane are numbered, those still open among them.
            Span<int> stay = groups.AsSpan(0, left.Length + open.Length);
            left.CopyTo(stay);
            open.CopyTo(stay[left.Length..]);
            stay.Sort();
            partition.Judged(stay);
        }
        finally
        {
            Blocks.Return(best);
            Blocks.Return(groups);
        }
    }

    /// <summary>The groups from <paramref name="from"/> to <paramref name="to"/> but those of <paramref name="open"/>, ascending, written into <paramref name="into"/>; how many.</summary>
    private static int Without(ReadOnlySpan<int> open, int from, int to, Span<int> into)
    {
        int next = open.BinarySearch(from);
        next = next < 0 ? ~next : next;
        int written = 0;
        for (int group = from; group < to; group++)
        {
            if (next < open.Length && open[next] == group)
            {
                next++;
                continue;
            }

            into[written++] = group;
        }

        return written;
    }

    /// <summary>The first <paramref name="count"/> of <paramref name="groups"/> less those the filters before the order drop, in place; how many are left.</summary>
    private int Passing(AggregationPartition partition, AggregationOutcome outcome, Block<int> groups, int count)
    {
        GroupOperator[] operators = _query.Operators;
        for (int at = 0; count > 0 && operators[at] is GroupFilter filter; at++)
        {
            count = partition.FilterRun(_query, at, filter).Keep(outcome, groups, count, CancellationToken.None);
        }

        return count;
    }

    /// <summary>
    /// The first <paramref name="count"/> of <paramref name="groups"/> less those whose first value in the order falls short
    /// of the edge the lanes share, in place; how many are left: all of them before any lane ranked its own.
    /// </summary>
    private int Reaching(AggregationOutcome outcome, Block<int> groups, int count)
    {
        long edge = Atomic.Read(ref _sharedEdge);
        ResultColumn column = _order!.Keys[0].Field.Column(_query.Keys);
        if (edge == long.MaxValue || count == 0 || !column.ReadsOrder)
        {
            return count;
        }

        Span<int> judged = groups.AsSpan(0, count);
        ColumnOrder? order = column.OrderOf(outcome, judged, Descending);
        try
        {
            return order?.Reaching(edge, judged) ?? count;
        }
        finally
        {
            order?.Release();
        }
    }

    /// <summary>
    /// <paramref name="filter"/> with the rows left out that change nothing of the top: their key, or the value it ranks by, lies past
    /// the worst of the <c>k</c> best some lane holds. A read about to start takes it: its zones, then its rows, are judged on that
    /// column before the others are read. The filter itself while no lane holds <c>k</c> groups.
    /// </summary>
    internal VortexExpr? Bounded(VortexExpr? filter)
    {
        FilterLiteral? bound;
        lock (_gate)
        {
            bound = _bound;
        }

        if (bound is not { } edge)
        {
            return filter;
        }

        VortexExpr reaches = new ComparisonExpr(BoundColumn!, Descending ? ComparisonOp.GreaterOrEqual : ComparisonOp.LessOrEqual, edge);
        return filter is null ? reaches : Expr.And(filter, reaches);
    }

    /// <summary>The column the top bounds the rows by: its key, or the integer it ranks by; null when it is no column of the source.</summary>
    private FieldExpr? BoundColumn =>
        _narrows ? _query.Plan.Keys[0].Field as ColumnFieldExpr
        : _extreme && _query.Plan.Aggregates[0].Input is { PType: PType.I8 or PType.I16 or PType.I32 or PType.I64 } input ? input.Field as ColumnFieldExpr
        : null;

    /// <summary>Whether a read cut in ranges gains by those before it (<see cref="Bounded"/>).</summary>
    internal bool Bounds => BoundColumn is not null;

    private void BoundBy(FilterLiteral? edge)
    {
        if (edge is not { } bound || !Bounds)
        {
            return;
        }

        lock (_gate)
        {
            bool isTighter = _bound is not { } held
                || (bound.Kind == FilterLiteralKind.Unsigned ? bound.UnsignedValue.CompareTo(held.UnsignedValue) : bound.SignedValue.CompareTo(held.SignedValue)) is var order
                && (Descending ? order > 0 : order < 0);
            _bound = isTighter ? bound : _bound;
        }
    }

    /// <summary>Lowers <see cref="SharedEdge"/> to <paramref name="edge"/> when it is tighter: a smaller key reaches less.</summary>
    private void Tighten(long edge)
    {
        long shared = Atomic.Read(ref _sharedEdge);
        while (edge < shared)
        {
            long seen = Atomic.CompareExchange(ref _sharedEdge, edge, shared);
            if (seen == shared)
            {
                return;
            }

            shared = seen;
        }
    }

    /// <summary>
    /// The key of 64 bits of <paramref name="group"/>'s extreme in the order (<see cref="ValuesOrder"/>):
    /// the edge a row's value must reach to join the top; null when the value is null, or not a number
    /// read into such keys.
    /// </summary>
    private long? Edge(AggregationOutcome outcome, int group)
    {
        ResultColumn column = _order!.Keys[0].Field.Column(_query.Keys);
        if (!column.ReadsOrder)
        {
            return null;
        }

        ColumnOrder? order = column.OrderOf(outcome, [group], Descending);
        try
        {
            return order?.KeyAt(0);
        }
        finally
        {
            order?.Release();
        }
    }
}

/// <summary>
/// The rows of a batch that can still join a top on a column's largest value, from the largest, or its
/// smallest, from the smallest: those whose value reaches the edge, the key
/// of the <c>k</c>-th best a lane holds, keys of 64 bits as the order's (<see cref="ValuesOrder"/>), a
/// value's complement from the largest. A null joins no top a lane holds <c>k</c> values of.
/// </summary>
internal static class ValueFrontier
{
    /// <summary>
    /// Narrows <paramref name="selection"/> into <paramref name="narrowed"/> to the rows whose value of
    /// <paramref name="node"/>, a column of <paramref name="shape"/>, reaches <paramref name="edge"/>;
    /// false, leaving every row, when the column is not of signed integers in canonical form.
    /// </summary>
    internal static bool Narrow(CanonicalArena arena, int node, ColumnShape shape, int rows, ReadOnlySpan<ulong> selection, long edge, bool descending, Span<ulong> narrowed)
    {
        if (shape.Kind != StorageKind.Primitive || EncodedForms.EncodingOf(arena, node) != ColumnEncoding.Canonical)
        {
            return false;
        }

        return shape.PType switch
        {
            PType.I64 => Narrow<long>(arena, node, rows, selection, edge, descending, narrowed),
            PType.I32 => Narrow<int>(arena, node, rows, selection, edge, descending, narrowed),
            PType.I16 => Narrow<short>(arena, node, rows, selection, edge, descending, narrowed),
            PType.I8 => Narrow<sbyte>(arena, node, rows, selection, edge, descending, narrowed),
            _ => false,
        };
    }

    private static bool Narrow<T>(CanonicalArena arena, int node, int rows, ReadOnlySpan<ulong> selection, long edge, bool descending, Span<ulong> narrowed)
        where T : unmanaged, IBinaryInteger<T>, ISignedNumber<T>
    {
        // A primitive column is read where it lies: no scratch.
        ScratchBlock<T> scratch = default;
        ReadOnlySpan<T> values = FixedReader.Values(arena, node, StorageKind.Primitive, ref scratch, out ReadOnlySpan<ulong> validity);
        int words = (rows + 63) >> 6;
        for (int w = 0; w < words; w++)
        {
            ulong word = selection.IsEmpty ? (w < words - 1 || (rows & 63) == 0 ? ulong.MaxValue : (1UL << (rows & 63)) - 1) : selection[w];
            if (!validity.IsEmpty)
            {
                word &= validity[w];
            }

            if (word == ulong.MaxValue)
            {
                narrowed[w] = Reached(values.Slice(w << 6, 64), edge, descending);
                continue;
            }

            ulong kept = 0;
            while (word != 0)
            {
                int bit = BitOperations.TrailingZeroCount(word);
                long value = long.CreateTruncating(values[(w << 6) + bit]);
                kept |= (descending ? ~value : value) <= edge ? 1UL << bit : 0;
                word &= word - 1;
            }

            narrowed[w] = kept;
        }

        return true;
    }

    /// <summary>
    /// The bits of the 64 <paramref name="values"/> of a word every row of which is kept that reach the
    /// edge, compared in the column's own type over vectors: built a row at a time, each row waited on
    /// the one before it to set its bit, and the frontier took three quarters of a top by a column's
    /// largest value.
    /// </summary>
    private static ulong Reached<T>(ReadOnlySpan<T> values, long edge, bool descending)
        where T : unmanaged, IBinaryInteger<T>, ISignedNumber<T>
    {
        // From the largest, a value's key is its complement: at most the edge when the value is at
        // least the edge's complement. A bound past the type's range answers every value alike.
        long bound = descending ? ~edge : edge;
        long least = -1L << ((Unsafe.SizeOf<T>() * 8) - 1);
        if (bound < least)
        {
            return descending ? ulong.MaxValue : 0;
        }

        if (bound > ~least)
        {
            return descending ? 0 : ulong.MaxValue;
        }

        return ComparisonKernels.Bounded(values, T.CreateTruncating(bound), atMost: !descending);
    }
}
