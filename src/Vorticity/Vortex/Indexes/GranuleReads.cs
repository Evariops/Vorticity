using System;
using System.Collections.Generic;
using Vorticity.Arrays;
using Vorticity.IO;
using Vorticity.Layouts;
using Vorticity.Types;
using Vorticity.Serialization.Schemas;

namespace Vorticity.Indexes;

/// <summary>
/// The geometry of the chunks of a file's columns (spec C, 2.1), by the offset of each chunk's segment: its encoding tree and
/// its marks (<see cref="ChunkGeometry"/>), the rows of a granule, and the chunk's first row in the file. What a scan that
/// reads part of a chunk plans its bytes by before it reads any; shared by the scan's lanes, read only.
/// </summary>
internal sealed class GranuleGeometry
{
    // The chunks by the offset of their segment, in its order, searched by halves: one array an object, made at its length,
    // where a dictionary grown by doubling made its entries several times an object of a question (5 % of what the mix of
    // questions allocated, 2026-11-08).
    private readonly Chunk[] _chunks;
    private readonly int _count;

    private readonly record struct Chunk(ulong Offset, ChunkGeometry Geometry, int GranuleRows, long FirstRow);

    private GranuleGeometry(Chunk[] chunks, int count, long requestBytes)
    {
        _chunks = chunks;
        _count = count;
        RequestBytes = requestBytes;
    }

    /// <summary>
    /// The bytes a request to the file's store is worth (<see cref="IO.CostProfile.RequestBytes"/>): what a chunk's live
    /// granules, read apart, must spare per request more than the chunk read whole (spec D, 4.4).
    /// </summary>
    internal long RequestBytes { get; }

    /// <summary>
    /// The geometry of the chunk whose segment starts at <paramref name="offset"/>, and its first row in the file; false when
    /// it is not known.
    /// </summary>
    internal bool TryGet(ulong offset, out ChunkGeometry geometry, out int granuleRows, out long firstRow)
    {
        int low = 0;
        int high = _count - 1;
        while (low <= high)
        {
            int middle = (low + high) >>> 1;
            ulong at = _chunks[middle].Offset;
            if (at == offset)
            {
                (_, geometry, granuleRows, firstRow) = _chunks[middle];
                return true;
            }

            if (at < offset)
            {
                low = middle + 1;
            }
            else
            {
                high = middle - 1;
            }
        }

        (geometry, granuleRows, firstRow) = (default, 0, 0);
        return false;
    }

    /// <summary>
    /// The geometry of the columns of <paramref name="tree"/>, a struct of them, whose marks <paramref name="marks"/> gives by
    /// the column's place: each column's chunks, the leaves its layout holds in their order, paired with its marks' chunks,
    /// each first row the rows of the leaves before it; a column whose chunks and marks do not pair is left out, its chunks
    /// read whole. Null when no column pairs. <paramref name="requestBytes"/> is what a request to its store is worth.
    /// </summary>
    internal static GranuleGeometry? Of(LayoutTree tree, IReadOnlyList<ColumnMarks?> marks, long requestBytes)
    {
        LayoutNode root = tree.Root;
        if (root.Encoding != LayoutEncodingId.Struct)
        {
            return null;
        }

        // The leaves counted first, the chunks then placed in an array of that length.
        int count = 0;
        for (int field = 0; field < marks.Count && field < root.ChildCount; field++)
        {
            if (marks[field] is { } column && LeafCount(root.GetChild(field)) == column.Chunks.Length)
            {
                count += column.Chunks.Length;
            }
        }

        if (count == 0)
        {
            return null;
        }

        Chunk[] chunks = new Chunk[count];
        int placed = 0;
        ReadOnlySpan<SegmentSpec> specs = tree.File.SegmentSpecs;
        for (int field = 0; field < marks.Count && field < root.ChildCount; field++)
        {
            if (marks[field] is { } column && LeafCount(root.GetChild(field)) == column.Chunks.Length)
            {
                int c = 0;
                long first = 0;
                Place(root.GetChild(field), column, specs, chunks, ref placed, ref c, ref first);
            }
        }

        if (placed == 0)
        {
            return null;
        }

        // A segment two chunks name, which no writer makes, keeps one of them.
        Span<Chunk> sorted = chunks.AsSpan(0, placed);
        sorted.Sort(static (left, right) => left.Offset.CompareTo(right.Offset));
        return new GranuleGeometry(chunks, placed, requestBytes);
    }

    /// <summary>
    /// The flat chunks of a column's layout, in the order its writer wrote them: under its zones, under its chunking, its codes
    /// under an object dictionary; -1 for a layout of another shape.
    /// </summary>
    private static int LeafCount(LayoutNode node)
    {
        switch (node.Encoding)
        {
            case LayoutEncodingId.Flat:
                return 1;
            case LayoutEncodingId.Chunked:
                int count = 0;
                for (int c = 0; c < node.ChildCount; c++)
                {
                    int leaves = LeafCount(node.GetChild(c));
                    if (leaves < 0)
                    {
                        return -1;
                    }

                    count += leaves;
                }

                return count;
            case LayoutEncodingId.Dict when node.ChildCount == 2:
                return LeafCount(node.GetChild(1));
            case LayoutEncodingId.Zoned or LayoutEncodingId.Stats when node.ChildCount >= 1:
                return LeafCount(node.GetChild(0));
            default:
                return -1;
        }
    }

    /// <summary>
    /// Places the flat chunks of a column's layout that <see cref="LeafCount"/> counts, the <paramref name="c"/>th on, each
    /// of one segment paired with its marks' chunk and its first row, <paramref name="first"/> the rows of the chunks before.
    /// </summary>
    private static void Place(LayoutNode node, ColumnMarks column, ReadOnlySpan<SegmentSpec> specs, Chunk[] into, ref int placed, ref int c, ref long first)
    {
        switch (node.Encoding)
        {
            case LayoutEncodingId.Flat:
                ReadOnlySpan<uint> segments = node.Segments;
                if (segments.Length == 1 && segments[0] < (uint)specs.Length)
                {
                    into[placed++] = new Chunk(specs[(int)segments[0]].Offset, column.Chunks[c], column.GranuleRows, first);
                }

                first += node.RowCount;
                c++;
                return;
            case LayoutEncodingId.Chunked:
                for (int child = 0; child < node.ChildCount; child++)
                {
                    Place(node.GetChild(child), column, specs, into, ref placed, ref c, ref first);
                }

                return;
            case LayoutEncodingId.Dict:
                Place(node.GetChild(1), column, specs, into, ref placed, ref c, ref first);
                return;
            default:
                Place(node.GetChild(0), column, specs, into, ref placed, ref c, ref first);
                return;
        }
    }
}

/// <summary>
/// What one lane of a scan plans of the chunks it reads a part of (spec C, 2.2): for each, the ranges of its region of
/// buffers that the part's granules hold, registered with the split's segments in place of the whole segment, and the plan its
/// batches decode by. A split reads a part of a chunk alone when the scan reads that part of it alone (its rows
/// <paramref name="scanned"/>), or, of a chunk it reads all of, when the blocks <paramref name="live"/> leaves dead within it
/// spare more than the requests its live granules cost read apart (spec D, 4.4). Under a take, the part is the rows it wants
/// of the split's (<paramref name="take"/>, spec C, 3), each cluster of them as the reader decodes it
/// (<see cref="FlatLayoutReader.ClusterGap"/>). A chunk the split wants whole, whose geometry is not known, or whose granules
/// hold most of its bytes is read whole, as before, and once.
/// </summary>
internal sealed class GranulePlans(
    GranuleGeometry geometry, VortexFile file, Scanning.RowSelection? take = null, Compute.BlockMask? live = null, RowRange? scanned = null,
    GranuleScratch? scratch = null)
{
    /// <summary>The share of a chunk's bytes past which its granules are read with the rest of it, in one request (N9).</summary>
    internal const double WholeShare = 0.75;

    /// <summary>The plans a chunk keeps at most, those of the splits registered last: the ones the lane reads next.</summary>
    internal const int PlansPerChunk = 4;

    private readonly ArrayNodeArena _nodes = scratch?.Nodes ?? new ArrayNodeArena();
    private readonly GranuleBytes _planner = scratch?.Planner ?? new GranuleBytes();
    private readonly Dictionary<ulong, List<Plan>> _plans = scratch?.Plans() ?? [];

    // Whether each chunk the scan reads every row of is read by its live granules, by its segment's offset.
    private readonly Dictionary<ulong, bool> _sparse = scratch?.Sparse() ?? [];

    // Where each buffer of the chunk being planned lies in its region, its first entries; the lane's, kept from one scan to
    // the next. A chunk's took an array of its own, at every column of every split.
    private (long Start, long Length)[] _layout = scratch?.Layout ?? [];

    /// <summary>
    /// A part of a chunk read by its granules: its rows, the chunk's tree, the ranges of the chunk's region of buffers read,
    /// that region's length and alignment. A value: the split that reads the part copies it out as it decodes, and a chunk's
    /// plans lie in their list, where each was an object of its own.
    /// </summary>
    internal readonly record struct Plan(int Start, int End, ReadOnlyMemory<byte> Tree, ReadOnlyMemory<(long Start, long End)> Ranges, long RegionLength, byte Alignment);

    /// <summary>
    /// Registers in <paramref name="segments"/> the ranges of the chunk of segment <paramref name="spec"/>, of
    /// <paramref name="rows"/> rows of <paramref name="dtype"/>, that rows <paramref name="part"/> hold, those the take wants
    /// of them under one, and keeps the plan; false when the chunk is read whole.
    /// </summary>
    internal bool TryRegister(in SegmentSpec spec, DType dtype, int rows, RowRange part, SegmentRequestSet segments)
    {
        if (part.IsEmpty || !geometry.TryGet(spec.Offset, out ChunkGeometry chunk, out int granuleRows, out long firstRow))
        {
            return false;
        }

        // The rows of the part a take wants: none, or every one, leave the part as it is.
        RowRange inFile = new RowRange(firstRow + part.Start, firstRow + part.End);
        int wanted = take is null ? 0 : take.CountIn(inFile);
        bool selected = wanted > 0 && wanted < part.Length;
        if ((take is not null && wanted == 0)
            || (!selected && ((part.Start == 0 && part.End >= rows) || (take is null && !Apart(spec, firstRow, rows)))))
        {
            return false;
        }

        (long Start, long Length)[] layout = LayoutOf(chunk.Tree.Span, out _, out long regionLength);
        // A region past what one buffer holds, of a segment of up to 4 GiB, is read whole as the chunk: planned, the read cast
        // its length to an int, checked, and threw the arithmetic's overflow.
        if (regionLength <= 0 || regionLength > spec.Length || regionLength > Array.MaxLength)
        {
            return false;
        }

        ArrayBlobReader.LoadLayout(_nodes, chunk.Tree.Span, file.ResolvedArrayEncodings);
        ArrayNode root = _nodes.Root;
        int start = checked((int)part.Start);
        int count = checked((int)part.Length);
        if (!(selected ? Selected(in root, WidthOf(dtype), rows, inFile, start, wanted, layout, chunk, granuleRows)
                : _planner.TryPlan(in root, WidthOf(dtype), rows, start, count, layout, chunk, granuleRows))
            || _planner.Bytes > WholeShare * spec.Length)
        {
            return false;
        }

        Keep(spec.Offset, start, count, chunk.Tree, regionLength, spec.AlignmentExponent, segments);
        return true;
    }

    /// <summary>
    /// Registers in <paramref name="segments"/> the ranges the planner holds, of the region of the chunk at
    /// <paramref name="offset"/>, and keeps the plan of its rows from <paramref name="start"/>, among the chunk's last.
    /// </summary>
    private void Keep(ulong offset, int start, int count, ReadOnlyMemory<byte> tree, long regionLength, byte alignment, SegmentRequestSet segments)
    {
        ReadOnlySpan<(long Start, long End)> planned = _planner.RangeSpan;
        Memory<(long Start, long End)> ranges = scratch?.Ranges(planned.Length) ?? new (long Start, long End)[planned.Length];
        planned.CopyTo(ranges.Span);
        foreach ((long rangeStart, long rangeEnd) in planned)
        {
            segments.Add(new SegmentSpec(offset + (ulong)rangeStart, checked((uint)(rangeEnd - rangeStart)), 0, 0, 0));
        }

        if (!_plans.TryGetValue(offset, out List<Plan>? held))
        {
            _plans[offset] = held = scratch?.List() ?? new List<Plan>(PlansPerChunk);
        }

        if (held.Count == PlansPerChunk)
        {
            held.RemoveAt(0);
        }

        held.Add(new Plan(start, start + count, tree, ranges, regionLength, alignment));
    }

    /// <summary>
    /// Where each buffer of the blob of tree <paramref name="tree"/> lies in its region, in the lane's array, its first
    /// <paramref name="buffers"/> entries; the region's length.
    /// </summary>
    private (long Start, long Length)[] LayoutOf(ReadOnlySpan<byte> tree, out int buffers, out long regionLength)
    {
        buffers = ArrayBlobReader.BufferLayout(tree, ref _layout, out regionLength);
        if (scratch is not null)
        {
            scratch.Layout = _layout;
        }

        return _layout;
    }

    /// <summary>
    /// Registers in <paramref name="segments"/> the ranges of the shredded key <paramref name="part"/>'s buffers that rows
    /// <paramref name="rows"/> of its chunk hold, the key read as <paramref name="dtype"/>, its typed column, and keeps the
    /// plan (spec E, 4.1): when the split reads the chunk's live granules apart, as a column's by
    /// <see cref="TryRegister"/>. The path map keeps the key's tree and no marks, so an encoding whose geometry needs them,
    /// a text's compressed bytes, leaves the key's range read whole, as a sparse stream, which holds its values alone,
    /// does; false then.
    /// </summary>
    internal bool TryRegisterKey(PathChunk part, DType dtype, RowRange rows, SegmentRequestSet segments, ulong chunk)
    {
        int chunkRows = checked((int)part.Rows);
        SegmentSpec spec = new SegmentSpec(part.Offset, part.Length, part.AlignmentExponent, 0, 0);
        if (part.Length == 0 || dtype.Kind == DTypeKind.Variant || live is null || rows.IsEmpty
            || (rows.Start == 0 && rows.End >= chunkRows) || !Apart(spec, part.FirstRow, chunkRows))
        {
            return false;
        }

        (long Start, long Length)[] layout = LayoutOf(part.Tree.Span, out int buffers, out long regionLength);
        if (regionLength <= 0 || regionLength > part.Length || regionLength > Array.MaxLength)
        {
            return false;
        }

        ArrayBlobReader.LoadLayout(_nodes, part.Tree.Span, file.ResolvedArrayEncodings);
        ArrayNode root = _nodes.Root;
        int start = checked((int)rows.Start);
        int count = checked((int)Math.Min(rows.Length, chunkRows - rows.Start));
        if (!_planner.TryPlan(in root, WidthOf(dtype), chunkRows, start, count, layout, KeyGeometry(part, layout.AsSpan(0, buffers), chunk), checked((int)live.BlockRows))
            || _planner.Bytes > WholeShare * part.Length)
        {
            return false;
        }

        Keep(part.Offset, start, count, part.Tree, regionLength, part.AlignmentExponent, segments);
        return true;
    }

    /// <summary>
    /// Whether the splits of the chunk of segment <paramref name="spec"/>, its rows from <paramref name="firstRow"/>, read
    /// their parts of it apart (spec D, 4.4): when the <c>g</c> granules they read, those in the rows the scan reads that
    /// hold a live block, a share <c>s</c> of its rows, are such that <c>(g − 1)</c> requests more spare less than the
    /// <c>(1 − s)</c> of its bytes they leave. Each split reads its granule apart, a request each, where the chunk read
    /// whole is one; otherwise its splits read it whole, once.
    /// </summary>
    private bool Apart(in SegmentSpec spec, long firstRow, int rows)
    {
        if (scanned is null && live is null)
        {
            return false;
        }

        if (!_sparse.TryGetValue(spec.Offset, out bool sparse))
        {
            int granuleRows = geometry.TryGet(spec.Offset, out _, out int known, out _) ? known : 0;
            _sparse[spec.Offset] = sparse = Sparse(new RowRange(firstRow, firstRow + rows), spec.Length, granuleRows);
        }

        return sparse;
    }

    /// <summary>
    /// Whether the granules of <paramref name="granuleRows"/> rows of <paramref name="chunk"/>, of <paramref name="bytes"/>,
    /// that the scan reads, pay their reads apart: those in the rows it scans that hold a live block, a request each, and
    /// their live rows, against the chunk read whole in one.
    /// </summary>
    private bool Sparse(RowRange chunk, uint bytes, int granuleRows)
    {
        long unit = granuleRows > 0 ? granuleRows : live?.BlockRows ?? chunk.Length;
        long read = 0;
        long readRows = 0;
        for (long at = chunk.Start; at < chunk.End; at += unit)
        {
            RowRange granule = new RowRange(at, Math.Min(chunk.End, at + unit));
            if (scanned is { } range)
            {
                granule = granule.Intersect(range);
            }

            long rows = granule.IsEmpty ? 0 : LiveRows(granule);
            read += rows > 0 ? 1 : 0;
            readRows += rows;
        }

        return read > 0 && readRows < chunk.Length && (read - 1) * (double)geometry.RequestBytes < (1 - ((double)readRows / chunk.Length)) * bytes;
    }

    /// <summary>The rows of <paramref name="rows"/> in live blocks: all of them with no mask.</summary>
    private long LiveRows(RowRange rows)
    {
        if (live is null)
        {
            return rows.Length;
        }

        long blockRows = live.BlockRows;
        long held = 0;
        for (long block = rows.Start / blockRows; block * blockRows < rows.End && block < live.BlockCount; block++)
        {
            if (live.IsLive((int)block))
            {
                held += Math.Min(rows.End, (block + 1) * blockRows) - Math.Max(rows.Start, block * blockRows);
            }
        }

        return held;
    }

    /// <summary>
    /// Plans the <paramref name="wanted"/> rows the take wants of the rows <paramref name="inFile"/>, the part of the chunk
    /// from its row <paramref name="start"/>: their places in the chunk, each cluster of them read as the reader decodes it.
    /// </summary>
    private bool Selected(
        in ArrayNode root, int width, int rows, RowRange inFile, int start, int wanted, (long Start, long Length)[] layout,
        ChunkGeometry chunk, int granuleRows)
    {
        Buffers.Block<int> places = Buffers.Blocks.Rent<int>(wanted);
        try
        {
            Span<int> local = places.AsSpan(0, take!.LocalIndices(inFile, places));
            for (int i = 0; i < local.Length; i++)
            {
                local[i] += start;
            }

            return _planner.TryPlan(in root, width, rows, local, FlatLayoutReader.ClusterGap, layout, chunk, granuleRows);
        }
        finally
        {
            Buffers.Blocks.Return(places);
        }
    }

    /// <summary>
    /// The geometry of the shredded key <paramref name="part"/>, whose buffers lie at <paramref name="layout"/> from its
    /// start, in the chunk of segment offset <paramref name="chunk"/>: its tree, and the marks of the chunk's geometry that fall
    /// on its buffers, each found by where it lies in the file and numbered as the key's tree numbers it. No marks where the
    /// geometry of the chunk is not known.
    /// </summary>
    private ChunkGeometry KeyGeometry(PathChunk part, ReadOnlySpan<(long Start, long Length)> layout, ulong chunk)
    {
        if (!geometry.TryGet(chunk, out ChunkGeometry whole, out _, out _) || whole.Marks.Length == 0)
        {
            return new ChunkGeometry(part.Tree, []);
        }

        (long Start, long Length)[] chunkLayout = ArrayBlobReader.BufferLayout(whole.Tree.Span, out _);
        List<ChunkMark>? marks = null;
        foreach (ChunkMark mark in whole.Marks)
        {
            if ((uint)mark.Buffer >= (uint)chunkLayout.Length)
            {
                continue;
            }

            long at = (long)chunk + chunkLayout[mark.Buffer].Start - (long)part.Offset;
            for (int buffer = 0; buffer < layout.Length; buffer++)
            {
                if (layout[buffer].Start == at)
                {
                    (marks ??= []).Add(new ChunkMark(buffer, mark.Starts));
                    break;
                }
            }
        }

        return new ChunkGeometry(part.Tree, marks is null ? [] : [.. marks]);
    }

    /// <summary>The plan of the chunk of segment offset <paramref name="offset"/> that holds rows <paramref name="rows"/>; null when it is read whole.</summary>
    internal Plan? Find(ulong offset, RowRange rows)
    {
        if (!_plans.TryGetValue(offset, out List<Plan>? held))
        {
            return null;
        }

        for (int p = held.Count - 1; p >= 0; p--)
        {
            if (held[p].Start <= rows.Start && rows.End <= held[p].End)
            {
                return held[p];
            }
        }

        return null;
    }

    /// <summary>The bytes of a value of <paramref name="type"/>, a number or the storage of one; 0 for another type.</summary>
    internal static int WidthOf(DType type) => type.Kind switch
    {
        DTypeKind.Primitive => type.PType.ByteWidth(),
        DTypeKind.Extension => WidthOf(type.StorageType),
        _ => 0,
    };
}

/// <summary>
/// What a lane's granule plans work in (<see cref="GranulePlans"/>), kept by its scan context from one scan to the next: the
/// arena a chunk's tree is loaded into, the planner of its ranges, the plans by chunk. A lane's plans were made again for
/// each scan of each object, an arena of nodes each, a megabyte an ask of a warm question over the logs of a short S1.
/// One lane's plans use it at a time; each takes the dictionaries emptied, and the ranges and lists of the plans before
/// back: a scan's plans are read by its own splits alone.
/// </summary>
internal sealed class GranuleScratch
{
    // The lists of a chunk's plans kept at most: a scan's chunks past them take lists of their own.
    private const int KeptLists = 256;

    // The ranges of a scan's plans the lane's store holds, 16 KiB: a scan's plans past them take arrays of their own.
    private const int KeptRanges = 1024;

    private readonly Dictionary<ulong, List<GranulePlans.Plan>> _plans = [];
    private readonly Dictionary<ulong, bool> _sparse = [];
    private readonly Stack<List<GranulePlans.Plan>> _lists = new Stack<List<GranulePlans.Plan>>();
    private (long Start, long End)[] _ranges = [];
    private int _rangesUsed;

    /// <summary>The arena a chunk's tree is loaded into.</summary>
    internal ArrayNodeArena Nodes { get; } = new ArrayNodeArena();

    /// <summary>The planner of a part's ranges.</summary>
    internal GranuleBytes Planner { get; } = new GranuleBytes();

    /// <summary>Where each buffer of the chunk being planned lies in its region, grown by the plans as they need.</summary>
    internal (long Start, long Length)[] Layout { get; set; } = [];

    /// <summary>The plans by chunk, emptied, the lists of the scan before kept for the chunks of this one.</summary>
    internal Dictionary<ulong, List<GranulePlans.Plan>> Plans()
    {
        foreach (List<GranulePlans.Plan> list in _plans.Values)
        {
            if (_lists.Count < KeptLists)
            {
                list.Clear();
                _lists.Push(list);
            }
        }

        _plans.Clear();
        _rangesUsed = 0;
        return _plans;
    }

    /// <summary>An empty list for a chunk's plans: one the scan before let go, or a new one.</summary>
    internal List<GranulePlans.Plan> List() => _lists.TryPop(out List<GranulePlans.Plan>? list) ? list : new List<GranulePlans.Plan>(GranulePlans.PlansPerChunk);

    /// <summary>
    /// Room for a plan's <paramref name="count"/> ranges, for as long as the scan lasts: in the lane's store while it has
    /// room, which the next scan's plans take again; an array of their own past it. A plan's ranges took an array each.
    /// </summary>
    internal Memory<(long Start, long End)> Ranges(int count)
    {
        if (_rangesUsed + count > KeptRanges)
        {
            return new (long Start, long End)[count];
        }

        if (_ranges.Length == 0)
        {
            _ranges = new (long Start, long End)[KeptRanges];
        }

        Memory<(long Start, long End)> room = _ranges.AsMemory(_rangesUsed, count);
        _rangesUsed += count;
        return room;
    }

    /// <summary>Whether each chunk is read by its live granules, emptied.</summary>
    internal Dictionary<ulong, bool> Sparse()
    {
        _sparse.Clear();
        return _sparse;
    }
}
