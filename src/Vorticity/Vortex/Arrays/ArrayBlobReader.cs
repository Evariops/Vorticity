using System;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using Vorticity.Buffers;
using Vorticity.Serialization.Schemas;

namespace Vorticity.Arrays;

/// <summary>
/// Turns a segment into a populated <see cref="ArrayNodeArena"/>, zero-copy for the data buffers.
/// </summary>
/// <remarks>
/// The blob is read backwards from its length trailer, because the padding that precedes the
/// trailing FlatBuffer is recorded nowhere and cannot be walked over forwards; the FlatBuffer
/// itself carries no file identifier to look for. Buffer padding accumulates from the start of the
/// segment: writers derive it from the blob's offset within the file but record what they actually
/// wrote, and the leading zero-length buffer they emit for maximum alignment contributes neither
/// bytes nor an entry to find.
/// </remarks>
internal static class ArrayBlobReader
{
    /// <summary>
    /// The normal case: <paramref name="segment"/> is
    /// <c>[padding][buffer 0]...[Array flatbuffer][u32 fb length]</c>.
    /// </summary>
    /// <param name="arena">The arena to populate. It is <see cref="ArrayNodeArena.Reset"/> first.</param>
    /// <param name="segment">The whole array-blob segment.</param>
    /// <param name="encodings">
    /// Maps the <c>u16</c> spec index to a resolved id, i.e. the file's <c>array_specs</c> mapped
    /// through <see cref="EncodingRegistry.ResolveArray"/> at open.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="arena"/> is null.</exception>
    /// <exception cref="VortexFormatException">The blob is malformed in any way.</exception>
    /// <exception cref="VortexUnsupportedException">A buffer declares a compression we do not implement.</exception>
    public static void Load(
        ArrayNodeArena arena,
        VortexBuffer segment,
        ReadOnlySpan<ArrayEncodingId> encodings)
    {
        ArgumentNullException.ThrowIfNull(arena);

        // 1. The u32 trailer must be there at all.
        if (segment.Length < 4)
        {
            ArraysThrow.Format(
                $"Array blob is {segment.Length} bytes; at least 4 are needed for the FlatBuffer " +
                "length trailer.");
        }

        ReadOnlySpan<byte> bytes = segment.Span;
        uint fbLength = BinaryPrimitives.ReadUInt32LittleEndian(bytes[^4..]);

        // 2. `4 + fbLength` in 64 bits: a u32 close to 4 GiB would wrap a 32-bit sum back into range.
        if ((long)fbLength + 4 > segment.Length)
        {
            ArraysThrow.Format(
                $"Array blob declares a {fbLength}-byte FlatBuffer but only " +
                $"{segment.Length - 4} bytes precede its length trailer.");
        }

        // 3. Located from the end: the padding in front of it is recorded nowhere.
        int regionLength = segment.Length - 4 - (int)fbLength;
        ReadOnlySpan<byte> flatBuffer = bytes.Slice(regionLength, (int)fbLength);
        LoadCore(arena, flatBuffer, segment.Slice(0, regionLength), encodings, buffers: true);
    }

    /// <summary>
    /// The <c>vortex.flat</c> inlined variant: the <c>Array</c> FlatBuffer came from the layout's
    /// <c>array_encoding_tree</c> metadata and <paramref name="segment"/> is read from offset 0 as
    /// the buffer region.
    /// </summary>
    /// <param name="arena">The arena to populate. It is <see cref="ArrayNodeArena.Reset"/> first.</param>
    /// <param name="arrayTree">The <c>Array</c> FlatBuffer bytes, copied into the arena.</param>
    /// <param name="segment">The segment holding the data buffers.</param>
    /// <param name="encodings">Spec index to resolved id, as for the other overload.</param>
    /// <remarks>
    /// The segment bytes are byte-identical to the normal case - the writer still appends the
    /// FlatBuffer and the <c>u32</c>, and an inlined tree is byte equal to the tail of its own
    /// segment - so this is the same walk with a different FlatBuffer source, not a second
    /// algorithm.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="arena"/> is null.</exception>
    /// <exception cref="VortexFormatException">The blob is malformed in any way.</exception>
    /// <exception cref="VortexUnsupportedException">A buffer declares a compression we do not implement.</exception>
    public static void Load(
        ArrayNodeArena arena,
        ReadOnlySpan<byte> arrayTree,
        VortexBuffer segment,
        ReadOnlySpan<ArrayEncodingId> encodings)
    {
        ArgumentNullException.ThrowIfNull(arena);
        LoadCore(arena, arrayTree, segment, encodings, buffers: true);
    }

    /// <summary>
    /// The tree alone, for a caller that asks what a chunk was written as and reads none of its
    /// values: its nodes, their encodings, metadata and statistics, and no buffer.
    /// </summary>
    /// <param name="arena">The arena to populate. It is <see cref="ArrayNodeArena.Reset"/> first.</param>
    /// <param name="arrayTree">
    /// The <c>Array</c> FlatBuffer, from the layout's <c>array_encoding_tree</c> metadata or from
    /// the tail of the segment, copied into the arena.
    /// </param>
    /// <param name="encodings">Spec index to resolved id, as for the other overloads.</param>
    /// <exception cref="ArgumentNullException"><paramref name="arena"/> is null.</exception>
    /// <exception cref="VortexFormatException">The tree is malformed in any way.</exception>
    public static void LoadTree(
        ArrayNodeArena arena,
        ReadOnlySpan<byte> arrayTree,
        ReadOnlySpan<ArrayEncodingId> encodings)
    {
        ArgumentNullException.ThrowIfNull(arena);
        LoadCore(arena, arrayTree, default, encodings, buffers: false);
    }

    /// <summary>
    /// The tree and where its nodes' buffers lie, for a caller that plans which of a chunk's bytes to read before it reads
    /// any (<see cref="Indexes.GranuleBytes"/>): its nodes, their encodings, metadata and buffer references, each buffer bound
    /// to nothing, so that a read of one finds it empty.
    /// </summary>
    /// <param name="arena">The arena to populate. It is <see cref="ArrayNodeArena.Reset"/> first.</param>
    /// <param name="arrayTree">The <c>Array</c> FlatBuffer, copied into the arena.</param>
    /// <param name="encodings">Spec index to resolved id, as for the other overloads.</param>
    /// <exception cref="ArgumentNullException"><paramref name="arena"/> is null.</exception>
    /// <exception cref="VortexFormatException">The tree is malformed in any way.</exception>
    public static void LoadLayout(
        ArrayNodeArena arena,
        ReadOnlySpan<byte> arrayTree,
        ReadOnlySpan<ArrayEncodingId> encodings)
    {
        ArgumentNullException.ThrowIfNull(arena);
        LoadCore(arena, arrayTree, default, encodings, buffers: true, bound: false);
    }

    private static void LoadCore(
        ArrayNodeArena arena,
        ReadOnlySpan<byte> flatBuffer,
        VortexBuffer region,
        ReadOnlySpan<ArrayEncodingId> encodings,
        bool buffers,
        bool bound = true)
    {
        arena.Reset();

        if (flatBuffer.Length < 4)
        {
            ArraysThrow.Format(
                $"An Array FlatBuffer of {flatBuffer.Length} bytes cannot hold a root offset.");
        }

        // The arena keeps its own copy so that node metadata and statistics - which are (offset,
        // length) pairs into these bytes - never depend on the caller's span staying alive or
        // staying put. It is one memcpy of a tree that is at most a few hundred bytes, and it is
        // what makes the inlined variant safe without pinning.
        Span<byte> tree = arena.BeginTree(flatBuffer.Length);
        flatBuffer.CopyTo(tree);
        ReadOnlySpan<byte> treeSpan = arena.TreeSpan;

        // Forward-only uoffsets exclude cycles but not sharing: two parents may resolve to one
        // child table, so the node graph is a directed acyclic graph and depth alone cannot bound
        // the walk. This budget is what stops it.
        int tableBudget = VortexLimits.MaxFlatBufferTables;
        ArrayView view = ArrayView.Root(treeSpan, ref tableBudget);

        if (buffers && bound)
        {
            ResolveBuffers(arena, view, region);
        }
        else if (buffers)
        {
            // Each buffer referenced and bound to nothing: a plan reads where they lie, never their bytes.
            for (int i = 0; i < view.Buffers.Length; i++)
            {
                arena.AddGlobalBuffer(default);
            }
        }

        // Two more budgets, on the work the arena is made to do. The table budget bounds how many
        // tables are visited, not how much they materialize: one shared child re-expanded under
        // many parents turns a tiny file into megabytes of records and buffer index lists, so depth
        // and table count together are not enough. Both bounds are derived from the FlatBuffer's
        // own byte accounting rather than invented, so neither can reject a well-formed file:
        //
        //   * a node costs at least 8 bytes - four for its own soffset and four for the slot that
        //     points at it (its parent's children vector, or the Array table's `root`) - so a tree
        //     cannot hold more than length/8 + 1 of them;
        //   * a buffer index costs 2 bytes in its node's `buffers` vector, so a tree cannot hold
        //     more than length/2 + 1 of them.
        //
        // Exceeding either means the graph is a shared-child one being re-expanded, not a tree.
        int nodeBudget = (flatBuffer.Length / 8) + 1;
        int indexBudget = (flatBuffer.Length / 2) + 1;

        int root = arena.ReserveNodes(1);
        Fill(arena, view.Root_, root, 1, encodings, treeSpan, buffers, ref nodeBudget, ref indexBudget);
        arena.SetRoot(root);
    }

    /// <summary>
    /// Where each buffer of a blob lies in its region, from its tree alone: what a read of a few of a chunk's bytes plans
    /// before it reads any, and the region's length, the buffers' end.
    /// </summary>
    /// <param name="arrayTree">The blob's <c>Array</c> FlatBuffer.</param>
    /// <param name="regionLength">The bytes the buffers take, their padding included.</param>
    /// <returns>Each buffer's start and length, in the blob's order.</returns>
    /// <exception cref="VortexFormatException">The tree is malformed, or declares a buffer compression.</exception>
    internal static (long Start, long Length)[] BufferLayout(ReadOnlySpan<byte> arrayTree, out long regionLength)
    {
        int tableBudget = VortexLimits.MaxFlatBufferTables;
        ArrayView view = ArrayView.Root(arrayTree, ref tableBudget);
        ReadOnlySpan<BufferSpec> specs = view.Buffers;
        (long Start, long Length)[] layout = new (long, long)[specs.Length];
        regionLength = Place(specs, layout);
        return layout;
    }

    /// <summary>
    /// <see cref="BufferLayout(ReadOnlySpan{byte}, out long)"/> into <paramref name="layout"/>, a caller's array it grows when
    /// short, kept from one chunk to the next: its first entries, as many as it returns.
    /// </summary>
    /// <exception cref="VortexFormatException">The tree is malformed, or declares a buffer compression.</exception>
    internal static int BufferLayout(ReadOnlySpan<byte> arrayTree, ref (long Start, long Length)[] layout, out long regionLength)
    {
        int tableBudget = VortexLimits.MaxFlatBufferTables;
        ArrayView view = ArrayView.Root(arrayTree, ref tableBudget);
        ReadOnlySpan<BufferSpec> specs = view.Buffers;
        if (layout.Length < specs.Length)
        {
            layout = new (long, long)[Math.Max(specs.Length, Math.Max(8, layout.Length * 2))];
        }

        regionLength = Place(specs, layout);
        return specs.Length;
    }

    /// <summary>Each of <paramref name="specs"/>' start and length in their region, into <paramref name="layout"/>: the region's length.</summary>
    private static long Place(ReadOnlySpan<BufferSpec> specs, Span<(long Start, long Length)> layout)
    {
        long offset = 0;
        for (int i = 0; i < specs.Length; i++)
        {
            ref readonly BufferSpec spec = ref specs[i];
            if (spec.Compression != (byte)BufferCompression.None)
            {
                ThrowBufferCompression(i, spec.Compression);
            }

            _ = VortexLimits.CheckAlignmentExponent(spec.AlignmentExponent);
            long start = offset + spec.Padding;
            layout[i] = (start, spec.Length);
            offset = start + spec.Length;
        }

        return offset;
    }

    private static void ResolveBuffers(ArrayNodeArena arena, ArrayView view, VortexBuffer region)
    {
        ReadOnlySpan<BufferSpec> specs = view.Buffers;
        ReadOnlySpan<byte> regionBytes = region.Span;

        // `offset` starts at 0 relative to the segment, not at the segment's file offset. The
        // writer computed padding from the file offset but recorded what it actually wrote, so the
        // reader accumulates - reaching for the file offset here is off-by-padding on every
        // multi-buffer array.
        long offset = 0;
        for (int i = 0; i < specs.Length; i++)
        {
            ref readonly BufferSpec spec = ref specs[i];

            if (spec.Compression != (byte)BufferCompression.None)
            {
                ThrowBufferCompression(i, spec.Compression);
            }

            // An unchecked u8 exponent would let a file demand an alignment of 2^255.
            int alignmentExponent = spec.AlignmentExponent;
            _ = VortexLimits.CheckAlignmentExponent(spec.AlignmentExponent);

            long start = offset + spec.Padding;
            long end = start + spec.Length;
            if (end > regionBytes.Length)
            {
                ArraysThrow.Format(
                    $"Array buffer {i} spans [{start}, {end}) of a {regionBytes.Length}-byte " +
                    "buffer region.");
            }

            // FromPinned rather than region.Slice: Slice keeps the segment's declared alignment
            // exponent, and every consumer that reinterprets these bytes needs the buffer's own.
            // The bytes are owner-backed (mapped pages or an aligned pinned block), so they are
            // pinned in the sense FromPinned requires.
            arena.AddGlobalBuffer(
                VortexBuffer.FromPinned(regionBytes.Slice((int)start, (int)spec.Length), alignmentExponent));

            offset = end;
        }
    }

    private static void Fill(
        ArrayNodeArena arena,
        ArrayNodeView node,
        int slot,
        int depth,
        ReadOnlySpan<ArrayEncodingId> encodings,
        ReadOnlySpan<byte> treeSpan,
        bool buffers,
        ref int nodeBudget,
        ref int indexBudget)
    {
        // Semantic array depth, a budget distinct from the FlatBuffers table count.
        VortexLimits.CheckDepth(depth, VortexLimits.MaxArrayDepth, "Array");

        ushort specIndex = node.Encoding;
        if (specIndex >= encodings.Length)
        {
            // Not an unknown component but a structurally inconsistent file: there is no id text
            // to name, so deferring the resolution would have nothing to resolve later.
            ArraysThrow.Format(
                $"Array node names encoding spec {specIndex}; the footer declares " +
                $"{encodings.Length}.");
        }

        ReadOnlySpan<byte> metadata = node.Metadata;
        int metadataOffset = -1;
        if (!metadata.IsEmpty)
        {
            metadataOffset = InTree(treeSpan, metadata, "ArrayNode.metadata");
        }

        // A tree loaded without its buffers keeps no reference to them.
        ReadOnlySpan<ushort> bufferIndices = buffers ? node.BufferIndices : default;
        int childCount = node.ChildCount;

        Charge(ref nodeBudget, 1 + childCount, "nodes");
        Charge(ref indexBudget, bufferIndices.Length, "buffer references");

        int globalBuffers = arena.GlobalBufferCount;
        int firstBuffer = arena.NodeBufferIndexCount;
        for (int i = 0; i < bufferIndices.Length; i++)
        {
            int global = bufferIndices[i];

            // Validated at load rather than at use: a node with no buffers legitimately has an
            // absent vector, and an index past the global list must never reach GetBuffer.
            if (global >= globalBuffers)
            {
                ArraysThrow.Format(
                    $"Array node buffer index {global} is outside the blob's {globalBuffers} " +
                    "declared buffers.");
            }

            arena.AddNodeBufferIndex(global);
        }

        int statsIndex = -1;
        if (node.HasStats)
        {
            statsIndex = arena.AddStats(ReadStats(node.Stats, treeSpan));
        }

        int firstChild = arena.ReserveNodes(childCount);

        arena.SetRecord(
            slot,
            new ArrayNodeRecord(
                specIndex,
                encodings[specIndex],
                metadataOffset,
                metadata.Length,
                firstChild,
                childCount,
                firstBuffer,
                bufferIndices.Length,
                statsIndex));

        for (int i = 0; i < childCount; i++)
        {
            Fill(
                arena,
                node.GetChild(i),
                firstChild + i,
                depth + 1,
                encodings,
                treeSpan,
                buffers,
                ref nodeBudget,
                ref indexBudget);
        }
    }

    private static ArrayStatsRecord ReadStats(ArrayStatsView view, ReadOnlySpan<byte> treeSpan)
    {
        ArrayStatsRecord record = default;

        ReadOnlySpan<byte> min = view.MinBytes;
        if (!min.IsEmpty)
        {
            record.MinOffset = InTree(treeSpan, min, "ArrayStats.min");
            record.MinLength = min.Length;
        }

        record.MinPrecision = view.MinPrecision;

        ReadOnlySpan<byte> max = view.MaxBytes;
        if (!max.IsEmpty)
        {
            record.MaxOffset = InTree(treeSpan, max, "ArrayStats.max");
            record.MaxLength = max.Length;
        }

        record.MaxPrecision = view.MaxPrecision;

        ReadOnlySpan<byte> sum = view.SumBytes;
        if (!sum.IsEmpty)
        {
            record.SumOffset = InTree(treeSpan, sum, "ArrayStats.sum");
            record.SumLength = sum.Length;
        }

        // These fields are optional on the wire, where absent means unknown rather than false or
        // zero, so presence and value are carried as separate bits.
        if (view.TryGetIsSorted(out bool isSorted))
        {
            record.Flags |= ArrayStatsRecord.FlagIsSorted;
            if (isSorted)
            {
                record.Flags |= ArrayStatsRecord.ValueIsSorted;
            }
        }

        if (view.TryGetIsStrictSorted(out bool isStrictSorted))
        {
            record.Flags |= ArrayStatsRecord.FlagIsStrictSorted;
            if (isStrictSorted)
            {
                record.Flags |= ArrayStatsRecord.ValueIsStrictSorted;
            }
        }

        if (view.TryGetIsConstant(out bool isConstant))
        {
            record.Flags |= ArrayStatsRecord.FlagIsConstant;
            if (isConstant)
            {
                record.Flags |= ArrayStatsRecord.ValueIsConstant;
            }
        }

        if (view.TryGetNullCount(out ulong nullCount))
        {
            record.Flags |= ArrayStatsRecord.FlagNullCount;
            record.NullCount = nullCount;
        }

        if (view.TryGetUncompressedSizeInBytes(out ulong uncompressed))
        {
            record.Flags |= ArrayStatsRecord.FlagUncompressedSize;
            record.UncompressedSizeInBytes = uncompressed;
        }

        if (view.TryGetNanCount(out ulong nanCount))
        {
            record.Flags |= ArrayStatsRecord.FlagNanCount;
            record.NanCount = nanCount;
        }

        return record;
    }

    /// <summary>Byte offset of <paramref name="slice"/> inside the arena's FlatBuffer copy.</summary>
    private static int InTree(ReadOnlySpan<byte> treeSpan, ReadOnlySpan<byte> slice, string what)
    {
        long offset = SchemaThrow.InBufferOffset(treeSpan, slice);
        if (offset < 0 || offset + slice.Length > treeSpan.Length)
        {
            ArraysThrow.Format($"{what} escapes the Array FlatBuffer.");
        }

        return (int)offset;
    }

    private static void Charge(ref int budget, int units, string what)
    {
        budget -= units;
        if (budget < 0)
        {
            ThrowWorkBudget(what);
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    [DoesNotReturn]
    private static void ThrowWorkBudget(string what) =>
        throw new VortexFormatException(
            $"The array node tree expands to more {what} than its FlatBuffer has room to declare; " +
            "it is a shared-child DAG, not a tree.");

    /// <summary>
    /// Refuses a compressed buffer. Not a deferral: buffer-level compression is declared by the
    /// schema and implemented by nothing.
    /// </summary>
    /// <remarks>
    /// Writers emit "no compression" and no reader consults this field; the schema names an
    /// algorithm without saying whether the bytes are a raw block or a frame, and records no
    /// decompressed length anywhere, so a decoder could only be written by inventing both.
    /// Refusing is also the safer of the two behaviours, since a reader that ignored the field
    /// would take these bytes for data and return silent garbage.
    /// </remarks>
    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    [DoesNotReturn]
    private static void ThrowBufferCompression(int index, byte compression) =>
        throw new VortexUnsupportedException(
            compression == (byte)BufferCompression.LZ4
                ? "lz4"
                : compression.ToString(System.Globalization.CultureInfo.InvariantCulture),
            VortexComponentKind.Compression,
            $"Array buffer {index} declares compression, which no Vortex release implements: " +
            "the format defines neither its framing nor a decompressed length, so the bytes " +
            "cannot be decoded without inventing both.");
}
