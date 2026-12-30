using System;
using Vorticity.Arrays;
using Vorticity.Arrays.Decoders.Canonical;
using Vorticity.Compute;
using Vorticity.Layouts;

namespace Vorticity;

/// <summary>A batch's selected rows as records.</summary>
internal static class SelectedRecords
{
    /// <summary>
    /// The rows of a batch made records at a time. Every record made lives until the next ones are, with its texts: a batch of
    /// 65,536 rows made whole, 9 MB of them, was marked and copied at each collection of the youngest generation, and eight
    /// questions at once spent 57 % of their time in it, against 14 a thousand rows at a time.
    /// </summary>
    internal const int Window = 1_024;

    /// <summary>
    /// The node of the rows <paramref name="batch"/> selects, in order, every row when it says nothing of it, and how many they
    /// are: gathered in the batch's arena.
    /// </summary>
    /// <remarks>
    /// The rows selected are gathered, then read. Every row of the batch was made a record and those not selected dropped: an
    /// update of a thousand rows spread over a dataset of 2M made two million, with their texts, 760 MB of them.
    /// </remarks>
    internal static (int Root, int Count) Gather(RecordBatch batch)
    {
        ReadOnlySpan<ulong> words = batch.SelectionWords;
        int count = batch.RowCount;
        if (words.IsEmpty || batch.SelectedRows == count)
        {
            return (batch.RootIndex, count);
        }

        using Scratch<int> places = new Scratch<int>(batch.SelectedRows, stackalloc int[64]);
        int kept = 0;
        foreach (int row in new Selection(words, count, batch.SelectedRows))
        {
            places.Span[kept++] = row;
        }

        return kept == 0 ? (batch.RootIndex, 0) : (CanonicalFilter.Apply(batch.Arena, batch.RootIndex, places.Span[..kept]), kept);
    }

    /// <summary>
    /// Reads the <paramref name="count"/> rows of <paramref name="root"/> from <paramref name="start"/>, a node
    /// <see cref="Gather"/> gave, at the front of <paramref name="rows"/>.
    /// </summary>
    /// <param name="batch">The batch the rows are of.</param>
    /// <param name="root">Their node, in the batch's arena.</param>
    /// <param name="start">The first row read.</param>
    /// <param name="count">The rows read.</param>
    /// <param name="binding">How the record's members are bound to the batch's columns.</param>
    /// <param name="rows">The caller's own array, made again for more rows: a record may hold references, which no block of the pool holds.</param>
    /// <param name="projected">Whether the batch's columns are the record's alone.</param>
    /// <param name="scratch">What the read keeps from one call to the next; null for nothing.</param>
    internal static void Fill<TRecord>(
        RecordBatch batch, int root, int start, int count, RecordBinding binding, ref TRecord[] rows, bool projected, RecordScratch? scratch)
        where TRecord : IVortexRecord<TRecord>
    {
        if (rows.Length < count)
        {
            rows = new TRecord[count];
        }

        int window = CanonicalSlice.Slice(batch.Arena, root, start, count);
        TRecord.ReadRows(
            new Columns<TRecord>(batch, batch.Arena, window, binding, batch.StartRow + start, default, 0, projected, scratch), rows.AsSpan(0, count));
    }
}
