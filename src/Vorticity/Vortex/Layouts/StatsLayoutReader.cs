using System;

using Vorticity.Arrays;
using Vorticity.IO;

namespace Vorticity.Layouts;

/// <summary>
/// Reads a legacy <c>vortex.stats</c> layout, the ancestor of <c>vortex.zoned</c>: child 0 holds the
/// column, row for row, and child 1 one row of statistics per zone. Only the data child is read.
/// </summary>
/// <remarks>
/// Vortex writes one from 0.93.0 under the editions before <c>vortex.zoned</c>, and this library never
/// does. Its metadata is parsed best-effort and its zone map never offers pruning: a filter reads
/// every zone, and is asked of the column's encoding there, as it is under a zoned layout.
/// </remarks>
internal sealed class StatsLayoutReader : LayoutReader
{
    /// <summary>The shared, stateless instance.</summary>
    public static readonly StatsLayoutReader Instance = new StatsLayoutReader();

    private StatsLayoutReader()
    {
    }

    /// <inheritdoc/>
    public override LayoutEncodingId EncodingId => LayoutEncodingId.Stats;

    /// <inheritdoc/>
    public override ReadOnlySpan<byte> IdUtf8 => "vortex.stats"u8;

    /// <inheritdoc/>
    public override void RegisterSegments(
        in LayoutNode node, RowRange rows, in FieldMask fields, SegmentRequestSet segments)
    {
        ArgumentNullException.ThrowIfNull(segments);
        CheckRange(in node, rows);

        LayoutNode data = node.GetChild(0);
        RegisterChild(in data, rows, in fields, segments);
    }

    /// <inheritdoc/>
    public override int Execute(in LayoutNode node, RowRange rows, in FieldMask fields, ScanContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        CheckRange(in node, rows);

        // The row range reaches the data child unchanged, and so do the predicate and the encoded delivery
        // asked at this node: the child is the column itself.
        LayoutNode data = node.GetChild(0);
        return ExecuteRowChild(in data, rows, in fields, context);
    }
}
