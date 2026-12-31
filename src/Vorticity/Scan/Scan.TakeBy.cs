using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Vorticity.Expressions;

namespace Vorticity;

public sealed partial class Scan<TRecord>
{
    /// <summary>
    /// Delivers the first <paramref name="count"/> rows of each value of <paramref name="key"/>, in the scan's order: the last
    /// three events of each user are <c>scan.OrderByDescending(e =&gt; e.Time).TakeBy(3, e =&gt; e.User)</c>. Without an order,
    /// the first are those the file holds first.
    /// </summary>
    /// <typeparam name="TKey">The key column's type.</typeparam>
    /// <param name="count">The rows of each value at most.</param>
    /// <param name="key">The key column, a null one of its values.</param>
    /// <returns>
    /// A scan of those rows, which reads this one when its sink runs: its filter, its grouping and its <c>Take</c> apply to the
    /// rows kept.
    /// </returns>
    /// <remarks>
    /// The key and the order are read alone first, a few rows of each value kept as they come, then the other columns at those
    /// rows. The memory holds the rows kept, and what it cannot hold goes to the disk.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="count"/> is not positive.</exception>
    public Scan<TRecord> TakeBy<TKey>(int count, Func<Probe<TRecord>, Sym<TKey>> key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return TakeBy(count, [key(new Probe<TRecord>(Binding)).Column]);
    }

    /// <summary><see cref="TakeBy{TKey}(int, Func{Probe{TRecord}, Sym{TKey}})"/> of a key of several columns: <c>r =&gt; (r.City, r.Day)</c>.</summary>
    /// <param name="count">The rows of each value at most.</param>
    /// <param name="keys">The key columns.</param>
    /// <returns>A scan of those rows.</returns>
    /// <exception cref="ArgumentException">A component of the tuple is not a symbol of the scan's columns.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="count"/> is not positive.</exception>
    public Scan<TRecord> TakeBy(int count, Func<Probe<TRecord>, ITuple> keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        ITuple tuple = keys(new Probe<TRecord>(Binding)) ?? throw new ArgumentException("The key is no tuple.", nameof(keys));
        ColumnSym[] columns = new ColumnSym[tuple.Length];
        for (int i = 0; i < columns.Length; i++)
        {
            columns[i] = tuple[i] is ISymbol symbol
                ? symbol.Projected(i).Source
                : throw new ArgumentException($"Component {i + 1} of the key is not a symbol of the scan's columns but {tuple[i] ?? "null"}.", nameof(keys));
        }

        return TakeBy(count, columns);
    }

    private Scan<TRecord> TakeBy(int count, ColumnSym[] keys)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        List<IProjectionElement> elements = [];
        List<string> names = [];
        VortexSchema source = _source.Schema;
        foreach (VortexField column in Schema)
        {
            int at = source.IndexOfName(column.Name);
            elements.Add(new WholeElement(new ColumnSym(new ColumnFieldExpr([column.Name]), source[at].Type, _source.Session.Options.Extensions, Binding, at, [at])));
            names.Add(column.Name);
        }

        ProjectionQuery rows = new ProjectionQuery(Host, [.. elements], names) { By = new RowsBy(count, keys) };
        return new Scan<TRecord>(new ResultScanSource(rows), rows.Counters);
    }
}
