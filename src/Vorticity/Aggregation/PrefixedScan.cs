using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Vorticity.Aggregating;
using Vorticity.Expressions;

namespace Vorticity;

/// <summary>The end of a list its prefixes start from, for <c>GroupByPrefixes</c>.</summary>
public enum ListEnd
{
    /// <summary>The prefixes start from the list's first element: <c>[a]</c>, <c>[a, b]</c>, <c>[a, b, c]</c>.</summary>
    First,

    /// <summary>
    /// The prefixes start from the list's last element: <c>[c]</c>, <c>[b, c]</c>, <c>[a, b, c]</c>, each delivered in the list's
    /// own order. A stack written from its leaf to its root, as a profile's is, groups by its paths from the root this way.
    /// </summary>
    Last,
}

/// <summary>
/// A scan grouped by the prefixes of a list, or of several lists walked together: every prefix of a row's list is a group
/// the row lies in, the empty one, every row's, and the whole list included. <c>scan.GroupByPrefixes(r =&gt; r.Stack,
/// ListEnd.Last).Select(g =&gt; (g.Key, g.Sum(r =&gt; r.Value), g.Ending.Sum(r =&gt; r.Value)))</c> is a flame graph: each path
/// from the root, its total and its self.
/// </summary>
/// <typeparam name="TRecord">The record the scan is typed by.</typeparam>
/// <typeparam name="TKey">The key: the symbol of one list column, or the tuple of symbols of several.</typeparam>
/// <remarks>
/// <para>
/// A group's aggregates read the rows through its prefix; <see cref="Group{TRecord, TKey}.Ending"/>'s, the rows whose lists end
/// at it. The aggregates are counts of rows and sums of integer columns, exact: a signed column's as a long, an unsigned one's
/// as an unsigned long, as a group by sums them. Without an order the groups come in no promised order.
/// </para>
/// <para>
/// The memory is a node per distinct prefix met, its element's bytes and its states: the paths of a tree. The paths the
/// session's memory does not hold go to its scratch, and come back a part of the tree at a time: the answer is the same, and
/// takes longer. A filter on groups keeps the groups it is true for, each judged on its own: a prefix whose total passes a
/// threshold keeps its parents, whose totals are larger, whatever their own.
/// </para>
/// </remarks>
public sealed class PrefixedScan<TRecord, TKey>
    where TRecord : IVortexRecord<TRecord>
{
    private readonly Scan<TRecord> _scan;
    private readonly TKey _key;
    private readonly SymNode[] _components;
    private readonly ColumnShape[] _lists;
    private readonly ListEnd _end;
    private readonly VortexExpr? _filter;
    private readonly ResultFieldExpr[] _fields;
    private readonly PrefixOrder? _order;
    private readonly long _skip;
    private readonly long _take;

    // Whether a filter kept no group: the query delivers none.
    private readonly bool _none;

    internal PrefixedScan(Scan<TRecord> scan, TKey key, SymNode[] components, ListEnd end)
        : this(scan, key, components, Shapes(components), end, null, [], null, 0, long.MaxValue, none: false)
    {
    }

    private PrefixedScan(
        Scan<TRecord> scan, TKey key, SymNode[] components, ColumnShape[] lists, ListEnd end, VortexExpr? filter, ResultFieldExpr[] fields, PrefixOrder? order,
        long skip, long take, bool none)
    {
        _scan = scan;
        _key = key;
        _components = components;
        _lists = lists;
        _end = end;
        _filter = filter;
        _fields = fields;
        _order = order;
        _skip = skip;
        _take = take;
        _none = none;
    }

    /// <summary>
    /// Keeps the groups <paramref name="predicate"/> is true for, comparing their aggregates: <c>Where(g =&gt; g.Sum(r =&gt; r.Value) &gt;= floor)</c>.
    /// Two of them keep the groups both keep, and an order before it keeps its order.
    /// </summary>
    /// <param name="predicate">A lambda over the group, comparing its aggregates; run once, now.</param>
    /// <returns>The groups kept.</returns>
    /// <exception cref="InvalidOperationException">The predicate compares a column of the rows or the key, or follows a <c>Skip</c> or a <c>Take</c>.</exception>
    public PrefixedScan<TRecord, TKey> Where(Func<Group<TRecord, TKey>, Predicate> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        Unwindowed(nameof(Where));
        Predicate kept = predicate(Group());
        if (kept.IsAll)
        {
            return this;
        }

        if (kept.IsNone)
        {
            return new PrefixedScan<TRecord, TKey>(_scan, _key, _components, _lists, _end, _filter, _fields, _order, _skip, _take, none: true);
        }

        VortexExpr node = kept.Node!;
        List<FieldExpr> fields = [];
        GroupPredicates.Fields(node, fields);
        List<ResultFieldExpr> read = [.. _fields];
        foreach (FieldExpr field in fields)
        {
            if (field is not ResultFieldExpr { Result: not null } result)
            {
                throw new InvalidOperationException(
                    $"'{field.Path}' is not an aggregate of the group: a filter on prefix groups compares their aggregates.");
            }

            if (!read.Exists(known => known.Path == result.Path))
            {
                read.Add(result);
            }
        }

        VortexExpr filter = _filter is null ? node : Expr.Logical(true, _filter, node);
        return new PrefixedScan<TRecord, TKey>(_scan, _key, _components, _lists, _end, filter, [.. read], _order, _skip, _take, _none);
    }

    /// <summary>
    /// The groups in the ascending order of an aggregate, ties broken by depth, a prefix before what it starts, then by a hash
    /// of the path: the same order at every degree.
    /// </summary>
    /// <param name="key">A lambda over the group, returning an aggregate it answers.</param>
    /// <returns>The groups in order.</returns>
    /// <exception cref="InvalidOperationException">The scan is in an order already, or windowed, or the lambda returns no aggregate.</exception>
    public PrefixedScan<TRecord, TKey> OrderBy(Func<Group<TRecord, TKey>, Sym<long>> key) => Ordered(key, descending: false);

    /// <summary>The groups in the descending order of an aggregate: <c>OrderByDescending(g =&gt; g.Sum(r =&gt; r.Value)).Take(100)</c>, the heaviest paths.</summary>
    /// <param name="key">A lambda over the group, returning an aggregate it answers.</param>
    /// <returns>The groups in order.</returns>
    /// <exception cref="InvalidOperationException">The scan is in an order already, or windowed, or the lambda returns no aggregate.</exception>
    public PrefixedScan<TRecord, TKey> OrderByDescending(Func<Group<TRecord, TKey>, Sym<long>> key) => Ordered(key, descending: true);

    /// <summary>The groups past the first <paramref name="count"/>, in the order they come at this point.</summary>
    /// <param name="count">The groups to pass over.</param>
    /// <returns>The groups kept.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="count"/> is negative.</exception>
    public PrefixedScan<TRecord, TKey> Skip(int count)
    {
        (long skip, long take) = ResultQuery.Within(_skip, _take, count, long.MaxValue);
        return new PrefixedScan<TRecord, TKey>(_scan, _key, _components, _lists, _end, _filter, _fields, _order, skip, take, _none);
    }

    /// <summary>The first <paramref name="count"/> groups, in the order they come at this point: the heaviest after an order by a total.</summary>
    /// <param name="count">The groups to keep at most.</param>
    /// <returns>The groups kept.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="count"/> is negative.</exception>
    public PrefixedScan<TRecord, TKey> Take(int count)
    {
        (long skip, long take) = ResultQuery.Within(_skip, _take, 0, count);
        return new PrefixedScan<TRecord, TKey>(_scan, _key, _components, _lists, _end, _filter, _fields, _order, skip, take, _none);
    }

    /// <summary>One result per group: <c>Select(g =&gt; g.Count())</c>.</summary>
    /// <typeparam name="T">The result's type.</typeparam>
    /// <param name="result">A lambda over the group, returning its key or an aggregate.</param>
    /// <returns>The groups' results, computed when enumerated.</returns>
    /// <exception cref="InvalidOperationException">The lambda returns a symbol that is neither a key nor an aggregate of the group.</exception>
    /// <exception cref="NotSupportedException">The aggregate is not one a prefix group answers.</exception>
    public Aggregation<T> Select<T>(Func<Group<TRecord, TKey>, Sym<T>> result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return new Aggregation<T>(Query([AggregationPlan.Result(result(Group()), _components)]));
    }

    /// <summary>
    /// Several results per group, computed in one pass and read through a record:
    /// <c>Select(g =&gt; (g.Key, g.Sum(r =&gt; r.Value), g.Ending.Sum(r =&gt; r.Value))).As&lt;Frame&gt;()</c>.
    /// </summary>
    /// <param name="results">A lambda over the group, returning a tuple of its key's lists and its aggregates.</param>
    /// <returns>The groups' results, which <see cref="Aggregation.As{TRecord}"/> reads.</returns>
    /// <exception cref="ArgumentException">An element of the tuple is not a symbol.</exception>
    /// <exception cref="InvalidOperationException">An element is neither a key nor an aggregate of the group.</exception>
    /// <exception cref="NotSupportedException">An aggregate is not one a prefix group answers.</exception>
    public Aggregation Select(Func<Group<TRecord, TKey>, ITuple> results)
    {
        ArgumentNullException.ThrowIfNull(results);
        return new Aggregation(Query(GroupedScan<TRecord, TKey>.Elements(results(Group()), _components)));
    }

    private PrefixedScan<TRecord, TKey> Ordered(Func<Group<TRecord, TKey>, Sym<long>> key, bool descending)
    {
        ArgumentNullException.ThrowIfNull(key);
        Unwindowed("OrderBy");
        if (_order is not null)
        {
            throw new InvalidOperationException("A prefix scan takes one order: the ties of its aggregate are broken by depth, then by the paths.");
        }

        Sym<long> symbol = key(Group());
        if (symbol.Node is not IAggregateNode)
        {
            throw new InvalidOperationException($"'{symbol}' is not an aggregate of the group: prefix groups are ordered by an aggregate.");
        }

        PrefixOrder order = new PrefixOrder(AggregationPlan.Result(symbol, _components), descending);
        return new PrefixedScan<TRecord, TKey>(_scan, _key, _components, _lists, _end, _filter, _fields, order, _skip, _take, _none);
    }

    /// <summary>Throws when a window was taken: the filter and the order come before it.</summary>
    private void Unwindowed(string what)
    {
        if (_skip != 0 || _take != long.MaxValue)
        {
            throw new InvalidOperationException($"{what} follows a Skip or a Take of prefix groups: the window comes after the filter and the order.");
        }
    }

    private ResultQuery Query(IResultNode[] nodes) =>
        new PrefixQuery(_scan.Host, _lists, _end, nodes, _filter, _fields, _order, _skip, _none ? 0 : _take);

    private Group<TRecord, TKey> Group() => new Group<TRecord, TKey>(_scan.Binding, _key);

    private static ColumnShape[] Shapes(SymNode[] components)
    {
        ColumnShape[] lists = new ColumnShape[components.Length];
        for (int i = 0; i < components.Length; i++)
        {
            lists[i] = new ColumnShape((ColumnSym)components[i]);
        }

        return lists;
    }
}
