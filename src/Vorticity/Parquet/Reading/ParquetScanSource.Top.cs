using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Aggregating;
using Vorticity.Compute;
using Vorticity.Expressions;
using Vorticity.Parquet.Metadata;
using Vorticity.Parquet.Schema;
using Vorticity.Scanning;
using Vorticity.Types;

namespace Vorticity.Parquet.Reading;

internal sealed partial class ParquetScanSource
{
    /// <summary>The pieces a top cuts a file it reads in place into at least, so that all but the first few are read under the edge those set.</summary>
    private const int TopPieces = 8;

    /// <summary>The share of the file's rows a window read late holds at most: past it, its rows lie in nearly every page, and the sort of them all costs little more.</summary>
    private const int TopShare = 8;

    /// <summary>A window of a column the file does not lie in: the column read alone, then the other columns of the batches that hold the window's rows.</summary>
    public bool ReadsTopLate(FieldExpr column, bool descending, long keep) =>
        column is not FunctionFieldExpr && keep <= file.RowCount / TopShare && Leaf(column.Path) is not null && !Ordered(column.Path, descending);

    /// <summary>
    /// The places of the best <paramref name="keep"/> rows <paramref name="spec"/> keeps in the order of
    /// <paramref name="path"/>: the file cut in pieces, those of the row groups whose statistics give the column the best
    /// bound first, read side by side, each under the edge the top holds as it starts, which the row groups' statistics and
    /// the page index prune by.
    /// </summary>
    public async ValueTask<long[]?> TopPositionsAsync(
        ScanSpec spec, string path, bool descending, long keep, ScanCounters metrics, CancellationToken cancellationToken)
    {
        if (Leaf(path) is not { } leaf || spec.Take is not null)
        {
            return null;
        }

        using QueryMemory.Lease lease = QueryMemory.For(spec, Session);
        int degree = Math.Max(1, spec.Options.DegreeOfParallelism > 0 ? spec.Options.DegreeOfParallelism : Session.Options.MaxDegreeOfParallelism);

        // One column a piece: the lanes are the pieces', none its pages'.
        spec = spec.Under(lease.Memory) with { Options = spec.Options with { DegreeOfParallelism = 1 } };
        ScanSpec column = spec with { Projection = new Layouts.FieldMaskBuilder().Include(ToolPaths.Resolve(Schema, path)).Build() };
        List<RowRange> pieces = Ranked(
            await PiecesAsync(column, Math.Max(degree, TopPieces), cancellationToken).ConfigureAwait(false) ?? [spec.Rows ?? new RowRange(0, file.RowCount)],
            leaf,
            descending);
        using TopKeep top = new TopKeep(Session, TopRows.TypeOf(this, path), descending, TopRows.Kept(keep), lease.Memory);
        Lock gate = new Lock();
        await Execution.Lanes.ForAsync(
            Session.Lanes,
            pieces.Count,
            degree,
            async (piece, token) =>
            {
                FilterLiteral? edge;
                lock (gate)
                {
                    edge = top.Edge;
                }

                ScanSpec rows = spec with { Rows = pieces[piece], Filter = TopRows.Bounded(spec.Filter, path, edge, descending) };
                await TopRows.FeedAsync(this, rows, path, top, gate, metrics, token).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);
        return top.Places(cancellationToken);
    }

    /// <summary>
    /// <paramref name="pieces"/> cut at the row groups they cross, from the best bound the statistics of <paramref name="leaf"/>
    /// give their group, those of none first: they may hold anything. Pieces of one group, or of bounds alike, in the order
    /// of the file, or from its end <paramref name="descending"/>: a column that climbs with the rows, a time, holds its
    /// greatest values last.
    /// </summary>
    private List<RowRange> Ranked(RowRange[] pieces, int leaf, bool descending)
    {
        ParquetFooter footer = file.Footer;
        ParquetColumn column = file.Compiled.Columns[leaf];
        bool decimals = ColumnBounds.IsDecimal(column);
        List<(RowRange Rows, FilterLiteral? Bound)> ranked = [];
        for (int group = 0; group < footer.RowGroups.Length; group++)
        {
            RowGroupEntry entry = footer.RowGroups[group];
            ColumnChunkMetadata chunk = footer.Chunk(group, leaf);
            ZoneBounds bounds = ColumnBounds.Of(column, chunk.Statistics, chunk.Source.Span);
            FilterLiteral? bound = descending ? bounds.HasMax ? bounds.Max : null : bounds.HasMin ? bounds.Min : null;
            foreach (RowRange piece in pieces)
            {
                RowRange rows = piece.Intersect(new RowRange(entry.FirstRow, entry.FirstRow + entry.RowCount));
                if (!rows.IsEmpty)
                {
                    ranked.Add((rows, bound));
                }
            }
        }

        ranked.Sort((left, right) =>
        {
            int order = 0;
            if (left.Bound is { } a && right.Bound is { } b)
            {
                order = ColumnBounds.TryOrder(a, b, decimals, out int compared) ? descending ? -compared : compared : 0;
            }
            else if (left.Bound is null != right.Bound is null)
            {
                order = left.Bound is null ? -1 : 1;
            }

            return order != 0 ? order : descending ? right.Rows.Start.CompareTo(left.Rows.Start) : left.Rows.Start.CompareTo(right.Rows.Start);
        });
        return ranked.ConvertAll(static piece => piece.Rows);
    }
}
