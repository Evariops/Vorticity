using System;
using System.Collections.Generic;
using System.IO.Hashing;
using System.Runtime.InteropServices;
using Vorticity.Aggregating;
using Vorticity.Expressions;
using Vorticity.Scanning;

namespace Vorticity.Dataset;

/// <summary>
/// What keys a filter's pages in an object (<see cref="PredicatePages"/>): the text of those of its predicates the object's
/// summaries do not prove true of its every row, and the columns of the version that asks.
/// </summary>
/// <remarks>
/// The rows kept are those the predicates left keep, whatever the others say. A question about the last day, asked again a minute
/// later, has another bound of time and the same key in every object that lies inside both windows: only those a bound falls in
/// are read again. The predicates are keyed in no order, which changes nothing of what they keep.
/// </remarks>
internal sealed class PredicateKeys
{
    private readonly SummaryPruner[] _predicates;
    private readonly UInt128[] _keys;
    private readonly UInt128 _schema;

    internal PredicateKeys(VortexExpr filter, ReadOnlySpan<byte> schema)
    {
        List<VortexExpr> predicates = [];
        GroupPredicates.Conjuncts(filter, predicates);
        _predicates = [.. predicates.ConvertAll(static predicate => new SummaryPruner(predicate))];
        _keys = [.. predicates.ConvertAll(static predicate => XxHash128.HashToUInt128(MemoryMarshal.AsBytes(ExprText.Format(predicate).AsSpan())))];
        _schema = XxHash128.HashToUInt128(schema);
    }

    /// <summary>
    /// The key in an object of <paramref name="rows"/> rows whose columns <paramref name="summaries"/> sum up; 0, which keys
    /// nothing, when they prove that the filter keeps every row.
    /// </summary>
    internal UInt128 Of(IReadOnlyList<ColumnSummary> summaries, long rows)
    {
        UInt128 key = 0;
        bool isAny = false;
        for (int p = 0; p < _predicates.Length; p++)
        {
            if (!_predicates[p].MustMatch(summaries, rows))
            {
                key += _keys[p];
                isAny = true;
            }
        }

        return isAny ? key ^ _schema : 0;
    }
}
