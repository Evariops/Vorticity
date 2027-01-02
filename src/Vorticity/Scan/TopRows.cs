using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Aggregating;
using Vorticity.Arrays;
using Vorticity.Compute;
using Vorticity.Expressions;
using Vorticity.Layouts;
using Vorticity.Paging;
using Vorticity.Scanning;
using Vorticity.Types;

namespace Vorticity;

/// <summary>
/// A window of the rows in the order of a column, read late (spec G, 2): the places of its best rows first, from the filter
/// and the column alone, then the rows at those places, sorted back by the column. What a projection ordered and bounded
/// reads from a source that says so (<see cref="IRowsCapability.ReadsTopLateAsync"/>), in place of a walk of a key source.
/// </summary>
internal static class TopRows
{
    /// <summary>
    /// The best <paramref name="keep"/> rows <paramref name="spec"/> keeps in the order it asks, in that order, each the
    /// <paramref name="columns"/> of a projection, computed before the sort: a variant read by its keys alone is no column a
    /// sort gathers, since each chunk shreds them its own way, and a key costs the sort what it weighs, not its variant.
    /// </summary>
    internal static async IAsyncEnumerable<RecordBatch> BatchesAsync(
        ScanSource source, ScanSpec spec, ProjectedColumn[] columns, long keep, ScanCounters metrics,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // One question: the places found and the rows sorted back under one memory, which the sources below take. Rows asked for by
        // their places are few already: read as they are asked for, all of them sorted.
        using WorkLease lease = new WorkLease(spec.Work, source.Session);
        ScanSpec under = spec.Under(lease.Work);
        IAsyncEnumerable<ReadOnlyMemory<long>>? places = spec.Take is null ? BestPlacesAsync(source, under, keep, metrics, cancellationToken) : null;
        await foreach (RecordBatch batch in SortedAsync(source, under, columns, places, metrics, cancellationToken).ConfigureAwait(false))
        {
            yield return batch;
        }
    }

    /// <summary>The places of the best <paramref name="keep"/> rows <paramref name="spec"/> keeps in the order it asks; nothing when it keeps none.</summary>
    private static async IAsyncEnumerable<ReadOnlyMemory<long>> BestPlacesAsync(
        ScanSource source, ScanSpec spec, long keep, ScanCounters metrics, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ScanSpec unordered = spec with { OrderPath = null, Descending = false };
        long[] places = await PlacesAsync(source, unordered, spec.OrderPath!, spec.Descending, keep, metrics, cancellationToken).ConfigureAwait(false);
        if (places.Length > 0)
        {
            yield return places;
        }
    }

    /// <summary>
    /// The rows at <paramref name="places"/>, ascending from one part of them to the next, or those <paramref name="spec"/> keeps
    /// when it is null, in the order the spec asks, a tie to the earlier place: each the <paramref name="columns"/> of a projection.
    /// In the order of their places without one. All in the memory of the spec's work.
    /// </summary>
    internal static async IAsyncEnumerable<RecordBatch> SortedAsync(
        ScanSource source, ScanSpec spec, ProjectedColumn[] columns, IAsyncEnumerable<ReadOnlyMemory<long>>? places, ScanCounters metrics,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // The columns the projection reads and the order's: sorted back by the order, a tie in the order of the places, which the
        // take brings the rows in.
        string? path = spec.OrderPath;
        FieldMaskBuilder mask = new FieldMaskBuilder().Include(spec.Projection ?? FieldMask.All);
        ScanSpec take = spec with
        {
            Projection = (path is null ? mask : mask.Include(ToolPaths.Resolve(source.Schema, path))).Build(),
            OrderPath = null,
            Descending = false,
            PositionsUnread = false,
            KeepEncodings = false,
            SinkDecodes = false,
            Analysis = null,
            Answering = null,
            Options = spec.Options with { Compact = true },
        };

        // The projection's columns, then the order's, which the sort reads and does not deliver.
        VortexField[] fields = new VortexField[columns.Length + (path is null ? 0 : 1)];
        int[] delivered = new int[columns.Length];
        string order = "order";
        for (int c = 0; c < columns.Length; c++)
        {
            fields[c] = new VortexField(columns[c].Name, columns[c].Type);
            delivered[c] = c;
            order = order.Length > columns[c].Name.Length ? order : columns[c].Name + "_";
        }

        FieldExpr? ordered = null;
        if (path is not null)
        {
            ordered = new ColumnFieldExpr(path);
            fields[^1] = new VortexField(order, TypeOf(source, path));
        }

        VortexSchema schema = VortexSchema.Create(fields);
        DType dtype = VortexTypes.ToDType(schema, new DTypeArena());
        int[] nodes = new int[fields.Length];
        IAsyncEnumerable<RecordBatch> rows = places is null ? source.Rows.BatchesAsync(take, metrics) : AtAsync(source, take, places, metrics, cancellationToken);
        if (ordered is null)
        {
            RecordBatch? current = null;
            await foreach (RecordBatch batch in rows.WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                current?.Dispose();
                current = RecordBatch.Over(batch.Arena, Row(batch), 0, current);
                yield return current;
            }

            yield break;
        }

        ExternalSort sort = new ExternalSort(source.Session, schema, [new SortKey(new ColumnFieldExpr(order), fields[^1].Type, spec.Descending)], delivered, spec.Work!, GroupBatches.Rows);
        await using (sort.ConfigureAwait(false))
        {
            await foreach (RecordBatch batch in rows.WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                await sort.AddAsync(batch.Arena, Row(batch), cancellationToken).ConfigureAwait(false);
            }

            IAsyncEnumerator<RecordBatch> sorted = sort.SortedAsync(cancellationToken);
            await using (sorted.ConfigureAwait(false))
            {
                while (await sorted.MoveNextAsync().ConfigureAwait(false))
                {
                    yield return sorted.Current;
                }
            }
        }

        int Row(RecordBatch batch)
        {
            for (int c = 0; c < columns.Length; c++)
            {
                nodes[c] = columns[c].Node(batch.Arena, batch.RootIndex, batch.RowCount, source.Session);
            }

            if (ordered is not null)
            {
                nodes[^1] = FilterEvaluator.Resolve(batch.Arena, batch.RootIndex, ordered, batch.RowCount);
            }

            return batch.Arena.AddStruct(dtype, batch.RowCount, Validity.NonNullable, nodes);
        }
    }

    /// <summary>The rows at <paramref name="places"/>, a part of them after the other.</summary>
    private static async IAsyncEnumerable<RecordBatch> AtAsync(
        ScanSource source, ScanSpec take, IAsyncEnumerable<ReadOnlyMemory<long>> places, ScanCounters metrics, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ScanSpec unfiltered = take with { Filter = null, MatchesNothing = false, Rows = null };
        await foreach (ReadOnlyMemory<long> some in places.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            await foreach (RecordBatch batch in source.Rows.BatchesAsync(unfiltered with { Take = some }, metrics).WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                yield return batch;
            }
        }
    }

    /// <summary>
    /// The places of the best <paramref name="keep"/> rows <paramref name="spec"/> keeps in the order of
    /// <paramref name="path"/>, ascending: a null last whichever the direction, a tie to the earlier place.
    /// </summary>
    internal static async ValueTask<long[]> PlacesAsync(
        ScanSource source, ScanSpec spec, string path, bool descending, long keep, ScanCounters metrics, CancellationToken cancellationToken)
    {
        using WorkLease lease = new WorkLease(spec.Work, source.Session);
        TopKeep top = new TopKeep(source.Session, TypeOf(source, path), descending, Kept(keep), lease.Work);
        await using (top.ConfigureAwait(false))
        {
            await FillAsync(source, spec.Under(lease.Work), new TopFeed(top, path, descending), metrics, cancellationToken).ConfigureAwait(false);
            return await top.PlacesAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Gives <paramref name="top"/> the rows <paramref name="spec"/> keeps of <paramref name="source"/>, as the source knows best, or by one read of the filter and the column.</summary>
    internal static async ValueTask FillAsync(ScanSource source, ScanSpec spec, TopFeed top, ScanCounters metrics, CancellationToken cancellationToken)
    {
        if (!await source.Rows.FillTopAsync(spec, top, metrics, cancellationToken).ConfigureAwait(false))
        {
            await FeedAsync(source, spec, top, metrics, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Gives <paramref name="top"/> the rows of <paramref name="lead"/>, read alone for the edge the others start under, then
    /// those of <paramref name="pieces"/>, from the best a source knows of, side by side: each under the edge the top holds as it
    /// starts, or not read at all once <paramref name="reaches"/> says that no row of it enters past that edge.
    /// </summary>
    /// <remarks>Read side by side from the first, as many pieces as lanes were read whole, under no edge.</remarks>
    internal static async ValueTask PiecesAsync(
        ScanSource source, ScanSpec spec, RowRange lead, List<RowRange> pieces, Func<RowRange, bool>? reaches, TopFeed top, int degree, ScanCounters metrics,
        CancellationToken cancellationToken)
    {
        bool requests = source.Cost is { ReadsRoundTrips: true };
        if (!requests)
        {
            // Every lane reads a piece of its own: none is left to decode a piece's next batch ahead of it.
            spec = spec with { Options = spec.Options with { Prefetch = 0 } };
        }

        await FeedAsync(source, spec with { Rows = lead }, top, metrics, cancellationToken).ConfigureAwait(false);
        await top.SettleAsync(cancellationToken).ConfigureAwait(false);
        Func<int, CancellationToken, ValueTask> read = (piece, token) =>
            reaches is null || top.Edge is null || reaches(pieces[piece])
                ? FeedAsync(source, spec with { Rows = pieces[piece] }, top, metrics, token)
                : default;

        // Over a store, the pieces wait on their requests, as many at once as it answers well; elsewhere they compute, a lane each.
        if (requests)
        {
            await Execution.Waits.ForAsync(pieces.Count, Math.Max(degree, StoreReads), read, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await Execution.Lanes.ForAsync(source.Session.Lanes, pieces.Count, degree, read, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>The pieces read at once over a store at least, whatever the degree: each waits a round trip for a few blocks.</summary>
    private const int StoreReads = 16;

    /// <summary>
    /// The rows of <paramref name="first"/>, the piece of the best rows a source knows of, to read alone (<see cref="PiecesAsync"/>):
    /// as many as a top of <paramref name="keep"/> rows sets a close edge by, in whole blocks of <paramref name="block"/>; its
    /// last ones when <paramref name="last"/>, where a column that climbs with the rows has its greatest.
    /// </summary>
    internal static RowRange Lead(RowRange first, int keep, long block, bool last)
    {
        long rows = Math.Max(LeadRows, 2L * keep);
        return last
            ? new RowRange(Math.Max(first.Start, (first.End - rows) / block * block), first.End)
            : new RowRange(first.Start, Math.Min(first.End, (first.Start + rows + block - 1) / block * block));
    }

    /// <summary><paramref name="pieces"/> without the rows of <paramref name="lead"/>, what is left of each on either side in its place.</summary>
    internal static List<RowRange> Without(IReadOnlyList<RowRange> pieces, RowRange lead)
    {
        List<RowRange> left = new List<RowRange>(pieces.Count + 1);
        foreach (RowRange piece in pieces)
        {
            RowRange before = new RowRange(piece.Start, Math.Max(piece.Start, Math.Min(piece.End, lead.Start)));
            RowRange after = new RowRange(Math.Min(piece.End, Math.Max(piece.Start, lead.End)), piece.End);
            if (!before.IsEmpty)
            {
                left.Add(before);
            }

            if (!after.IsEmpty)
            {
                left.Add(after);
            }
        }

        return left;
    }

    /// <summary>The rows read alone before the others at least (<see cref="Lead"/>).</summary>
    private const int LeadRows = 16_384;

    /// <summary>
    /// Gives <paramref name="top"/> the rows <paramref name="spec"/> keeps of <paramref name="source"/>: the column of the
    /// order read alone beside the filter, the batches whole with their selection, which number their rows; under the edge
    /// the top holds as the read starts, which the zone maps and the statistics prune by.
    /// </summary>
    internal static async ValueTask FeedAsync(ScanSource source, ScanSpec spec, TopFeed top, ScanCounters metrics, CancellationToken cancellationToken)
    {
        ScanSpec pass = spec with
        {
            Filter = top.Bounded(spec.Filter),
            Projection = new FieldMaskBuilder().Include(ToolPaths.Resolve(source.Schema, top.Path)).Build(),
            Take = null,
            PositionsUnread = false,
            KeepEncodings = false,
            SinkDecodes = false,
            Answering = null,
            Options = spec.Options with { Compact = false },
        };

        FieldExpr column = new ColumnFieldExpr(top.Path);
        await foreach (RecordBatch batch in source.Rows.BatchesAsync(pass, metrics).WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            await top.AddAsync(batch, FilterEvaluator.Resolve(batch.Arena, batch.RootIndex, column, batch.RowCount), cancellationToken).ConfigureAwait(false);

            // Its rows are in the top, and nothing it holds is waited for: where more lanes are held than there are, a read that
            // came back from a wait on one, this one goes on once it has its turn.
            await Execution.HeldLane.GiveWayAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// <paramref name="filter"/> with the rows past <paramref name="edge"/> left out: not below it descending, not above it
    /// ascending, which keeps a NaN where the order puts it, after +∞. The filter itself before the top holds its rows, or
    /// for a NaN edge, which no comparison orders.
    /// </summary>
    internal static VortexExpr? Bounded(VortexExpr? filter, string path, FilterLiteral? edge, bool descending)
    {
        if (edge is not { } bound || (bound.Kind == FilterLiteralKind.Float && double.IsNaN(bound.FloatValue)))
        {
            return filter;
        }

        VortexExpr past = Expr.Not(new ComparisonExpr(new ColumnFieldExpr(path), descending ? ComparisonOp.Less : ComparisonOp.Greater, bound));
        return filter is null ? past : Expr.And(filter, past);
    }

    /// <summary>The type of the column at <paramref name="path"/>.</summary>
    internal static VortexType TypeOf(ScanSource source, string path) => ToolPaths.TypeOf(source.Schema, path.Split('.'), path);

    /// <summary>The rows a top keeps: the window's, within what an array holds.</summary>
    internal static int Kept(long keep) => (int)Math.Clamp(keep, 1, Array.MaxLength / 4);
}
