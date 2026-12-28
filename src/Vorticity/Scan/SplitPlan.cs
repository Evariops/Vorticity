using System;
using System.Collections.Generic;

using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Compute;
using Vorticity.Layouts;
using Vorticity.Types;

namespace Vorticity.Scanning;

/// <summary>
/// The natural split boundaries of one scan, in root-layout row coordinates; a split is the unit
/// of independence. The boundaries come from a read-only traversal of the parsed layout tree,
/// which <see cref="LayoutReader"/> offers no method to ask for.
/// </summary>
/// <remarks>
/// <para>
/// The boundary list is not the split list: sub-dividing a span wider than the cap is left to
/// <see cref="SplitCursor"/>, which does it lazily. A caller may legitimately ask for one row per
/// batch on a three-billion-row file, and materializing three billion boundaries would be an
/// unbounded allocation. What is materialized is bounded by the layout tree, which the parser
/// already bounds.
/// </para>
/// <para>
/// An unknown layout id is treated as opaque rather than fatal. Throwing here would move the
/// unsupported-encoding failure out of <c>LayoutReaderTable.Get</c>, which is the only place meant
/// to raise it; segment registration reaches the same node moments later and throws with the right
/// id and kind.
/// </para>
/// </remarks>
internal sealed class SplitPlan
{
    /// <summary>The batch size a file with no zone map implies.</summary>
    internal const long DefaultBatchRows = 8192;

    private readonly long[] _boundaries;
    private readonly int _count;
    private readonly long _maxRows;
    private readonly int _windowRows;

    private SplitPlan(long[] boundaries, int count, long maxRows, int windowRows)
    {
        _boundaries = boundaries;
        _count = count;
        _maxRows = maxRows;
        _windowRows = windowRows;
    }

    /// <summary>The cap every split honours.</summary>
    internal long MaxRows => _maxRows;

    /// <summary>Whether the plan makes one split at most: rows of one chunk of every column read, no more of them than the cap.</summary>
    internal bool IsOne => _count < 2 || (_count == 2 && _boundaries[1] - _boundaries[0] <= _maxRows);

    /// <summary>
    /// The share of a file of <paramref name="fileRows"/> rows the plan reads: its range, narrowed
    /// by the share of blocks <paramref name="live"/> keeps, or by the share of splits a take of
    /// <paramref name="take"/>'s rows can touch, each split being read whole.
    /// </summary>
    internal double ShareOf(long fileRows, Compute.BlockMask? live, RowSelection? take)
    {
        if (fileRows <= 0 || _count < 2)
        {
            return 0;
        }

        double share = (double)(_boundaries[_count - 1] - _boundaries[0]) / fileRows;
        if (live is { BlockCount: > 0 })
        {
            share *= (double)live.LiveCount / live.BlockCount;
        }

        if (take is not null)
        {
            share *= Math.Min(1.0, (double)take.Count / (_count - 1));
        }

        return share;
    }

    /// <summary>How many boundaries the layout contributed; there is one fewer span than this.</summary>
    internal int BoundaryCount => _count;

    /// <summary>Boundary <paramref name="index"/>, ascending and distinct.</summary>
    /// <param name="index">0-based, below <see cref="BoundaryCount"/>.</param>
    internal long BoundaryAt(int index) => _boundaries[index];

    /// <summary>The rows the plan's splits cover, from its first boundary to its last.</summary>
    internal RowRange Rows => _count == 0 ? default : new RowRange(_boundaries[0], _boundaries[_count - 1]);

    /// <summary>
    /// The batch size the file's own shape implies: the first zone map's zone length, or
    /// <see cref="DefaultBatchRows"/> when the file has none.
    /// </summary>
    /// <param name="tree">The parsed layout tree.</param>
    /// <returns>A positive row count.</returns>
    internal static long NaturalBatchRows(LayoutTree tree)
    {
        long zoneLength = tree.FirstZoneLength;
        return zoneLength > 0 ? zoneLength : DefaultBatchRows;
    }

    /// <summary>
    /// The rows strictly inside <paramref name="physical"/> where a chunk of every top-level column of
    /// <paramref name="mask"/> starts, ascending: where a file or an object whose columns are chunked apart is cut, between lanes or into the ranges an estimate
    /// draws, without a chunk two of them read. A dataset object's columns' chunks end together at its slices and its groups of rows.
    /// </summary>
    internal static long[] CommonStarts(LayoutTree tree, RowRange physical, in FieldMask mask)
    {
        long natural = SplitPlan.NaturalBatchRows(tree);
        int fields = tree.Root.Encoding == LayoutEncodingId.Struct ? tree.Root.ChildCount : 0;
        int count = fields == 0 ? 0 : mask.IsAll ? fields : mask.NamedFieldCount;
        if (count == 0)
        {
            SplitPlan whole = SplitPlan.Compute(tree, physical, in mask, natural);
            return Interior(whole, physical);
        }

        long[]? common = null;
        for (int i = 0; i < count && common is not { Length: 0 }; i++)
        {
            int field = mask.IsAll ? i : mask.GetNamedField(i);
            FieldMask column = FieldMask.Single(field);
            long[] starts = Interior(SplitPlan.Compute(tree, physical, in column, natural), physical);
            common = common is null ? starts : Intersect(common, starts);
        }

        return common ?? [];

        static long[] Interior(SplitPlan plan, RowRange rows)
        {
            List<long> inside = new List<long>(plan.BoundaryCount);
            for (int b = 0; b < plan.BoundaryCount; b++)
            {
                long at = plan.BoundaryAt(b);
                if (at > rows.Start && at < rows.End)
                {
                    inside.Add(at);
                }
            }

            return [.. inside];
        }

        static long[] Intersect(long[] left, long[] right)
        {
            List<long> both = new List<long>(Math.Min(left.Length, right.Length));
            int l = 0;
            int r = 0;
            while (l < left.Length && r < right.Length)
            {
                if (left[l] == right[r])
                {
                    both.Add(left[l]);
                    l++;
                    r++;
                }
                else if (left[l] < right[r])
                {
                    l++;
                }
                else
                {
                    r++;
                }
            }

            return [.. both];
        }
    }

    /// <summary>Walks the selected subtrees and collects their split boundaries.</summary>
    /// <param name="tree">The parsed layout tree.</param>
    /// <param name="rows">The rows the scan wants, in root coordinates.</param>
    /// <param name="mask">The projection.</param>
    /// <param name="maxRows">The batch-size cap; must be positive.</param>
    /// <param name="windowRows">The most rows a window of whole splits holds: see <see cref="WindowOf"/>.</param>
    /// <returns>The plan.</returns>
    internal static SplitPlan Compute(
        LayoutTree tree, RowRange rows, in FieldMask mask, long maxRows, int windowRows = FlatLayoutReader.WindowRows)
    {
        ArgumentNullException.ThrowIfNull(tree);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxRows);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(windowRows);

        BoundaryList list = new BoundaryList(32);
        try
        {
            if (!rows.IsEmpty)
            {
                list.Push(rows.Start);
                LayoutNode root = tree.Root;
                Walk(in root, rows, rowOffset: 0, in mask, ref list, depth: 1);

                // The interior boundaries are hints; the two ends are load-bearing, and the walk
                // is trusted for neither. A node whose children cover fewer rows than it claims - a
                // zoned layout over a short data child, say - would otherwise contribute a maximum
                // below rows.End and the scan would drop the tail silently. Pinning the end here
                // makes the split set cover the requested range whatever the tree says; the layout
                // reader then fails loudly on the rows the file cannot actually produce, which is
                // the right failure for a malformed file.
                list.Push(rows.End);
            }

            int count = list.Finish();
            return new SplitPlan(list.Items.AsSpan(0, count).ToArray(), count, maxRows, windowRows);
        }
        finally
        {
            list.Return();
        }
    }

    /// <summary>A fresh cursor over this plan's splits.</summary>
    internal SplitCursor CreateCursor() => new SplitCursor(this);

    /// <summary>A fresh cursor over this plan's splits, last one first.</summary>
    /// <param name="reverse">Whether to walk the splits backwards.</param>
    /// <remarks>
    /// The same splits in the opposite order, and the same splits matters: a descending walk that
    /// cut the range differently from the ascending one would deliver different batches, and the
    /// two are compared row for row.
    /// </remarks>
    internal SplitCursor CreateCursor(bool reverse) => new SplitCursor(this, reverse);

    /// <summary>
    /// The split holding <paramref name="row"/>, exactly as <see cref="SplitCursor"/> would cut it,
    /// found without walking the splits before it.
    /// </summary>
    /// <param name="row">A row inside the plan's range.</param>
    /// <returns>The split.</returns>
    internal RowRange SplitOf(long row)
    {
        int low = 0;
        int high = _count - 2;
        while (low < high)
        {
            int mid = (low + high + 1) >>> 1;
            if (_boundaries[mid] <= row)
            {
                low = mid;
            }
            else
            {
                high = mid - 1;
            }
        }

        long start = _boundaries[low];
        long end = _boundaries[low + 1];
        long size = SplitCursor.SubSize(end - start, _maxRows);
        long first = start + ((row - start) / size * size);
        return new RowRange(first, Math.Min(first + size, end));
    }

    /// <summary>
    /// The window of whole splits holding the split that starts at <paramref name="row"/>: as many
    /// consecutive splits of its span as fit in the plan's window rows, starting at a multiple of
    /// that many.
    /// </summary>
    /// <param name="row">The first row of a split this plan cut.</param>
    /// <param name="lead">How many rows of the window precede the split.</param>
    /// <param name="span">How many rows the window holds; the split alone when it is as wide as a window.</param>
    /// <remarks>
    /// A span is cut into splits of one size but the last, so windows counted in splits rather than
    /// in rows hold whole splits whatever that size: a batch never straddles two windows, and the
    /// last split of a span, short as it may be, falls in the window its predecessors made.
    /// </remarks>
    internal void WindowOf(long row, out int lead, out int span)
    {
        int low = 0;
        int high = _count - 2;
        while (low < high)
        {
            int mid = (low + high + 1) >>> 1;
            if (_boundaries[mid] <= row)
            {
                low = mid;
            }
            else
            {
                high = mid - 1;
            }
        }

        long start = _boundaries[low];
        long end = _boundaries[low + 1];
        long size = SplitCursor.SubSize(end - start, _maxRows);
        long window = Math.Max(1, _windowRows / size) * size;
        long first = start + ((row - start) / window * window);
        lead = (int)(row - first);
        span = (int)Math.Min(window, end - first);
    }

    private static void Walk(
        in LayoutNode node, RowRange local, long rowOffset, in FieldMask mask, ref BoundaryList list, int depth)
    {
        VortexLimits.CheckDepth(depth, VortexLimits.MaxLayoutDepth, "Layout");

        if (local.IsEmpty)
        {
            return;
        }

        switch (node.Encoding)
        {
            case LayoutEncodingId.Chunked:
                WalkChunked(in node, local, rowOffset, in mask, ref list, depth);
                return;

            case LayoutEncodingId.Struct:
                WalkStruct(in node, local, rowOffset, in mask, ref list, depth);
                return;

            case LayoutEncodingId.Dict:
                // Child 1 is the codes - the row-aligned side. Child 0 is the dictionary and has a
                // row count of its own that has nothing to do with the scan's rows.
                if (node.ChildCount == 2)
                {
                    LayoutNode codes = node.GetChild(1);
                    FieldMask all = FieldMask.All;
                    Walk(in codes, local, rowOffset, in all, ref list, depth + 1);
                    return;
                }

                break;

            case LayoutEncodingId.Zoned:
            case LayoutEncodingId.Stats:
                // Child 0 is the data; the zones child informs pruning, which reads it through its
                // own path before the splits are planned.
                if (node.ChildCount >= 1)
                {
                    LayoutNode data = node.GetChild(0);
                    Walk(in data, local, rowOffset, in mask, ref list, depth + 1);
                    return;
                }

                break;

            default:
                break;
        }

        // vortex.flat, an unknown id, and any node whose arity is wrong: indivisible. A wrong arity
        // is reported by the layout reader, which sees the same node during RegisterSegments.
        list.Push(rowOffset + local.End);
    }

    private static void WalkChunked(
        in LayoutNode node, RowRange local, long rowOffset, in FieldMask mask, ref BoundaryList list, int depth)
    {
        ReadOnlySpan<long> offsets = node.ChunkOffsets;
        int chunks = node.ChildCount;
        if (offsets.Length != chunks + 1)
        {
            list.Push(rowOffset + local.End);
            return;
        }

        // The first chunk that ends past the range's start, by halving, since the offsets are sums
        // of row counts and never go down: a narrow range walks the chunks it meets and no other.
        int first = 0;
        int past = chunks;
        while (first < past)
        {
            int middle = (int)((uint)(first + past) >> 1);
            if (offsets[middle + 1] <= local.Start)
            {
                first = middle + 1;
            }
            else
            {
                past = middle;
            }
        }

        for (int i = first; i < chunks; i++)
        {
            long start = offsets[i];
            long end = offsets[i + 1];
            if (end <= local.Start)
            {
                continue;
            }

            if (start >= local.End)
            {
                break;
            }

            RowRange chunkRows = new RowRange(start, end).Intersect(local);
            if (chunkRows.IsEmpty)
            {
                continue;
            }

            // A flat chunk, the writer's every chunk, is indivisible: its end is the boundary, pushed here rather than
            // by a walk of its own, a call a chunk of each column a scan reads.
            LayoutNode chunk = node.GetChild(i);
            if (chunk.Encoding == LayoutEncodingId.Flat)
            {
                list.Push(rowOffset + chunkRows.End);
                continue;
            }

            Walk(
                in chunk,
                new RowRange(chunkRows.Start - start, chunkRows.End - start),
                rowOffset + start,
                in mask,
                ref list,
                depth + 1);
        }
    }

    private static void WalkStruct(
        in LayoutNode node, RowRange local, long rowOffset, in FieldMask mask, ref BoundaryList list, int depth)
    {
        DType dtype = node.DType;
        int validityChildren = !dtype.IsDefault && dtype.IsNullable ? 1 : 0;
        if (dtype.IsDefault || dtype.Kind != DTypeKind.Struct ||
            node.ChildCount != dtype.FieldCount + validityChildren)
        {
            list.Push(rowOffset + local.End);
            return;
        }

        // A field chunked where the field before it is adds nothing to the union, and its run is dropped as soon as it
        // is walked: a struct whose fields are chunked alike, the writer's shape, leaves its boundaries in order, and
        // the plan sorts nothing where it sorted a run a field (60 000 boundaries over the eleven fields of an hour of
        // requests, 1.3 ms a scan). The run kept is the last one that differed, which ends where the next one starts.
        int kept = -1;
        if (validityChildren == 1)
        {
            kept = list.Count;
            LayoutNode validity = node.GetChild(0);
            FieldMask all = FieldMask.All;
            Walk(in validity, local, rowOffset, in all, ref list, depth + 1);
        }

        int selected = mask.SelectedCount(dtype.FieldCount);
        for (int s = 0; s < selected; s++)
        {
            int mark = list.Count;
            LayoutNode child = node.GetChild(mask.SelectedField(s) + validityChildren);
            FieldMask childMask = mask.SelectedMask(s);
            Walk(in child, local, rowOffset, in childMask, ref list, depth + 1);
            if (kept >= 0 && list.Repeats(kept, mark))
            {
                list.Truncate(mark);
            }
            else
            {
                kept = mark;
            }
        }

        // An empty struct - or one whose every field was projected away - still has to register the
        // end of its range, or the scan would produce no splits at all.
        list.Push(rowOffset + local.End);
    }

    /// <summary>
    /// A growable ascending set of boundaries, gathered in a block of the pool seen at its whole capacity: the plan
    /// keeps an exact copy of what survives the sort, since the walk cannot know beforehand how many that is.
    /// </summary>
    private struct BoundaryList
    {
        internal Block<long> Items;
        private int _count;

        // Where the first boundary below the one before it was pushed, -1 while none was: a list in order is
        // de-duplicated without a sort.
        private int _descent;

        internal BoundaryList(int capacity)
        {
            Items = Blocks.Rent<long>(capacity);
            Items = Items.WithLength(Items.Capacity);
            _count = 0;
            _descent = -1;
        }

        /// <summary>The boundaries pushed and kept so far.</summary>
        internal readonly int Count => _count;

        internal void Push(long row)
        {
            if (_count == Items.Length)
            {
                Blocks.Grow(ref Items, Math.Max(Items.Length * 2, 16));
                Items = Items.WithLength(Items.Capacity);
            }

            if (_descent < 0 && _count > 0 && row < Items[_count - 1])
            {
                _descent = _count;
            }

            Items[_count++] = row;
        }

        /// <summary>
        /// Whether the boundaries pushed from <paramref name="mark"/> on are those of
        /// <c>[<paramref name="kept"/>, <paramref name="mark"/>)</c>, one for one.
        /// </summary>
        internal readonly bool Repeats(int kept, int mark)
        {
            int length = mark - kept;
            return _count - mark == length && Items.AsSpan(mark, length).SequenceEqual(Items.AsSpan(kept, length));
        }

        /// <summary>Drops the boundaries pushed from <paramref name="count"/> on, and their descent with them.</summary>
        internal void Truncate(int count)
        {
            _count = count;
            if (_descent >= count)
            {
                _descent = -1;
            }
        }

        /// <summary>Gives the block back.</summary>
        internal void Return()
        {
            Blocks.Return(Items);
            Items = default;
        }

        /// <summary>Sorts and de-duplicates in place; returns the surviving count.</summary>
        internal int Finish()
        {
            Span<long> items = Items;
            int count = _count;
            if (count <= 1)
            {
                return count;
            }

            if (_descent >= 0)
            {
                SpanSort.Sort(items[..count]);
            }

            int write = 1;
            for (int read = 1; read < count; read++)
            {
                if (items[read] != items[write - 1])
                {
                    items[write++] = items[read];
                }
            }

            return write;
        }
    }
}

/// <summary>
/// Walks a <see cref="SplitPlan"/>'s spans, sub-dividing any span wider than the cap into evenly
/// sized pieces of whole blocks.
/// </summary>
/// <remarks>
/// Even sub-division rather than "max-sized pieces plus a remainder": a 9000-row span capped at
/// 8192 yields 5120 + 3880, not 8192 + 808, so a parallel decode is not left with one nearly empty
/// split. The even size is rounded up to whole FastLanes blocks when the cap holds one, which a
/// span of many splits pays for with a short last one.
/// </remarks>
internal struct SplitCursor
{
    private readonly SplitPlan _plan;
    private readonly bool _reverse;
    private int _span;          // index of the span [BoundaryAt(_span), BoundaryAt(_span + 1))
    private long _cursor;       // first row of the next split
    private long _subSize;      // even sub-division size within the current span

    internal SplitCursor(SplitPlan plan)
        : this(plan, reverse: false)
    {
    }

    internal SplitCursor(SplitPlan plan, bool reverse)
    {
        _plan = plan;
        _reverse = reverse;
        _span = reverse ? plan.BoundaryCount - 1 : -1;
        _cursor = 0;
        _subSize = 0;
    }

    /// <summary>The next split, or <see langword="false"/> when the plan is exhausted.</summary>
    /// <param name="range">The split's rows, in root coordinates.</param>
    /// <returns>Whether a split was produced.</returns>
    internal bool TryNext(out RowRange range) => _reverse ? TryPrevious(out range) : TryForward(out range);

    /// <summary>The plan this cursor walks.</summary>
    internal readonly SplitPlan Plan => _plan;

    /// <summary>Whether the walk goes from the last split to the first.</summary>
    internal readonly bool Reverse => _reverse;

    /// <summary>
    /// Moves a forward walk on to the split that holds <paramref name="row"/>, cut exactly as the walk would have cut it,
    /// past the splits before it; nothing when that split is not past the walk's next, or the walk goes backwards. A row
    /// past the plan's end ends the walk.
    /// </summary>
    /// <remarks>
    /// What a scan whose mask keeps few blocks walks to, rather than every split between: a day's object of the design's
    /// requests holds 132 000 of them, each asked whether a block of it lives.
    /// </remarks>
    internal void SkipTo(long row)
    {
        SplitPlan plan = _plan;
        int boundaries = plan.BoundaryCount;
        if (_reverse || boundaries < 2)
        {
            return;
        }

        if (row >= plan.BoundaryAt(boundaries - 1))
        {
            _span = boundaries - 2;
            _cursor = plan.BoundaryAt(boundaries - 1);
            return;
        }

        int low = 0;
        int high = boundaries - 2;
        while (low < high)
        {
            int middle = (int)((uint)(low + high + 1) >> 1);
            if (plan.BoundaryAt(middle) <= row)
            {
                low = middle;
            }
            else
            {
                high = middle - 1;
            }
        }

        long start = plan.BoundaryAt(low);
        long size = SubSize(plan.BoundaryAt(low + 1) - start, plan.MaxRows);
        long first = start + ((Math.Max(row, start) - start) / size * size);
        if (low < _span || (low == _span && first <= _cursor))
        {
            return;
        }

        _span = low;
        _subSize = size;
        _cursor = first;
    }

    /// <summary>
    /// The spans last first, and each span's sub-divisions last first, which is the forward walk
    /// read backwards and not a second way of cutting the same rows.
    /// </summary>
    /// <param name="range">The split's rows, in root coordinates.</param>
    /// <returns>Whether a split was produced.</returns>
    private bool TryPrevious(out RowRange range)
    {
        SplitPlan plan = _plan;

        while (true)
        {
            // `_cursor` is the end of the next split here, where the forward walk holds its start,
            // and `_subSize` of zero means no span is open. Which sub-division that end belongs to
            // is arithmetic on the span's start, so the reversed walk needs no counter of its own --
            // and it must need none: this cursor lives by value inside the enumerator, so one more
            // field of it is eight more bytes on every scan, which the allocation budget has no
            // room for.
            if (_subSize == 0 || _cursor <= plan.BoundaryAt(_span))
            {
                int next = _span - 1;
                if (next < 0)
                {
                    range = RowRange.Empty;
                    return false;
                }

                _span = next;
                long low = plan.BoundaryAt(next);
                long high = plan.BoundaryAt(next + 1);
                if (high <= low)
                {
                    _subSize = 0;
                    continue;
                }

                _subSize = SubSize(high - low, plan.MaxRows);
                _cursor = high;
            }

            long start = plan.BoundaryAt(_span);
            long stop = _cursor;
            start += ((stop - start - 1) / _subSize) * _subSize;
            _cursor = start;
            range = new RowRange(start, stop);
            return true;
        }
    }

    private bool TryForward(out RowRange range)
    {
        SplitPlan plan = _plan;
        int boundaries = plan.BoundaryCount;

        while (true)
        {
            if (_span < 0 || _cursor >= plan.BoundaryAt(_span + 1))
            {
                int next = _span + 1;
                if (next + 1 >= boundaries)
                {
                    range = RowRange.Empty;
                    return false;
                }

                _span = next;
                _cursor = plan.BoundaryAt(next);
                _subSize = SubSize(plan.BoundaryAt(next + 1) - _cursor, plan.MaxRows);
                continue;
            }

            long end = plan.BoundaryAt(_span + 1);
            long stop = _cursor + _subSize;
            if (stop > end || stop < _cursor)
            {
                stop = end;
            }

            range = new RowRange(_cursor, stop);
            _cursor = stop;
            return true;
        }
    }

    /// <summary>The even sub-division size of a span: what every split of it but the last holds.</summary>
    /// <param name="span">The span's rows.</param>
    /// <param name="maxRows">The cap.</param>
    internal static long SubSize(long span, long maxRows)
    {
        if (span <= maxRows)
        {
            return span;
        }

        // ceil(span / maxRows) sub-ranges, then ceil(span / subCount) rows each. Both divisions are
        // on non-negative longs that cannot overflow: span <= long.MaxValue and maxRows >= 1.
        long subCount = (span / maxRows) + (span % maxRows == 0 ? 0 : 1);
        long even = (span / subCount) + (span % subCount == 0 ? 0 : 1);

        // Whole blocks under the cap, when it holds one: a split that starts or ends inside a
        // FastLanes block decodes that block through a scratch block and copies its part out, once
        // at each end, and a span cut evenly is cut inside blocks but by chance.
        const long Block = Arrays.Decoders.Compressed.FastLanes.BlockSize;
        if (maxRows < Block)
        {
            return even;
        }

        long whole = (even + Block - 1) / Block * Block;
        return whole <= maxRows ? whole : maxRows / Block * Block;
    }
}
