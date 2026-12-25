using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Expressions;
using Vorticity.Indexes;
using Vorticity.Types;
using Vorticity.Types.Variants;

namespace Vorticity.Dataset;

/// <summary>
/// What a filter asks of the sheets of an object's columns (<see cref="ColumnSheet"/>): an equality or a set of constants
/// on a top-level column refuted when the column's filter lacks every constant, through <c>AND</c> and <c>OR</c>, so that
/// an object whose sheets prove no row matches is passed unopened. An object that keeps where each value of the columns
/// asked lies (<see cref="ColumnLocate"/>) is judged by those indexes in place of its sheets, or by the index of its
/// partition for the values asked (<see cref="PartitionLocates"/>): exactly, and to the granules where a selected row may lie
/// (<see cref="GranuleAlgebra"/>), which a scan reads alone.
/// </summary>
internal static class SheetPruning
{
    /// <summary>The top-level columns of <paramref name="schema"/> whose sheets may refute <paramref name="filter"/>: empty for none.</summary>
    internal static List<int> Columns(VortexExpr filter, DType schema)
    {
        List<int> columns = [];
        Collect(filter, schema, columns);
        return columns;
    }

    /// <summary>
    /// The shredded keys of variant columns of <paramref name="schema"/> whose values <paramref name="filter"/>'s
    /// equalities, sets and prefixes ask, through <c>AND</c> and <c>OR</c>, each once (spec E, 3.3); empty for none.
    /// </summary>
    internal static List<(int Field, string Key, PathClass Class)> Paths(VortexExpr filter, DType schema)
    {
        List<(int Field, string Key, PathClass Class)> paths = [];
        CollectPaths(filter, schema, paths);
        return paths;
    }

    private static void CollectPaths(VortexExpr filter, DType schema, List<(int Field, string Key, PathClass Class)> paths)
    {
        switch (filter)
        {
            case ComparisonExpr { Op: ComparisonOp.Equal } equal when GranuleAlgebra.PathOf(equal.Field, schema) is { } path:
                AddPath(paths, path);
                break;
            case InExpr set when GranuleAlgebra.PathOf(set.Field, schema) is { } path:
                AddPath(paths, path);
                break;
            case StringMatchExpr { Op: StringMatchOp.StartsWith } prefix when GranuleAlgebra.PathOf(prefix.Field, schema) is { } path:
                AddPath(paths, path);
                break;
            case LogicalExpr logical:
                CollectPaths(logical.Left, schema, paths);
                CollectPaths(logical.Right, schema, paths);
                break;
            default:
                break;
        }
    }

    private static void AddPath(List<(int Field, string Key, PathClass Class)> paths, (int Field, string Key, PathClass Class) path)
    {
        foreach ((int field, string key, PathClass @class) in paths)
        {
            if (field == path.Field && @class == path.Class && string.Equals(key, path.Key, StringComparison.Ordinal))
            {
                return;
            }
        }

        paths.Add(path);
    }

    /// <summary>Whether the object <paramref name="entry"/> names keeps where the values of one of <paramref name="paths"/> lie.</summary>
    internal static bool LocatesPaths(ObjectEntry entry, List<(int Field, string Key, PathClass Class)> paths)
    {
        foreach ((int field, string key, PathClass @class) in paths)
        {
            if (entry.Contents?.PathLocateOf(field, key, @class) is not null)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Whether the sheets of columns of <paramref name="schema"/> may refute <paramref name="filter"/>, with no allocation:
    /// a conjunction when either side may be, a disjunction when both may.
    /// </summary>
    internal static bool Asks(VortexExpr filter, DType schema) =>
        filter switch
        {
            ComparisonExpr { Op: ComparisonOp.Equal } equal => Column(equal.Field, schema) is not null,
            InExpr set => Column(set.Field, schema) is not null,
            LogicalExpr { IsAnd: true } and => Asks(and.Left, schema) || Asks(and.Right, schema),
            LogicalExpr or => Asks(or.Left, schema) && Asks(or.Right, schema),
            _ => false,
        };

    /// <summary>
    /// Whether the object <paramref name="entry"/> names keeps sheets a scan may read before it: its table of contents names
    /// sheets, and it holds the columns of <paramref name="schema"/> in their places (<see cref="DatasetSchema.Holds"/>).
    /// Whether reading them pays, the scan's rule of consultation says (<see cref="DatasetScanBuilder.ReadsSheets"/>).
    /// </summary>
    internal static bool Keeps(ObjectEntry entry, DatasetSchema schema) => entry.Contents is { Sheets.Count: > 0 } && schema.Holds(entry);

    /// <summary>
    /// What a scan reads of the object <paramref name="entry"/> names before it, under a filter that asks
    /// <paramref name="columns"/> for values: where their values lie when each keeps that index, else their sheets.
    /// </summary>
    internal static PathCosts.Cost Cost(ObjectEntry entry, List<int> columns, PathCosts costs, List<(int Field, string Key, PathClass Class)>? paths = null)
    {
        if (entry.Contents is null || (columns.Count == 0 && paths is not { Count: > 0 }))
        {
            return default;
        }

        ObjectContents contents = entry.Contents!;
        bool lies = Locates(entry, columns);
        int count = columns.Count + (paths?.Count ?? 0);
        Span<IndexSegment?> regions = count <= 16 ? stackalloc IndexSegment?[count] : new IndexSegment?[count];
        for (int i = 0; i < columns.Count; i++)
        {
            regions[i] = lies ? contents.LocateOf(columns[i]) : contents.SheetOf(columns[i]);
        }

        for (int i = 0; i < (paths?.Count ?? 0); i++)
        {
            regions[columns.Count + i] = contents.PathLocateOf(paths![i].Field, paths[i].Key, paths[i].Class);
        }

        return costs.Regions(entry.Uid, regions);
    }

    /// <summary>
    /// Whether a row <paramref name="filter"/> selects may lie in an object whose sheets <paramref name="sheetOf"/> gives
    /// by column: false only when they prove none can.
    /// </summary>
    internal static bool MayMatch(VortexExpr filter, DType schema, System.Func<int, ColumnSheet?> sheetOf) =>
        filter switch
        {
            ComparisonExpr { Op: ComparisonOp.Equal } equal when Column(equal.Field, schema) is int field && sheetOf(field) is { } sheet =>
                sheet.MayContain(equal.Value, schema.GetField(field)),
            InExpr set when Column(set.Field, schema) is int field && sheetOf(field) is { } sheet => Any(set.Literals, sheet, schema.GetField(field)),
            LogicalExpr { IsAnd: true } and => MayMatch(and.Left, schema, sheetOf) && MayMatch(and.Right, schema, sheetOf),
            LogicalExpr or => MayMatch(or.Left, schema, sheetOf) || MayMatch(or.Right, schema, sheetOf),
            _ => true,
        };

    /// <summary>
    /// The objects of <paramref name="objects"/> whose sheets do not refute <paramref name="filter"/>, over the schema of
    /// <paramref name="dataset"/>'s <paramref name="schema"/>, in their order: those <paramref name="consulted"/> says the scan
    /// reads the sheets of have them read side by side through a <see cref="SheetWindow"/>, with no open of them.
    /// </summary>
    internal static async Task<List<PositionedObject>> KeptAsync(
        VortexDataset dataset, DatasetSchema schema, List<PositionedObject> objects, VortexExpr filter, List<int> columns,
        Func<PositionedObject, bool> consulted, CancellationToken cancellationToken)
    {
        List<PositionedObject> kept = new List<PositionedObject>(objects.Count);
        SheetWindow window = new SheetWindow(dataset, schema, filter, columns, metrics: null, narrowed: null, partitions: null, paths: null, whole: true,
            dataset.Session.Options.MaxDegreeOfParallelism, cancellationToken);
        await using System.Runtime.CompilerServices.ConfiguredAsyncDisposable windowEnds = window.ConfigureAwait(false);
        for (int next = 0; next < objects.Count || window.Count > 0;)
        {
            for (; next < objects.Count && window.HasRoom; next++)
            {
                window.Begin(objects[next], consulted(objects[next]));
            }

            (PositionedObject held, bool may) = await window.NextAsync().ConfigureAwait(false);
            if (may)
            {
                kept.Add(held);
            }
        }

        return kept;
    }

    /// <summary>Whether the object <paramref name="entry"/> names keeps where the values of every column of <paramref name="columns"/> lie.</summary>
    internal static bool Locates(ObjectEntry entry, List<int> columns)
    {
        if (entry.Contents is not { Locates.Count: > 0 } contents || columns.Count == 0)
        {
            return false;
        }

        foreach (int field in columns)
        {
            if (contents.LocateOf(field) is null)
            {
                return false;
            }
        }

        return true;
    }

    private static bool Any(FilterLiteral[] literals, ColumnSheet sheet, DType dtype)
    {
        foreach (FilterLiteral literal in literals)
        {
            if (sheet.MayContain(literal, dtype))
            {
                return true;
            }
        }

        return false;
    }

    private static void Collect(VortexExpr filter, DType schema, List<int> columns)
    {
        switch (filter)
        {
            case ComparisonExpr { Op: ComparisonOp.Equal } equal when Column(equal.Field, schema) is int field:
                Add(columns, field);
                break;
            case InExpr set when Column(set.Field, schema) is int field:
                Add(columns, field);
                break;
            case LogicalExpr logical when Asks(logical, schema):
                Collect(logical.Left, schema, columns);
                Collect(logical.Right, schema, columns);
                break;
            default:
                break;
        }
    }

    private static void Add(List<int> columns, int field)
    {
        if (!columns.Contains(field))
        {
            columns.Add(field);
        }
    }

    /// <summary>The top-level column a field names, a sheet's: null for a nested field, a variant's path or a function of a column.</summary>
    private static int? Column(FieldExpr field, DType schema) =>
        field is ColumnFieldExpr && schema.Kind == DTypeKind.Struct && field.Path.IndexOf('.') < 0 && schema.IndexOfField(field.Path) is int index and >= 0
            ? index
            : null;
}
