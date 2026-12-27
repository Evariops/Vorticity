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
using Vorticity.Scanning;
using Vorticity.Types;

namespace Vorticity;

/// <summary>
/// A window of the rows in the order of a column, read late (spec G, 2): the places of its best rows first, from the filter
/// and the column alone, then the rows at those places, sorted back by the column. What a projection ordered and bounded
/// reads from a source that says so (<see cref="IRowsCapability.ReadsTopLate"/>), in place of a walk of a key source.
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
        // One question: the places found and the rows sorted back under one memory, which the sources below take.
        using QueryMemory.Lease lease = QueryMemory.For(spec, source.Session);
        QueryMemory memory = lease.Memory;
        string path = spec.OrderPath!;
        ScanSpec unordered = spec.Under(memory) with { OrderPath = null, Descending = false };

        // Rows asked for by their places are few already: read as they are asked for, all of them sorted.
        if (spec.Take is null)
        {
            long[] places = await source.Rows.TopPositionsAsync(unordered, path, spec.Descending, keep, metrics, cancellationToken).ConfigureAwait(false)
                ?? await PlacesAsync(source, unordered, path, spec.Descending, keep, metrics, cancellationToken).ConfigureAwait(false);
            if (places.Length == 0)
            {
                yield break;
            }

            unordered = unordered with { Filter = null, MatchesNothing = false, Rows = null, Take = places };
        }

        // The rows at those places, the columns the projection reads and the order's: sorted back by the order, a tie in the
        // order of the places, which the take brings the rows in.
        FieldMask mask = new FieldMaskBuilder().Include(spec.Projection ?? FieldMask.All).Include(ToolPaths.Resolve(source.Schema, path)).Build();
        ScanSpec take = unordered with
        {
            Projection = mask,
            PositionsUnread = false,
            KeepEncodings = false,
            SinkDecodes = false,
            Analysis = null,
            Answering = null,
            Options = spec.Options with { Compact = true },
        };

        // The projection's columns, then the order's, which the sort reads and does not deliver.
        VortexField[] fields = new VortexField[columns.Length + 1];
        int[] delivered = new int[columns.Length];
        string order = "order";
        for (int c = 0; c < columns.Length; c++)
        {
            fields[c] = new VortexField(columns[c].Name, columns[c].Type);
            delivered[c] = c;
            order = order.Length > columns[c].Name.Length ? order : columns[c].Name + "_";
        }

        FieldExpr ordered = new ColumnFieldExpr(path);
        fields[^1] = new VortexField(order, TypeOf(source, path));
        VortexSchema schema = VortexSchema.Create(fields);
        DType dtype = VortexTypes.ToDType(schema, new DTypeArena());
        int[] nodes = new int[fields.Length];
        SortKey key = new SortKey(new ColumnFieldExpr(order), fields[^1].Type, spec.Descending);
        ExternalSort sort = new ExternalSort(source.Session, schema, [key], delivered, memory, GroupBatches.BatchRows);
        await using (sort.ConfigureAwait(false))
        {
            await foreach (RecordBatch batch in source.Rows.BatchesAsync(take, metrics).WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                int rows = batch.RowCount;
                for (int c = 0; c < columns.Length; c++)
                {
                    nodes[c] = columns[c].Node(batch.Arena, batch.RootIndex, rows, source.Session);
                }

                nodes[^1] = FilterEvaluator.Resolve(batch.Arena, batch.RootIndex, ordered, rows);
                await sort.AddAsync(batch.Arena, batch.Arena.AddStruct(dtype, rows, Validity.NonNullable, nodes), cancellationToken).ConfigureAwait(false);
            }

            IAsyncEnumerator<RecordBatch> sorted = await sort.SortedAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                while (await sorted.MoveNextAsync().ConfigureAwait(false))
                {
                    yield return sorted.Current;
                }
            }
            finally
            {
                await sorted.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// The places of the best <paramref name="keep"/> rows <paramref name="spec"/> keeps in the order of
    /// <paramref name="path"/>, ascending: one read of the filter and the column, its batches numbered.
    /// </summary>
    internal static async ValueTask<long[]> PlacesAsync(
        ScanSource source, ScanSpec spec, string path, bool descending, long keep, ScanCounters metrics, CancellationToken cancellationToken)
    {
        using QueryMemory.Lease lease = QueryMemory.For(spec, source.Session);
        using TopKeep top = new TopKeep(source.Session, TypeOf(source, path), descending, Kept(keep), lease.Memory);
        await FeedAsync(source, spec.Under(lease.Memory), path, top, null, metrics, cancellationToken).ConfigureAwait(false);
        return top.Places(cancellationToken);
    }

    /// <summary>
    /// Gives <paramref name="top"/> the rows <paramref name="spec"/> keeps of <paramref name="source"/>: the column of the
    /// order read alone beside the filter, the batches whole with their selection, which number their rows; each under
    /// <paramref name="gate"/>, when reads beside this one feed the same top.
    /// </summary>
    internal static async ValueTask FeedAsync(
        ScanSource source, ScanSpec spec, string path, TopKeep top, Lock? gate, ScanCounters metrics, CancellationToken cancellationToken)
    {
        ScanSpec pass = spec with
        {
            Projection = new FieldMaskBuilder().Include(ToolPaths.Resolve(source.Schema, path)).Build(),
            Take = null,
            PositionsUnread = false,
            KeepEncodings = false,
            SinkDecodes = false,
            Answering = null,
            Options = spec.Options with { Compact = false },
        };

        FieldExpr column = new ColumnFieldExpr(path);
        await foreach (RecordBatch batch in source.Rows.BatchesAsync(pass, metrics).WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            int rows = batch.RowCount;
            int node = FilterEvaluator.Resolve(batch.Arena, batch.RootIndex, column, rows);
            if (gate is null)
            {
                top.Add(batch.Arena, node, rows, batch.SelectionWords, batch.StartRow, cancellationToken);
                continue;
            }

            lock (gate)
            {
                top.Add(batch.Arena, node, rows, batch.SelectionWords, batch.StartRow, cancellationToken);
            }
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
