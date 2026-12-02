using System;
using System.Runtime.CompilerServices;
using Vorticity.Aggregating;

namespace Vorticity;

public sealed partial class Scan<TRecord>
{
    /// <summary>Groups the rows the scan keeps by one column; the group's key is its symbol, <c>g.Key</c>.</summary>
    /// <typeparam name="T">The key column's type.</typeparam>
    /// <param name="key">The key column.</param>
    /// <returns>The grouped scan.</returns>
    /// <remarks><c>group r by r.City into g</c> in a query is this.</remarks>
    public GroupedScan<TRecord, Sym<T>> GroupBy<T>(Func<Probe<TRecord>, Sym<T>> key)
    {
        ArgumentNullException.ThrowIfNull(key);
        Sym<T> symbol = key(new Probe<TRecord>(Binding));
        return new GroupedScan<TRecord, Sym<T>>(this, symbol, [KeyComponent(symbol, 0)]);
    }

    /// <summary>
    /// Groups the rows the scan keeps by a tuple of columns, of any length: <c>r =&gt; (r.City, r.Day)</c>.
    /// The group's key is the tuple itself, under the names it was given or inferred: <c>g.Key.City</c>.
    /// </summary>
    /// <typeparam name="TKey">The tuple of the key's symbols.</typeparam>
    /// <param name="keys">The key columns.</param>
    /// <returns>The grouped scan.</returns>
    /// <exception cref="ArgumentException">A component of the tuple is not a symbol of the scan's columns.</exception>
    /// <remarks>
    /// The tuple is taken whole so that its names are the key's: an overload per arity would bind
    /// first and lose them. <c>group r by (r.City, r.Day) into g</c> in a query is this.
    /// </remarks>
    public GroupedScan<TRecord, TKey> GroupBy<TKey>(Func<Probe<TRecord>, TKey> keys)
        where TKey : struct, ITuple
    {
        ArgumentNullException.ThrowIfNull(keys);
        TKey tuple = keys(new Probe<TRecord>(Binding));
        ITuple components = tuple;
        SymNode[] nodes = new SymNode[components.Length];
        for (int i = 0; i < nodes.Length; i++)
        {
            nodes[i] = components[i] is ISymbol symbol
                ? KeyComponent(symbol, i)
                : throw new ArgumentException(
                    $"Component {i + 1} of the key is not a symbol of the scan's columns but {components[i] ?? "null"}: a key is grouped by columns, r => (r.City, r.Day).",
                    nameof(keys));
        }

        return new GroupedScan<TRecord, TKey>(this, tuple, nodes);
    }

    /// <summary>
    /// Groups the rows the scan keeps by the prefixes of a list column: each prefix of a row's list, from
    /// <paramref name="from"/>, is a group the row lies in, the empty one and the whole list included. The group's key,
    /// <c>g.Key</c>, is its prefix, delivered as a list in the list's own order.
    /// </summary>
    /// <typeparam name="T">The list's elements: text, binary or numbers.</typeparam>
    /// <param name="list">The list column.</param>
    /// <param name="from">The end of the list the prefixes start from.</param>
    /// <returns>The scan grouped by prefixes.</returns>
    /// <exception cref="ArgumentException">The key is not a list column of the scan, or its elements are neither text, binary nor numbers.</exception>
    public PrefixedScan<TRecord, Sym<ReadOnlyMemory<T>>> GroupByPrefixes<T>(Func<Probe<TRecord>, Sym<ReadOnlyMemory<T>>> list, ListEnd from = ListEnd.First)
    {
        ArgumentNullException.ThrowIfNull(list);
        Sym<ReadOnlyMemory<T>> symbol = list(new Probe<TRecord>(Binding));
        return new PrefixedScan<TRecord, Sym<ReadOnlyMemory<T>>>(this, symbol, [ListComponent(symbol, 0)], from);
    }

    /// <summary>
    /// Groups the rows the scan keeps by the prefixes of several list columns walked together, a row's lists of one length:
    /// <c>r =&gt; (r.Functions, r.Files)</c>. An element of the path is the tuple of the lists' elements of one rank, and the
    /// group's key the tuple of the lists' prefixes, under the names they were given or inferred.
    /// </summary>
    /// <typeparam name="TKey">The tuple of the lists' symbols, of two or three.</typeparam>
    /// <param name="lists">The list columns.</param>
    /// <param name="from">The end of the lists the prefixes start from.</param>
    /// <returns>The scan grouped by prefixes.</returns>
    /// <exception cref="ArgumentException">A component is not a list column of the scan, or the tuple holds more than three.</exception>
    /// <remarks>A row whose lists differ in length throws <see cref="VortexSchemaException"/> when the query runs.</remarks>
    public PrefixedScan<TRecord, TKey> GroupByPrefixes<TKey>(Func<Probe<TRecord>, TKey> lists, ListEnd from = ListEnd.First)
        where TKey : struct, ITuple
    {
        ArgumentNullException.ThrowIfNull(lists);
        TKey tuple = lists(new Probe<TRecord>(Binding));
        ITuple components = tuple;
        if (components.Length > PrefixQuery.MostLists)
        {
            throw new ArgumentException($"A prefix group's key walks {PrefixQuery.MostLists} lists at most; this one names {components.Length}.", nameof(lists));
        }

        SymNode[] nodes = new SymNode[components.Length];
        for (int i = 0; i < nodes.Length; i++)
        {
            nodes[i] = components[i] is ISymbol symbol
                ? ListComponent(symbol, i)
                : throw new ArgumentException(
                    $"Component {i + 1} of the key is not a symbol of the scan's columns but {components[i] ?? "null"}: a prefix group's key is list columns, r => (r.Functions, r.Files).",
                    nameof(lists));
        }

        return new PrefixedScan<TRecord, TKey>(this, tuple, nodes, from);
    }

    /// <summary>The node of a component of a prefix group's key, checked to be a list column of elements a path holds.</summary>
    private static SymNode ListComponent(ISymbol symbol, int index)
    {
        if (symbol.Node is not ColumnSym column)
        {
            throw new ArgumentException(
                $"Component {index + 1} of the key, '{symbol.Node}', is not a column of the scan: a prefix group's key is list columns.");
        }

        VortexType type = column.Type.NonNullable;
        VortexType? element = type.Kind == VortexTypeKind.List ? type.ElementType!.NonNullable : null;
        bool holds = element is { Kind: VortexTypeKind.Utf8 or VortexTypeKind.Binary or VortexTypeKind.Primitive };
        return holds
            ? column
            : throw new ArgumentException(
                $"'{column.Field.Path}' is {column.Type}, which a prefix group does not walk: its key is lists of text, binary or numbers.");
    }

    /// <summary>The node of a key component, checked to be a column of a type that groups.</summary>
    private static SymNode KeyComponent(ISymbol symbol, int index)
    {
        if (symbol.Node is not ColumnSym column)
        {
            throw new ArgumentException(
                $"Component {index + 1} of the key, '{symbol.Node}', is not a column of the scan: an aggregate or a group's key is a result, not a key.");
        }

        ColumnShape shape = new ColumnShape(column);
        return shape.Kind != StorageKind.Unsupported || shape.ListElement is not null ? column : throw shape.Unsupported("a group key");
    }
}
