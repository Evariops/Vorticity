using System;
using System.Collections.Generic;
using System.Threading;
using Vorticity.Compute;
using Vorticity.Expressions;
using Vorticity.Serialization.Schemas;
using Vorticity.Types;
using Vorticity.Types.Numerics;

namespace Vorticity.Scanning;

/// <summary>
/// What one column says about a whole file: a lower bound, an upper bound, and nulls. A caller that
/// keeps these can prune without opening the file again, which is what an engine over many files
/// does before it opens a scan at all.
/// </summary>
/// <param name="Path">The column, as a filter names it.</param>
/// <param name="Min">A lower bound on its values.</param>
/// <param name="HasMin">Whether <paramref name="Min"/> was recorded.</param>
/// <param name="Max">An upper bound on its values.</param>
/// <param name="HasMax">Whether <paramref name="Max"/> was recorded.</param>
/// <param name="IsExact">
/// Whether the bounds are the true extremes rather than conservative ones. False for
/// <c>vortex.bounded_min</c> / <c>vortex.bounded_max</c>, and false for any union that involved one.
/// The flag travels with the bound because a union of true extremes is itself exact, while one
/// inexact side makes the union inexact and takes the <c>min == max</c> constant shortcut off the
/// table; carrying it keeps every caller from re-deriving that, wrongly.
/// </param>
/// <param name="NullCount">How many of the rows are null.</param>
/// <param name="HasNullCount">Whether <paramref name="NullCount"/> was recorded.</param>
internal readonly record struct ColumnSummary(
    string Path,
    FilterLiteral Min,
    bool HasMin,
    FilterLiteral Max,
    bool HasMax,
    bool IsExact,
    long NullCount,
    bool HasNullCount)
{
    /// <summary>The default number of columns summarised.</summary>
    public const int DefaultLimit = 32;

    /// <summary>Whether this summary licenses nothing, so that holding it would buy nothing.</summary>
    public bool IsEmpty => !HasMin && !HasMax && !HasNullCount;
}

/// <summary>Reads a file's per-column summaries, and prunes with them.</summary>
internal static class ColumnSummaries
{
    /// <summary>The summaries of a file's first <paramref name="limit"/> top-level columns.</summary>
    /// <param name="file">An open file; no data segment is read.</param>
    /// <param name="limit">
    /// How many columns to summarise, so that the result has a bounded size whatever the schema.
    /// <see cref="ColumnSummary.DefaultLimit"/> by default.
    /// </param>
    /// <returns>The summaries, in the schema's field order; empty when the file records none.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="file"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="limit"/> is negative.</exception>
    /// <remarks>
    /// The file's statistics are shallow, one entry per top-level field, so a nested path has no
    /// bound to read and does not appear. A field whose bounds are of a kind no filter
    /// literal can hold, and one with no statistic at all, are left out for the same reason: an
    /// absent summary licenses nothing, and saying so with silence costs no bytes.
    /// </remarks>
    public static IReadOnlyList<ColumnSummary> Of(VortexFile file, int limit = ColumnSummary.DefaultLimit)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentOutOfRangeException.ThrowIfNegative(limit);
        DType schema = file.DType;
        if (!file.HasFileStatistics || schema.Kind != DTypeKind.Struct)
        {
            return [];
        }

        FileStatistics statistics = file.FileStatistics;
        int count = Math.Min(Math.Min(limit, schema.FieldCount), statistics.FieldCount);
        List<ColumnSummary> summaries = new List<ColumnSummary>(count);
        for (int index = 0; index < count; index++)
        {
            ColumnSummary summary = Read(
                schema.GetFieldName(index), statistics.GetField(index), schema.GetField(index));
            if (!summary.IsEmpty)
            {
                summaries.Add(summary);
            }
        }

        return summaries;
    }

    /// <summary>The summaries of the named columns of a file.</summary>
    /// <param name="file">An open file; no data segment is read.</param>
    /// <param name="paths">The columns, as a filter names them. Duplicates and unknown names are skipped.</param>
    /// <returns>The summaries, in the order the paths were given.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public static IReadOnlyList<ColumnSummary> Of(VortexFile file, IReadOnlyList<string> paths)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(paths);
        DType schema = file.DType;
        if (!file.HasFileStatistics || schema.Kind != DTypeKind.Struct)
        {
            return [];
        }

        FileStatistics statistics = file.FileStatistics;
        List<ColumnSummary> summaries = new List<ColumnSummary>(paths.Count);
        HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < paths.Count; i++)
        {
            string path = paths[i];
            if (path is null || !seen.Add(path) || path.Contains('.', StringComparison.Ordinal))
            {
                continue;
            }

            int index = schema.IndexOfField(path);
            if (index < 0 || index >= statistics.FieldCount)
            {
                continue;
            }

            ColumnSummary summary = Read(path, statistics.GetField(index), schema.GetField(index));
            if (!summary.IsEmpty)
            {
                summaries.Add(summary);
            }
        }

        return summaries;
    }

    /// <summary>One field's statistics as a summary, or an empty one when it records nothing usable.</summary>
    /// <param name="path">The column's path.</param>
    /// <param name="field">Its file-level statistics.</param>
    /// <param name="type">Its dtype, which says how its bounds order.</param>
    /// <remarks>
    /// A decimal's statistic is its unscaled value as little-endian bytes, which order as a number
    /// and not bytewise, and a summary does not say which of the two its bytes are. So a decimal
    /// bound is kept only as the signed integer it is when it fits one, where every comparison
    /// orders it numerically, and dropped otherwise, which prunes less and never wrongly.
    /// </remarks>
    internal static ColumnSummary Read(string path, FieldStatistics field, DType type)
    {
        FilterLiteral min = default;
        FilterLiteral max = default;
        bool isDecimal = IsDecimal(type);
        bool hasMin = field.HasMin && TryBound(field.Min, isDecimal, out min);
        bool hasMax = field.HasMax && TryBound(field.Max, isDecimal, out max);
        bool exact = (!field.HasMin || field.MinPrecision == StatPrecision.Exact)
            && (!field.HasMax || field.MaxPrecision == StatPrecision.Exact);
        bool hasNulls = field.TryGetStoredNullCount(out ulong nulls) && nulls <= long.MaxValue;
        return new ColumnSummary(
            path, min, hasMin, max, hasMax, exact, hasNulls ? (long)nulls : 0, hasNulls);
    }

    private static bool TryBound(ScalarValue value, bool isDecimal, out FilterLiteral literal)
    {
        if (FileStatisticsPruner.TryLiteral(value, isDecimal, out literal) && (!isDecimal || literal.Kind == FilterLiteralKind.Signed))
        {
            return true;
        }

        literal = default;
        return false;
    }

    /// <summary>Whether <paramref name="type"/> is a decimal, through any extension over one.</summary>
    internal static bool IsDecimal(DType type)
    {
        for (int i = 0; i < VortexLimits.MaxDTypeDepth && !type.IsDefault && type.Kind == DTypeKind.Extension; i++)
        {
            type = type.StorageType;
        }

        return !type.IsDefault && type.Kind == DTypeKind.Decimal;
    }

    /// <summary>A summary as the zone pruner's bounds over a zone of <paramref name="rows"/> rows.</summary>
    /// <param name="summary">The summary.</param>
    /// <param name="rows">The rows it covers.</param>
    internal static ZoneBounds Bounds(ColumnSummary summary, long rows) => ZoneBounds.Create(
        summary.Min,
        summary.HasMin,
        summary.Max,
        summary.HasMax,
        summary.IsExact,
        summary.HasNullCount ? Math.Min(summary.NullCount, rows) : 0,
        summary.HasNullCount);
}

/// <summary>One predicate, asked of many summarised extents.</summary>
/// <remarks>
/// A dataset asks the same question of every node of a tree and of every object a node does not
/// refute, so the parts of the question that do not change -- which columns the predicate reads --
/// are worked out once, here, instead of once per node.
/// </remarks>
internal sealed class SummaryPruner
{
    private readonly VortexExpr _filter;
    private readonly List<string> _paths = [];

    /// <summary>Prepares to ask <paramref name="filter"/> of summaries.</summary>
    /// <param name="filter">The predicate.</param>
    /// <exception cref="ArgumentNullException"><paramref name="filter"/> is null.</exception>
    public SummaryPruner(VortexExpr filter)
    {
        ArgumentNullException.ThrowIfNull(filter);
        _filter = filter;
        filter.CollectFields(_paths);
    }

    /// <summary>Whether the predicate reads any column at all; one that does not prunes nothing.</summary>
    public bool ReadsColumns => _paths.Count > 0;

    /// <summary>The columns the predicate reads, so a caller can summarise those and no others.</summary>
    internal IReadOnlyList<string> Paths => _paths;

    /// <summary>Whether a row the predicate selects can lie behind these summaries.</summary>
    /// <param name="summaries">What is known about the columns, in any order.</param>
    /// <param name="rows">How many rows the summaries cover.</param>
    /// <returns><see langword="false"/> only when the summaries prove no row can match.</returns>
    /// <remarks>
    /// The summarised extent is treated as one zone as long as itself, which is what lets the zone
    /// pruner -- the library's only three-valued pruning engine -- answer the question.
    /// A column the filter names and the summaries do not cover licenses nothing and is simply not
    /// passed on, so the answer degrades to "may match" rather than to a wrong prune.
    /// </remarks>
    public bool MayMatch(IReadOnlyList<ColumnSummary> summaries, long rows)
    {
        if (summaries is null || summaries.Count == 0 || rows <= 0 || _paths.Count == 0)
        {
            return true;
        }

        if (Pruner(summaries, rows) is not { } scratch)
        {
            return true;
        }

        bool may = scratch.Pruner.MayMatch(new RowRange(0, rows));
        Return(scratch);
        return may;
    }

    /// <summary>
    /// <see cref="MayMatch(IReadOnlyList{ColumnSummary}, long)"/> of summaries a caller holds in a buffer of its own, which
    /// a walk fills again at every node it passes rather than making a list of each.
    /// </summary>
    /// <param name="summaries">What is known about the columns, in any order.</param>
    /// <param name="rows">How many rows the summaries cover.</param>
    /// <returns><see langword="false"/> only when the summaries prove no row can match.</returns>
    public bool MayMatch(ReadOnlySpan<ColumnSummary> summaries, long rows)
    {
        if (summaries.IsEmpty || rows <= 0 || _paths.Count == 0)
        {
            return true;
        }

        Scratch scratch = Interlocked.Exchange(ref _spare, null) ?? new Scratch(_filter, _paths);
        bool may = !scratch.Set(summaries, rows) || scratch.Pruner.MayMatch(new RowRange(0, rows));
        Return(scratch);
        return may;
    }

    /// <summary>Whether the predicate selects every row behind these summaries: the dual of <see cref="MayMatch(IReadOnlyList{ColumnSummary}, long)"/>.</summary>
    /// <param name="summaries">What is known about the columns, in any order.</param>
    /// <param name="rows">How many rows the summaries cover.</param>
    /// <returns>
    /// <see langword="true"/> only when the summaries prove every row selected: bounds inside the
    /// predicate's range, and a null count proven zero on a column a comparison reads. A column the
    /// predicate reads and the summaries do not cover proves nothing, so the answer is then false.
    /// </returns>
    /// <remarks>
    /// Bounds stay valid when rows of the extent are deleted, since the survivors lie inside them,
    /// so an extent proven whole is proven whole for its live rows too.
    /// </remarks>
    public bool MustMatch(IReadOnlyList<ColumnSummary> summaries, long rows) => MustMatch(_filter, summaries, rows);

    /// <summary><see cref="MustMatch(IReadOnlyList{ColumnSummary}, long)"/> of <paramref name="part"/>, one of the predicates the filter is made of.</summary>
    internal bool MustMatch(VortexExpr part, IReadOnlyList<ColumnSummary> summaries, long rows)
    {
        if (summaries is null || rows <= 0 || _paths.Count == 0)
        {
            return false;
        }

        if (Pruner(summaries, rows) is not { } scratch)
        {
            return false;
        }

        bool must = scratch.Pruner.MustMatch(part, new RowRange(0, rows));
        Return(scratch);
        return must;
    }

    /// <summary>
    /// <see cref="MayMatch(IReadOnlyList{ColumnSummary}, long)"/> and, when a row may match, <see cref="MustMatch(IReadOnlyList{ColumnSummary}, long)"/> of the same summaries, which the pruner is set
    /// to once for both: a granule asked both questions set it twice, each column's summary looked up by name each time.
    /// </summary>
    /// <param name="summaries">What is known about the columns, in any order.</param>
    /// <param name="rows">How many rows the summaries cover.</param>
    /// <param name="must">Whether the predicate selects every row; false when none may match.</param>
    /// <returns>Whether a row the predicate selects can lie behind the summaries.</returns>
    public bool Judge(IReadOnlyList<ColumnSummary> summaries, long rows, out bool must)
    {
        must = false;
        if (summaries is null || summaries.Count == 0 || rows <= 0 || _paths.Count == 0)
        {
            return true;
        }

        if (Pruner(summaries, rows) is not { } scratch)
        {
            return true;
        }

        bool may = scratch.Pruner.MayMatch(new RowRange(0, rows));
        must = may && scratch.Pruner.MustMatch(new RowRange(0, rows));
        Return(scratch);
        return may;
    }

    // A pruner over one zone of each column the predicate reads, set to the summaries of each question and given back
    // after it: a cache of one, so that the questions asked of extents one after another, of every granule of an object,
    // make no pruner; a lane that finds it taken makes its own.
    private Scratch? _spare;

    /// <summary>
    /// The zone pruner over the summaries of the columns the predicate reads, a rented one (<see cref="Return"/>), or null
    /// when none is summarised.
    /// </summary>
    private Scratch? Pruner(IReadOnlyList<ColumnSummary> summaries, long rows)
    {
        Scratch scratch = Interlocked.Exchange(ref _spare, null) ?? new Scratch(_filter, _paths);
        if (scratch.Set(summaries, rows))
        {
            return scratch;
        }

        Return(scratch);
        return null;
    }

    private void Return(Scratch scratch) => Interlocked.CompareExchange(ref _spare, scratch, null);

    /// <summary>A zone pruner over a column of one zone for each column a predicate reads, its zones set again at each question.</summary>
    private sealed class Scratch
    {
        private readonly ZoneColumn[] _columns;

        internal Scratch(VortexExpr filter, List<string> paths)
        {
            List<ZoneColumn> columns = new List<ZoneColumn>(paths.Count);
            foreach (string path in paths)
            {
                if (!columns.Exists(column => string.Equals(column.Field.Path, path, StringComparison.Ordinal)))
                {
                    columns.Add(ZoneColumn.Single(Expr.Field(path)));
                }
            }

            _columns = [.. columns];
            Pruner = new ZonePruner(filter, _columns);
        }

        internal ZonePruner Pruner { get; }

        /// <summary>Sets each column's zone to its summary among <paramref name="summaries"/> over <paramref name="rows"/> rows, or none; false when none is summarised.</summary>
        internal bool Set(IReadOnlyList<ColumnSummary> summaries, long rows)
        {
            Clear();
            bool any = false;
            for (int i = 0; i < summaries.Count; i++)
            {
                any |= Take(summaries[i], rows);
            }

            return any;
        }

        /// <inheritdoc cref="Set(IReadOnlyList{ColumnSummary}, long)"/>
        internal bool Set(ReadOnlySpan<ColumnSummary> summaries, long rows)
        {
            Clear();
            bool any = false;
            foreach (ref readonly ColumnSummary summary in summaries)
            {
                any |= Take(summary, rows);
            }

            return any;
        }

        private void Clear()
        {
            Pruner.Forget();
            foreach (ZoneColumn column in _columns)
            {
                column.SetSingle(default, 0);
            }
        }

        /// <summary>Sets the zone of the column <paramref name="summary"/> summarises, if the predicate reads it; whether it did.</summary>
        private bool Take(in ColumnSummary summary, long rows)
        {
            if (summary.IsEmpty)
            {
                return false;
            }

            for (int c = 0; c < _columns.Length; c++)
            {
                if (string.Equals(_columns[c].Field.Path, summary.Path, StringComparison.Ordinal))
                {
                    _columns[c].SetSingle(ColumnSummaries.Bounds(summary, rows), rows);
                    return true;
                }
            }

            return false;
        }
    }
}
