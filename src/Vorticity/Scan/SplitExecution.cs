using System;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.IO;
using Vorticity.Layouts;

namespace Vorticity.Scanning;

/// <summary>
/// Registers and executes one split of a scan — the two halves of a batch's read, shared by every
/// consumer of a split: the batch enumerator's lanes, sequential and pipelined alike, and the
/// terminals, which decode a split to count it and never build a batch from it.
/// </summary>
/// <remarks>
/// The row selection is pushed down in this one place, which is what makes a terminal unable to
/// count a row a scan would not return. It travels down the layout tree in the same coordinate
/// space as the row range beside it, so a reader that re-partitions rows re-partitions the
/// selection too, and one that does not passes it on by doing nothing. At the flat leaf it reaches
/// the array decoders, where an encoding able to honour it does — <c>fastlanes.bitpacked</c>
/// indexes positionally, <c>vortex.dict</c> takes on the codes — and every other one decodes the
/// node and gathers.
/// </remarks>
internal static class SplitExecution
{
    /// <summary>
    /// Tells the context which window of whole splits <paramref name="split"/> belongs to, so a
    /// chunk larger than a batch is decoded one window at a time rather than whole.
    /// </summary>
    /// <param name="context">The context about to execute the split.</param>
    /// <param name="plan">The plan that cut the split.</param>
    /// <param name="split">The split, in root coordinates.</param>
    internal static void Window(ScanContext context, SplitPlan plan, RowRange split)
    {
        plan.WindowOf(split.Start, out int lead, out int span);
        context.WindowLead = lead;
        context.WindowSpan = span;
    }

    /// <summary>
    /// Tells the context that the rows in flight are a window of their own, for a driver that
    /// reads them out of any order: a chunk larger than they are is decoded over those rows alone,
    /// neither whole nor over rows no later read may want.
    /// </summary>
    /// <param name="context">The context about to execute the rows.</param>
    /// <param name="rows">The rows, in the space of the node about to execute them.</param>
    internal static void Alone(ScanContext context, RowRange rows)
    {
        context.WindowLead = 0;
        context.WindowSpan = (int)Math.Min(rows.Length, int.MaxValue);
    }

    /// <summary>Phase 1: registers the split's segments. No I/O, no decoding, no allocation.</summary>
    /// <param name="context">The lane's context, whose request set receives the segments.</param>
    /// <param name="tree">The file's layout tree.</param>
    /// <param name="mask">The columns read.</param>
    /// <param name="split">The split, in file row coordinates.</param>
    /// <param name="take">
    /// The scan's row selection, or null for every row: the readers are told the share of the
    /// split's rows it wants, the bytes of their segments the decode touches depending on it.
    /// </param>
    internal static void Register(ScanContext context, LayoutTree tree, in FieldMask mask, RowRange split, RowSelection? take = null)
    {
        LayoutNode root = tree.Root;
        SegmentRequestSet segments = context.Segments;
        segments.VariantKeys = context.VariantKeys;
        segments.ZoneKeys = context.ZoneKeys;
        segments.Granules = context.Granules;
        Register(segments, in root, in mask, split, take);
    }

    /// <summary>Registers the split's segments in <paramref name="segments"/>, told already how the scan reads its chunks.</summary>
    internal static void Register(SegmentRequestSet segments, in LayoutNode root, in FieldMask mask, RowRange split, RowSelection? take)
    {
        segments.WantedShare = take is null ? Half.One : (Half)Math.Min(1.0, (double)take.CountIn(split) / Math.Max(split.Length, 1));
        try
        {
            LayoutReaderTable.Require(in root).RegisterSegments(in root, split, in mask, segments);
        }
        finally
        {
            segments.WantedShare = Half.One;
        }
    }

    /// <summary>
    /// Phase 3, after the read: executes the split, pushing the rows of <paramref name="take"/>
    /// down the layout tree rather than gathering them back out afterwards.
    /// </summary>
    /// <param name="context">The lane's context, holding the split's segments.</param>
    /// <param name="tree">The file's layout tree.</param>
    /// <param name="mask">The columns read.</param>
    /// <param name="split">The split, in file row coordinates.</param>
    /// <param name="take">The scan's row selection, or null for every row.</param>
    /// <returns>The root of the decoded split in the context's canonical arena.</returns>
    /// <remarks>
    /// The split was already chosen because it holds at least one wanted row, so the selection
    /// never has to reject the whole split. It is in the split's coordinate space, and
    /// <c>Execute</c> is called with the split as its row range, so the two agree at the root by
    /// construction.
    /// </remarks>
    internal static int Execute(
        ScanContext context, LayoutTree tree, in FieldMask mask, RowRange split, RowSelection? take)
    {
        LayoutNode root = tree.Root;
        LayoutReader reader = LayoutReaderTable.Require(in root);
        if (take is null)
        {
            return reader.Execute(in root, split, in mask, context);
        }

        // As many indices as the take wants of the split, not one a row: a scattered take wants a
        // few rows of a split of tens of thousands, and an array of the split's length missed the
        // pool's buckets on every lane that rented one.
        int rows = (int)(split.End - split.Start);
        Block<int> indices = Blocks.Rent<int>(Math.Max(take.CountIn(split), 1));
        try
        {
            int count = take.LocalIndices(split, indices);
            if (count == rows)
            {
                // Every row of the split is wanted: there is nothing to push down, and pushing an
                // identity selection would cost a gather for no reason.
                return reader.Execute(in root, split, in mask, context);
            }

            // LocalIndices produces split-relative rows; the root's row space is the file's, which
            // is what `split` is expressed in: past 2^31, the rows of a file of billions, they stay
            // the split's, counted from its first row (ScanContext.SelectionBase).
            long origin = FileSpace(indices, count, split);
            ScanContext.SavedSelection saved = context.ExchangeSelection(indices, count, origin);
            try
            {
                return reader.Execute(in root, split, in mask, context);
            }
            finally
            {
                context.RestoreSelection(in saved);
            }
        }
        finally
        {
            Blocks.Return(indices);
        }
    }

    /// <summary>
    /// Moves the split-relative rows <paramref name="indices"/> into the file's row space, the root's, and returns 0, where
    /// the split ends within an int; leaves them the split's otherwise and returns the split's first row, which they then
    /// count from (<see cref="ScanContext.SelectionBase"/>): an int cast of a row past 2^31 named rows no chunk held.
    /// </summary>
    internal static long FileSpace(Span<int> indices, int count, RowRange split)
    {
        if (split.End > int.MaxValue)
        {
            return split.Start;
        }

        int origin = (int)split.Start;
        int i = 0;
        if (Vector256.IsHardwareAccelerated)
        {
            Vector256<int> by = Vector256.Create(origin);
            ref int at = ref MemoryMarshal.GetReference(indices);
            for (; i <= count - Vector256<int>.Count; i += Vector256<int>.Count)
            {
                (Vector256.LoadUnsafe(ref at, (nuint)i) + by).StoreUnsafe(ref at, (nuint)i);
            }
        }

        for (; i < count; i++)
        {
            indices[i] += origin;
        }

        return 0;
    }
}
