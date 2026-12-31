using System;
using System.Collections.Generic;
using Vorticity.Aggregating;
using Vorticity.Compute;
using Vorticity.Expressions;
using Vorticity.Parquet.Metadata;

namespace Vorticity.Parquet.Reading;

/// <summary>
/// The rows of a scan, cut where what is left of its filter to judge changes: a predicate the statistics of a row group prove true of
/// its every row is judged of none, and its column is not read there for it.
/// </summary>
/// <remarks>
/// A filter is most often a period and something else, over a file written in the order of time: but for the first and the last, the
/// row groups the period leaves lie inside it.
/// </remarks>
internal static class FilterRuns
{
    /// <summary>The predicates a mask of them has a bit for.</summary>
    private const int MostPredicates = 64;

    /// <summary>The runs of a file read by requests at most, each of which begins with a wait: a read of more goes in one.</summary>
    private const int MostOverRequests = 4;

    /// <summary>
    /// The rows of <paramref name="spec"/> run by run, each with what is left of the filter there; null when the statistics prove no
    /// predicate of any row group read.
    /// </summary>
    /// <param name="file">The file.</param>
    /// <param name="spec">The scan.</param>
    /// <param name="read">The row groups it reads, those its statistics rule out left out.</param>
    /// <param name="skippedBlocks">The batches of the row groups left out that no run goes over.</param>
    internal static List<(RowRange Rows, VortexExpr? Filter)>? Of(ParquetFile file, ScanSpec spec, ReadOnlySpan<bool> read, out int skippedBlocks)
    {
        skippedBlocks = 0;
        if (spec is not { Filter: { } filter, Take: null, MatchesNothing: false, Options.UseStatistics: true })
        {
            return null;
        }

        List<VortexExpr> predicates = [];
        GroupPredicates.Conjuncts(filter, predicates);
        if (predicates.Count > MostPredicates)
        {
            return null;
        }

        FilterColumns?[] columns = new FilterColumns?[predicates.Count];
        for (int p = 0; p < columns.Length; p++)
        {
            columns[p] = FilterColumns.For(file, spec with { Filter = predicates[p] });
        }

        ReadOnlySpan<RowGroupEntry> groups = file.Footer.RowGroups;
        RowRange asked = spec.Rows ?? new RowRange(0, file.RowCount);
        List<(RowRange Rows, ulong Proven)> runs = [];
        ulong any = 0;
        bool isApart = true;
        int since = 0;
        int batchRows = ParquetBatches.RowsOf(spec);
        for (int group = 0; group < groups.Length; group++)
        {
            RowGroupEntry entry = groups[group];
            RowRange rows = asked.Intersect(new RowRange(entry.FirstRow, entry.FirstRow + entry.RowCount));
            if (rows.IsEmpty)
            {
                continue;
            }

            if (!read[group])
            {
                // Ruled out by the whole filter: a run that judges all of it goes over the group, another ends there.
                isApart = isApart || runs[^1].Proven != 0;
                since += (int)((entry.RowCount + batchRows - 1) / batchRows);
                continue;
            }

            ulong proven = 0;
            for (int p = 0; p < columns.Length; p++)
            {
                proven |= columns[p] is { } column && column.Of(group, entry.RowCount).MustMatch(new RowRange(0, entry.RowCount)) ? 1UL << p : 0;
            }

            any |= proven;
            if (!isApart && runs[^1].Proven == proven)
            {
                runs[^1] = (new RowRange(runs[^1].Rows.Start, rows.End), proven);
            }
            else
            {
                runs.Add((rows, proven));
                skippedBlocks += since;
            }

            (isApart, since) = (false, 0);
        }

        skippedBlocks += since;

        if (any == 0 || (runs.Count > MostOverRequests && !file.Reader.ReadsInPlace))
        {
            return null;
        }

        return runs.ConvertAll(run => (run.Rows, Left(predicates, run.Proven)));
    }

    /// <summary>The predicates not <paramref name="proven"/>, joined; null for none.</summary>
    private static VortexExpr? Left(List<VortexExpr> predicates, ulong proven)
    {
        VortexExpr? left = null;
        for (int p = 0; p < predicates.Count; p++)
        {
            if ((proven & (1UL << p)) == 0)
            {
                left = left is null ? predicates[p] : Expr.And(left, predicates[p]);
            }
        }

        return left;
    }
}
