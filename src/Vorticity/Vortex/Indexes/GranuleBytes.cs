using System;
using System.Collections.Generic;
using Vorticity.Arrays;
using Vorticity.Arrays.Metadata;
using Vorticity.Types;

namespace Vorticity.Indexes;

/// <summary>
/// The bytes of a chunk a decode of a range of its rows reads, from its tree and its marks alone: what a read of a few
/// granules fetches instead of the whole chunk, each a range of the chunk's region of buffers.
/// </summary>
/// <remarks>
/// <para>
/// Each encoding says where a range of its rows lies by its geometry: a packing's rows lie in blocks of 1 024, each
/// <c>128 × w</c> bytes; a plain column's rows <c>width</c> bytes each; a frame of reference, a zigzag, an extension, a
/// decimal's or a timestamp's parts, the left and right parts of ALP-RD hold their rows in their children; a list of a fixed
/// size holds each row's elements side by side in its child, and booleans a bit a row; a dictionary's
/// codes hold the rows, and its values are read whole, as every row may name any of them; FSST's compressed bytes lie
/// between the starts its marks give, and its lengths and offsets are columns of integers of their own. Patches,
/// validities, symbol tables, a constant's value are small and read whole. A variant's parts, its metadata and values and
/// its shredded keys, and a struct's fields hold its rows each, every one walked over them where the read asks for it
/// (<see cref="Variants"/>); a run-end encoding's runs, few where it is chosen, are read whole, which its decode searches.
/// </para>
/// <para>
/// An encoding whose geometry is not known here makes the chunk be read whole: the plan is a hint for the reads, and a
/// decode that reads a byte the plan left out would read whatever the arena left there, without an error, so the plan
/// holds every byte the range decode touches or it gives up. What says each encoding's geometry is each decoder's
/// <c>DecodeRange</c>, read again here: the dataset's reads of a few granules, checked against LINQ, take every
/// encoding the plan walks, and are what tells a decoder changed without this.
/// </para>
/// <para>
/// A zigzag walks as a frame of reference does, the same branch; a column of nulls holds no buffer.
/// </para>
/// </remarks>
internal sealed class GranuleBytes
{
    private readonly List<(long Start, long End)> _ranges = [];
    private (long Start, long Length)[] _layout = [];
    private ChunkGeometry _geometry;
    private int _granuleRows;

    /// <summary>The ranges of the region the last plan reads, sorted and merged.</summary>
    internal IReadOnlyList<(long Start, long End)> Ranges => _ranges;

    // Where each buffer of the chunk being planned lies in its region (LayoutOf), kept from one chunk to the next, and how
    // many of its entries are the chunk's: those past them are an earlier chunk's.
    private (long Start, long Length)[] _layoutRoom = [];
    private int _layoutBuffers;

    // The entries of the layout being planned that are the chunk's buffers.
    private int _buffers;

    /// <summary>
    /// Where each buffer of the blob of tree <paramref name="tree"/> lies in its region, its first <paramref name="buffers"/>
    /// entries, in an array the planner keeps from one chunk to the next: valid until it is asked again. The region's
    /// length. A chunk's layout took an array of its own, at every column of every split or span.
    /// </summary>
    /// <exception cref="VortexFormatException">The tree is malformed, or declares a buffer compression.</exception>
    internal (long Start, long Length)[] LayoutOf(ReadOnlySpan<byte> tree, out int buffers, out long regionLength)
    {
        buffers = ArrayBlobReader.BufferLayout(tree, ref _layoutRoom, out regionLength);
        _layoutBuffers = buffers;
        return _layoutRoom;
    }

    /// <summary>The ranges of the last plan, as a span of the planner's list: valid until it plans again.</summary>
    internal ReadOnlySpan<(long Start, long End)> RangeSpan => System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_ranges);

    /// <summary>The bytes the last plan reads.</summary>
    internal long Bytes { get; private set; }

    /// <summary>
    /// Whether a variant's parts and a struct's fields are walked, for a read that decodes one range of the chunk: each range
    /// decodes its run-end children whole again, where a chunk read whole decodes them once for every batch of a scan. A
    /// week of a user's rows over S2's logs (T9) took 45 % more processor time when its second pass planned them, its bytes
    /// the same.
    /// </summary>
    internal bool Variants { get; init; }

    /// <summary>
    /// Plans the read of rows <c>[start, start + count)</c> of a chunk of <paramref name="rows"/> rows whose tree
    /// <paramref name="root"/> was loaded over its region, its values of the shape <paramref name="values"/>; false when an
    /// encoding's geometry is not known, and the chunk is read whole.
    /// </summary>
    internal bool TryPlan(
        in ArrayNode root, ValueShape values, int rows, int start, int count, (long Start, long Length)[] layout, ChunkGeometry geometry,
        int granuleRows)
    {
        Begin(layout, geometry, granuleRows);
        if (!Range(in root, values, rows, start, count))
        {
            return false;
        }

        Merge();
        return true;
    }

    /// <summary>
    /// Plans the read of the rows <paramref name="wanted"/>, ascending, as a decode of each cluster of them reads it: rows
    /// closer than <paramref name="gap"/> one range, from the first to the last; false as <see cref="TryPlan(in ArrayNode,
    /// ValueShape, int, int, int, ValueTuple{long, long}[], ChunkGeometry, int)"/> is.
    /// </summary>
    internal bool TryPlan(
        in ArrayNode root, ValueShape values, int rows, ReadOnlySpan<int> wanted, int gap, (long Start, long Length)[] layout,
        ChunkGeometry geometry, int granuleRows)
    {
        Begin(layout, geometry, granuleRows);
        if (wanted.IsEmpty)
        {
            return false;
        }

        int first = 0;
        for (int i = 1; i <= wanted.Length; i++)
        {
            if (i < wanted.Length && wanted[i] - wanted[i - 1] < gap)
            {
                continue;
            }

            if (!Range(in root, values, rows, wanted[first], wanted[i - 1] + 1 - wanted[first]))
            {
                return false;
            }

            first = i;
        }

        Merge();
        return true;
    }

    /// <summary>
    /// What reading the ranges planned last weighs in bytes: theirs, and between one and the next the bytes that lie there,
    /// which their store reads across, or <paramref name="requestBytes"/>, what a request to it is worth, where that is less.
    /// </summary>
    internal long Weight(long requestBytes)
    {
        long weight = Bytes;
        for (int i = 1; i < _ranges.Count; i++)
        {
            weight += Math.Min(_ranges[i].Start - _ranges[i - 1].End, requestBytes);
        }

        return weight;
    }

    private void Begin((long Start, long Length)[] layout, ChunkGeometry geometry, int granuleRows)
    {
        _ranges.Clear();
        _layout = layout;
        _buffers = ReferenceEquals(layout, _layoutRoom) ? _layoutBuffers : layout.Length;
        _geometry = geometry;
        _granuleRows = granuleRows;
        Bytes = 0;
    }

    private bool Range(in ArrayNode root, ValueShape values, int rows, int start, int count) =>
        count > 0 && start >= 0 && (long)start + count <= rows && Walk(in root, values, rows, start, count);

    private bool Walk(in ArrayNode node, ValueShape values, int length, int start, int count)
    {
        int width = values.Width;
        switch (node.Encoding)
        {
            case ArrayEncodingId.FastLanesBitPacked:
            {
                BitPackedMetadata metadata = BitPackedMetadata.Read(node.Metadata);
                int bitWidth = (int)metadata.BitWidth;
                if (bitWidth > 0 && node.BufferCount >= 1)
                {
                    long blockBytes = 128L * bitWidth;
                    long first = ((long)metadata.Offset + start) / 1024;
                    long last = ((long)metadata.Offset + start + count - 1) / 1024;
                    Buffer(in node, 0, first * blockBytes, (last + 1) * blockBytes);
                }

                // Patches and validity, whole.
                WholeChildren(in node, 0);
                return true;
            }

            case ArrayEncodingId.FastLanesFor:
            case ArrayEncodingId.ZigZag:
                if (node.ChildCount != 1)
                {
                    return false;
                }

                WholeBuffers(in node);
                ArrayNode encoded = node.GetChild(0);
                return Walk(in encoded, values, length, start, count);

            case ArrayEncodingId.Extension:
                if (node.ChildCount != 1)
                {
                    return false;
                }

                ArrayNode storage = node.GetChild(0);
                return Walk(in storage, values, length, start, count);

            case ArrayEncodingId.Alp:
            {
                if (node.ChildCount < 1)
                {
                    return false;
                }

                ArrayNode integers = node.GetChild(0);
                WholeChildren(in node, 1);
                return Walk(in integers, values, length, start, count);
            }

            case ArrayEncodingId.AlpRd:
            {
                // The codes of the left parts and the right parts hold the rows, each of its width; the patches whole.
                int entries = AlpRdMetadata.CountDictionaryEntries(node.Metadata);
                if (node.ChildCount < 2 || width <= 0 || entries > AlpRdMetadata.TypicalDictionaryLength)
                {
                    return false;
                }

                Span<uint> dictionary = stackalloc uint[AlpRdMetadata.TypicalDictionaryLength];
                AlpRdMetadata metadata = AlpRdMetadata.Read(node.Metadata, dictionary[..entries]);
                ArrayNode left = node.GetChild(0);
                ArrayNode right = node.GetChild(1);
                WholeChildren(in node, 2);
                return Walk(in left, new ValueShape(metadata.LeftPartsPType.ByteWidth()), length, start, count)
                    && Walk(in right, values, length, start, count);
            }

            case ArrayEncodingId.Primitive:
                if (node.BufferCount >= 1 && width > 0)
                {
                    Buffer(in node, 0, (long)start * width, ((long)start + count) * width);
                    WholeChildren(in node, 0);
                }
                else
                {
                    // Values of a width the walk does not know, a part of a variant's: read whole.
                    Whole(in node);
                }

                return true;

            case ArrayEncodingId.Variant:
            case ArrayEncodingId.ParquetVariant:
            case ArrayEncodingId.Struct:
            {
                if (!Variants)
                {
                    return false;
                }

                // Each child holds the node's rows, a part of a variant or a field, at a width the walk does not know.
                WholeBuffers(in node);
                for (int c = 0; c < node.ChildCount; c++)
                {
                    ArrayNode part = node.GetChild(c);
                    if (!Walk(in part, default, length, start, count))
                    {
                        return false;
                    }
                }

                return true;
            }

            case ArrayEncodingId.Bool:
            {
                if (node.BufferCount != 1)
                {
                    return false;
                }

                // A bit a row, from the array's first; validity, whole.
                long bit = (long)BoolMetadata.Read(node.Metadata).Offset + start;
                Buffer(in node, 0, bit >> 3, (bit + count + 7) >> 3);
                WholeChildren(in node, 0);
                return true;
            }

            case ArrayEncodingId.FixedSizeList:
            {
                // As many elements a row as the list is long, side by side; validity, whole.
                if (node.ChildCount is not (1 or 2) || values.List.IsDefault)
                {
                    return false;
                }

                uint size = values.List.FixedSize;
                ArrayNode elements = node.GetChild(0);
                WholeChildren(in node, 1);
                return size == 0
                    || ((long)length * size <= int.MaxValue
                        && Walk(in elements, ValueShape.Of(values.List.ElementType), length * (int)size, start * (int)size, count * (int)size));
            }

            case ArrayEncodingId.RunEnd:
                Whole(in node);
                return true;

            case ArrayEncodingId.Dict:
            {
                if (node.ChildCount != 2)
                {
                    return false;
                }

                DictMetadata metadata = DictMetadata.Read(node.Metadata);
                ArrayNode codes = node.GetChild(0);
                ArrayNode entries = node.GetChild(1);
                Whole(in entries);
                return Walk(in codes, new ValueShape(metadata.CodesPType.ByteWidth()), length, start, count);
            }

            case ArrayEncodingId.DecimalByteParts:
            {
                if (node.ChildCount != 1)
                {
                    return false;
                }

                DecimalBytePartsMetadata metadata = DecimalBytePartsMetadata.Read(node.Metadata);
                ArrayNode part = node.GetChild(0);
                return Walk(in part, new ValueShape(metadata.ZerothChildPType.ByteWidth()), length, start, count);
            }

            case ArrayEncodingId.DateTimeParts:
            {
                if (node.ChildCount != 3)
                {
                    return false;
                }

                DateTimePartsMetadata metadata = DateTimePartsMetadata.Read(node.Metadata);
                ArrayNode days = node.GetChild(0);
                ArrayNode seconds = node.GetChild(1);
                ArrayNode subseconds = node.GetChild(2);
                return Walk(in days, new ValueShape(metadata.DaysPType.ByteWidth()), length, start, count)
                    && Walk(in seconds, new ValueShape(metadata.SecondsPType.ByteWidth()), length, start, count)
                    && Walk(in subseconds, new ValueShape(metadata.SubsecondsPType.ByteWidth()), length, start, count);
            }

            case ArrayEncodingId.Fsst:
            {
                if (node.BufferCount != 3 || node.ChildCount < 2)
                {
                    return false;
                }

                FsstMetadata metadata = FsstMetadata.Read(node.Metadata);

                // The symbol table, whole; the compressed bytes between the marks of the range's granules.
                Buffer(in node, 0, 0, long.MaxValue);
                Buffer(in node, 1, 0, long.MaxValue);
                if (!Marked(in node, 2, start, count))
                {
                    return false;
                }

                ArrayNode lengths = node.GetChild(0);
                ArrayNode offsets = node.GetChild(1);
                WholeChildren(in node, 2);
                return Walk(in lengths, new ValueShape(metadata.UncompressedLengthsPType.ByteWidth()), length, start, count)
                    && Walk(in offsets, new ValueShape(metadata.CodesOffsetsPType.ByteWidth()), length + 1, start, count + 1);
            }

            case ArrayEncodingId.Zstd:
                return Frames(in node, width, start, count);

            case ArrayEncodingId.Constant:
            case ArrayEncodingId.Sequence:
            case ArrayEncodingId.Null:
                Whole(in node);
                return true;

            default:
                return false;
        }
    }

    /// <summary>
    /// The frames of a zstd node that hold the range's values, each a buffer, and its dictionary: a node with no validity,
    /// whose rows are its values, counted frame by frame. A node with nulls holds the valid rows' values alone, which only
    /// its validity places, and is read whole.
    /// </summary>
    private bool Frames(in ArrayNode node, int width, int start, int count)
    {
        if (node.ChildCount != 0)
        {
            return false;
        }

        Buffers.Block<ZstdFrameMetadata> table = Buffers.Blocks.Rent<ZstdFrameMetadata>(Math.Max(node.BufferCount, 1));
        try
        {
            ZstdMetadata metadata = ZstdMetadata.Read(node.Metadata, table.AsSpan(0, node.BufferCount));
            int first = metadata.DictionarySize != 0 ? 1 : 0;
            if (first + metadata.FrameCount != node.BufferCount)
            {
                return false;
            }

            if (first == 1)
            {
                Buffer(in node, 0, 0, long.MaxValue);
            }

            long covered = 0;
            long end = (long)start + count;
            for (int frame = 0; frame < metadata.FrameCount && covered < end; frame++)
            {
                long values = table[frame].ValueCount != 0
                    ? (long)table[frame].ValueCount
                    : width > 0 ? (long)table[frame].UncompressedSize / width : -1;
                if (values < 0)
                {
                    return false;
                }

                if (covered + values > start)
                {
                    Buffer(in node, first + frame, 0, long.MaxValue);
                }

                covered += values;
            }

            return true;
        }
        finally
        {
            Buffers.Blocks.Return(table);
        }
    }

    /// <summary>Every buffer of <paramref name="node"/> and of the nodes under it.</summary>
    private void Whole(in ArrayNode node)
    {
        WholeBuffers(in node);
        WholeChildren(in node, 0);
    }

    private void WholeBuffers(in ArrayNode node)
    {
        for (int b = 0; b < node.BufferCount; b++)
        {
            Buffer(in node, b, 0, long.MaxValue);
        }
    }

    private void WholeChildren(in ArrayNode node, int first)
    {
        for (int c = first; c < node.ChildCount; c++)
        {
            ArrayNode child = node.GetChild(c);
            Whole(in child);
        }
    }

    /// <summary>Bytes <c>[from, to)</c> of the node's buffer <paramref name="local"/>, cut to the buffer.</summary>
    private void Buffer(in ArrayNode node, int local, long from, long to)
    {
        int global = node.Arena.GlobalBufferIndex(node.Record.FirstBuffer + local);
        if ((uint)global >= (uint)_buffers)
        {
            // The layout's room is longer than the chunk's buffers: an entry past them is another chunk's.
            throw new VortexFormatException($"A node of the chunk's tree names buffer {global} of a chunk of {_buffers}.");
        }

        (long start, long length) = _layout[global];
        from = Math.Clamp(from, 0, length);
        to = Math.Clamp(to, from, length);
        if (to > from)
        {
            _ranges.Add((start + from, start + to));
        }
    }

    /// <summary>The bytes of the range's granules in a buffer of variable length, by its marks; false when it has none.</summary>
    private bool Marked(in ArrayNode node, int local, int start, int count)
    {
        int global = node.Arena.GlobalBufferIndex(node.Record.FirstBuffer + local);
        foreach (ChunkMark mark in _geometry.Marks)
        {
            if (mark.Buffer != global)
            {
                continue;
            }

            int first = start / _granuleRows;
            int last = (start + count - 1) / _granuleRows;
            if (first >= mark.Starts.Length)
            {
                return false;
            }

            long to = last + 1 < mark.Starts.Length ? mark.Starts[last + 1] : long.MaxValue;
            Buffer(in node, local, mark.Starts[first], to);
            return true;
        }

        return false;
    }

    /// <summary>The ranges sorted, and those that touch or overlap joined.</summary>
    private void Merge()
    {
        _ranges.Sort(static (a, b) => a.Start.CompareTo(b.Start));
        int kept = 0;
        for (int i = 0; i < _ranges.Count; i++)
        {
            (long start, long end) = _ranges[i];
            if (kept > 0 && start <= _ranges[kept - 1].End)
            {
                _ranges[kept - 1] = (_ranges[kept - 1].Start, Math.Max(_ranges[kept - 1].End, end));
            }
            else
            {
                _ranges[kept++] = (start, end);
            }
        }

        _ranges.RemoveRange(kept, _ranges.Count - kept);
        long bytes = 0;
        foreach ((long start, long end) in _ranges)
        {
            bytes += end - start;
        }

        Bytes = bytes;
    }
}

/// <summary>What a column's values are, as far as the place of a row's bytes depends on it.</summary>
/// <param name="Width">The bytes of a value, a number or the storage of one; 0 for another type.</param>
/// <param name="List">The type of a list of a fixed size, whose size its encoding does not say; the default for another type.</param>
internal readonly record struct ValueShape(int Width, DType List = default)
{
    /// <summary>The shape of the values of <paramref name="type"/>, an extension's its storage's.</summary>
    internal static ValueShape Of(DType type) => type.Kind switch
    {
        DTypeKind.Primitive => new ValueShape(type.PType.ByteWidth()),
        DTypeKind.Extension => Of(type.StorageType),
        DTypeKind.FixedSizeList => new ValueShape(0, type),
        _ => default,
    };
}
