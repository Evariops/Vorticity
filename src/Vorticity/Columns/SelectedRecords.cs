using System;
using Vorticity.Arrays;
using Vorticity.Arrays.Decoders.Canonical;
using Vorticity.Compute;

namespace Vorticity;

/// <summary>A batch's selected rows as records.</summary>
internal static class SelectedRecords
{
    /// <summary>
    /// Reads the rows <paramref name="batch"/> selects, every row when it says nothing of it, at the front of
    /// <paramref name="rows"/>, in order: how many they are.
    /// </summary>
    /// <param name="batch">The batch, whose arena takes the rows gathered.</param>
    /// <param name="binding">How the record's members are bound to the batch's columns.</param>
    /// <param name="rows">The caller's own array, made again for a longer batch: a record may hold references, which no block of the pool holds.</param>
    /// <param name="projected">Whether the batch's columns are the record's alone.</param>
    /// <param name="scratch">What the read keeps from one batch to the next; null for nothing.</param>
    /// <remarks>
    /// The rows selected are gathered, then read. Every row of the batch was made a record and those not selected dropped: an
    /// update of a thousand rows spread over a dataset of 2M made two million, with their texts, 760 MB of them.
    /// </remarks>
    internal static int Fill<TRecord>(RecordBatch batch, RecordBinding binding, ref TRecord[] rows, bool projected, RecordScratch? scratch)
        where TRecord : IVortexRecord<TRecord>
    {
        ReadOnlySpan<ulong> words = batch.SelectionWords;
        int root = batch.RootIndex;
        int count = batch.RowCount;
        if (!words.IsEmpty && batch.SelectedRows < count)
        {
            using Scratch<int> places = new Scratch<int>(batch.SelectedRows, stackalloc int[64]);
            int kept = 0;
            foreach (int row in new Selection(words, count, batch.SelectedRows))
            {
                places.Span[kept++] = row;
            }

            root = CanonicalFilter.Apply(batch.Arena, root, places.Span[..kept]);
            count = kept;
        }

        if (count == 0)
        {
            return 0;
        }

        if (rows.Length < count)
        {
            rows = new TRecord[count];
        }

        TRecord.ReadRows(new Columns<TRecord>(batch, batch.Arena, root, binding, batch.StartRow, default, 0, projected, scratch), rows.AsSpan(0, count));
        return count;
    }
}
