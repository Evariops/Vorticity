using System;
using System.Numerics;
using System.Runtime.InteropServices;
using Vorticity.Arrays.Metadata;
using Vorticity.Buffers;
using Vorticity.Types;

namespace Vorticity.Arrays.Decoders.Canonical;

/// <summary>
/// Decodes <c>vortex.list</c> into the canonical <c>ListView</c> form: a list has no canonical
/// form of its own, so the conversion happens in the decoder. The serialized offsets hold
/// <c>n + 1</c> entries while a list view wants <c>n</c> offsets and <c>n</c> sizes, so the first
/// <c>n</c> offsets are reused as they are and only the sizes are materialized.
/// </summary>
internal sealed class ListDecoder : ArrayDecoder
{
    /// <summary>The wire id, UTF-8.</summary>
    public const string Id = "vortex.list";

    /// <summary>The shared, stateless instance.</summary>
    public static readonly ListDecoder Instance = new ListDecoder();

    private ListDecoder()
    {
    }

    /// <inheritdoc/>
    public override ReadOnlySpan<byte> IdUtf8 => "vortex.list"u8;

    /// <inheritdoc/>
    public override ArrayEncodingId EncodingId => ArrayEncodingId.List;

    /// <inheritdoc/>
    public override int Decode(ArrayDecodeContext context, in ArrayNode node, DType dtype, int length)
    {
        ArgumentNullException.ThrowIfNull(context);

        ListMetadata metadata = ListMetadata.Read(node.Metadata);
        ArrayDecodeContext.RequireBufferCount(node.BufferCount, 0, Id);
        CanonicalSupport.RequireKind(dtype, DTypeKind.List, Id);
        ArrayDecodeContext.RequireChildCount(node.ChildCount, 2, 3, Id);

        PType offsetPType = metadata.OffsetPType;

        // Arrow-style list offsets are legitimately signed, so only integerness is required here.
        // Refusing a signed offset type is a patch-index rule, not this one.
        CanonicalSupport.RequireIntegerPType(offsetPType, Id + " offset_ptype");

        int elementsLength = ArrayDecodeContext.CheckedLength(metadata.ElementsLength, Id + " elements_len");
        int offsetCount = ArrayDecodeContext.CheckedLength((ulong)length + 1, Id + " offset count");

        // A list its consumer reads encoded gets its elements as the chunk holds them, a dictionary's codes and values.
        if (context.KeepsEncoding)
        {
            context.KeepEncodingInNext();
        }

        int elementsIndex = context.DecodeChild(in node, 0, dtype.ElementType, elementsLength);
        int offsetsIndex = context.DecodeChild(
            in node, 1, context.Types.Primitive(offsetPType, Nullability.NonNullable), offsetCount);
        Validity validity = context.DecodeValidity(in node, 2, dtype.Nullability, length);

        CanonicalNode offsets = CanonicalSupport.RequirePrimitiveChild(
            context, offsetsIndex, offsetPType, offsetCount, Id + " offsets");

        int width = offsetPType.ByteWidth();
        ReadOnlySpan<byte> offsetBytes = offsets.Values.Span;

        int sizeBytes = ArrayDecodeContext.CheckedMultiply(length, width, Id + " sizes");

        // Uninitialized: the difference loop below writes every size.
        VortexBuffer sizes = CanonicalSupport.AllocateUninitialized(
            context, sizeBytes, CanonicalSupport.MaxRequiredAlignment, out Span<byte> writableSizes);

        long first = CanonicalSupport.ReadInteger(offsetBytes, offsetPType, 0);
        if (first < 0)
        {
            throw new VortexFormatException($"{Id} offsets must not be negative; offset 0 is {first}.");
        }

        Differences(offsetBytes, offsetPType, writableSizes, length);

        long last = CanonicalSupport.ReadInteger(offsetBytes, offsetPType, length);
        if (last > elementsLength)
        {
            throw new VortexFormatException(
                $"{Id} offsets end at {last}, past the {elementsLength}-element child.");
        }

        // The first n offsets are already exactly what a ListView wants; slicing keeps it zero-copy.
        VortexBuffer viewOffsets = offsets.Values.Slice(0, sizeBytes);

        return context.Canonical.AddListView(
            dtype, length, validity, elementsIndex, viewOffsets, offsetPType, sizes, offsetPType);
    }
    /// <summary>Rows a selection's offsets pair on the stack before it rents.</summary>
    private const int StackRows = 128;

    /// <inheritdoc/>
    public override bool SelectsWithoutFullDecode => true;

    /// <summary>
    /// Where the validity selects, and the elements either decode to views of their own buffers, kept whole and borrowed
    /// by every batch, or select themselves, the elements the wanted rows name decoded alone: a selection costs its rows and
    /// not the column's. The offsets select, or are decoded whole once for every batch of the chunk, a few bytes a row.
    /// </summary>
    /// <inheritdoc/>
    public override bool SelectsWithoutFullDecodeOf(ArrayDecodeContext context, in ArrayNode node, DType dtype)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (dtype.IsDefault || dtype.Kind != DTypeKind.List || node.ChildCount is < 2 or > 3)
        {
            return false;
        }

        return (context.ChildMaterializesNothing(in node, 0, dtype.ElementType) || context.ChildSelectsWithoutFullDecode(in node, 0, dtype.ElementType))
            && (node.ChildCount == 2 || context.ChildSelectsWithoutFullDecode(in node, 2, context.Types.Bool(Nullability.NonNullable)));
    }

    /// <summary>
    /// The wanted rows' offsets and each one's next, in one selection of the offsets or out of the offsets decoded whole
    /// once for every batch of the chunk, and the wanted rows' validity. The elements whole when they decode to views of
    /// their own buffers, which the views' offsets point into; otherwise the elements the wanted rows name alone, in one
    /// selection of the elements, and offsets counted afresh over them: no element of a row not wanted decoded.
    /// </summary>
    /// <remarks>
    /// Three rows taken from a chunk of 8 192 stacks of 30 frames decoded the chunk's 245 760 frames, every frame of zstd
    /// inflated, to read 90 of them.
    /// </remarks>
    /// <inheritdoc/>
    public override int DecodeSelected(
        ArrayDecodeContext context, in ArrayNode node, DType dtype, int length, ReadOnlySpan<int> wanted)
    {
        ArgumentNullException.ThrowIfNull(context);

        ListMetadata metadata = ListMetadata.Read(node.Metadata);
        ArrayDecodeContext.RequireBufferCount(node.BufferCount, 0, Id);
        CanonicalSupport.RequireKind(dtype, DTypeKind.List, Id);
        ArrayDecodeContext.RequireChildCount(node.ChildCount, 2, 3, Id);
        PType offsetPType = metadata.OffsetPType;
        CanonicalSupport.RequireIntegerPType(offsetPType, Id + " offset_ptype");
        int elementsLength = ArrayDecodeContext.CheckedLength(metadata.ElementsLength, Id + " elements_len");
        int offsetCount = ArrayDecodeContext.CheckedLength((ulong)length + 1, Id + " offset count");

        // Elements that decode to views are kept whole, which costs a record; any other is narrowed to the rows' below.
        bool narrows = elementsLength > 0
            && !context.ChildMaterializesNothing(in node, 0, dtype.ElementType)
            && context.ChildSelectsWithoutFullDecode(in node, 0, dtype.ElementType);
        int elementsIndex = narrows ? -1 : context.DecodeChild(in node, 0, dtype.ElementType, elementsLength);
        Validity validity = context.DecodeValiditySelected(in node, 2, dtype.Nullability, length, wanted);
        int count = wanted.Length;
        int width = offsetPType.ByteWidth();
        int bytes = ArrayDecodeContext.CheckedMultiply(count, width, Id + " sizes");
        VortexBuffer viewOffsets = CanonicalSupport.AllocateUninitialized(
            context, Math.Max(bytes, width), CanonicalSupport.MaxRequiredAlignment, out Span<byte> writableOffsets);
        VortexBuffer sizes = CanonicalSupport.AllocateUninitialized(
            context, Math.Max(bytes, width), CanonicalSupport.MaxRequiredAlignment, out Span<byte> writableSizes);

        // A row's offsets are its own and the next row's: the wanted rows and the one after each,
        // ascending, a row after a wanted one being its next's start when it is wanted too.
        Span<int> pairStack = stackalloc int[2 * StackRows];
        Span<int> startStack = stackalloc int[StackRows];
        Scratch<int> pairScratch = new Scratch<int>(2 * count, pairStack);
        Scratch<int> startScratch = new Scratch<int>(count, startStack);
        try
        {
            Span<int> pairs = pairScratch.Span;
            Span<int> starts = startScratch.Span;
            int paired = 0;
            for (int i = 0; i < count; i++)
            {
                int row = wanted[i];
                if (paired == 0 || pairs[paired - 1] != row)
                {
                    pairs[paired++] = row;
                }

                starts[i] = paired - 1;
                pairs[paired++] = row + 1;
            }

            // Offsets that take no selection of a few rows, in pco four pages apart, decoded whole and read in place: a row's
            // pair is its own offset and the next.
            DType offsetsType = context.Types.Primitive(offsetPType, Nullability.NonNullable);
            ReadOnlySpan<byte> values;
            if (context.ChildSelectsWithoutFullDecode(in node, 1, offsetsType))
            {
                int offsetsIndex = context.DecodeChildSelected(in node, 1, offsetsType, offsetCount, pairs[..paired]);
                values = CanonicalSupport.RequirePrimitiveChild(context, offsetsIndex, offsetPType, paired, Id + " offsets").Values.Span;
            }
            else
            {
                int offsetsIndex = context.DecodeWholeChild(in node, 1, offsetsType, offsetCount);
                values = CanonicalSupport.RequirePrimitiveChild(context, offsetsIndex, offsetPType, offsetCount, Id + " offsets").Values.Span;
                wanted.CopyTo(starts);
            }

            switch (offsetPType)
            {
                case PType.U8:
                    Spans<byte>(values, starts, wanted, elementsLength, writableOffsets, writableSizes);
                    break;
                case PType.U16:
                    Spans<ushort>(values, starts, wanted, elementsLength, writableOffsets, writableSizes);
                    break;
                case PType.U32:
                    Spans<uint>(values, starts, wanted, elementsLength, writableOffsets, writableSizes);
                    break;
                case PType.U64:
                    Spans<ulong>(values, starts, wanted, elementsLength, writableOffsets, writableSizes);
                    break;
                case PType.I8:
                    Spans<sbyte>(values, starts, wanted, elementsLength, writableOffsets, writableSizes);
                    break;
                case PType.I16:
                    Spans<short>(values, starts, wanted, elementsLength, writableOffsets, writableSizes);
                    break;
                case PType.I32:
                    Spans<int>(values, starts, wanted, elementsLength, writableOffsets, writableSizes);
                    break;
                default:
                    Spans<long>(values, starts, wanted, elementsLength, writableOffsets, writableSizes);
                    break;
            }
        }
        finally
        {
            startScratch.Dispose();
            pairScratch.Dispose();
        }

        if (narrows && Narrowed(context, in node, dtype, count, validity, elementsLength, writableOffsets[..bytes], sizes.Slice(0, bytes), offsetPType) is int narrowed)
        {
            return narrowed;
        }

        if (elementsIndex < 0)
        {
            elementsIndex = context.DecodeChild(in node, 0, dtype.ElementType, elementsLength);
        }

        return context.Canonical.AddListView(
            dtype, count, validity, elementsIndex, viewOffsets.Slice(0, bytes), offsetPType, sizes.Slice(0, bytes), offsetPType);
    }

    /// <summary>Elements a narrowed list lists on the stack before it rents.</summary>
    private const int StackElements = 256;

    /// <summary>
    /// The wanted rows as a list over the elements they name alone, decoded in one selection of the elements child, the
    /// rows' offsets counted afresh from 0 as <c>u32</c>; null when the rows' elements do not come in ascending order, one
    /// row's starting before the one before it ends, which a selection takes no other way: the elements are then decoded
    /// whole.
    /// </summary>
    private static int? Narrowed(
        ArrayDecodeContext context, in ArrayNode node, DType dtype, int count, Validity validity, int elementsLength,
        ReadOnlySpan<byte> offsets, VortexBuffer sizes, PType ptype)
    {
        long named = ptype switch
        {
            PType.U8 => Total<byte>(sizes.Span, count),
            PType.U16 => Total<ushort>(sizes.Span, count),
            PType.U32 => Total<uint>(sizes.Span, count),
            PType.U64 => Total<ulong>(sizes.Span, count),
            PType.I8 => Total<sbyte>(sizes.Span, count),
            PType.I16 => Total<short>(sizes.Span, count),
            PType.I32 => Total<int>(sizes.Span, count),
            _ => Total<long>(sizes.Span, count),
        };

        // Rows that name more elements than the child holds share some, which a selection in order cannot give.
        if (named > elementsLength)
        {
            return null;
        }

        // Rows that name no element still take a child: the first element, which no row reads.
        Span<int> stack = stackalloc int[StackElements];
        using Scratch<int> places = new Scratch<int>((int)Math.Max(named, 1), stack);
        VortexBuffer rebased = CanonicalSupport.AllocateUninitialized(
            context, Math.Max(count, 1) * sizeof(uint), CanonicalSupport.MaxRequiredAlignment, out Span<byte> writable);
        Span<uint> starts = MemoryMarshal.Cast<byte, uint>(writable)[..count];
        bool ascends = ptype switch
        {
            PType.U8 => Place<byte>(offsets, sizes.Span, count, places.Span, starts),
            PType.U16 => Place<ushort>(offsets, sizes.Span, count, places.Span, starts),
            PType.U32 => Place<uint>(offsets, sizes.Span, count, places.Span, starts),
            PType.U64 => Place<ulong>(offsets, sizes.Span, count, places.Span, starts),
            PType.I8 => Place<sbyte>(offsets, sizes.Span, count, places.Span, starts),
            PType.I16 => Place<short>(offsets, sizes.Span, count, places.Span, starts),
            PType.I32 => Place<int>(offsets, sizes.Span, count, places.Span, starts),
            _ => Place<long>(offsets, sizes.Span, count, places.Span, starts),
        };
        if (!ascends)
        {
            return null;
        }

        if (named == 0)
        {
            places.Span[0] = 0;
        }

        int elements = context.DecodeChildSelected(in node, 0, dtype.ElementType, elementsLength, places.Span);
        return context.Canonical.AddListView(dtype, count, validity, elements, rebased.Slice(0, count * sizeof(uint)), PType.U32, sizes, ptype);
    }

    /// <summary>The elements <paramref name="count"/> sizes add up to, each checked against its offsets already.</summary>
    private static long Total<T>(ReadOnlySpan<byte> sizes, int count)
        where T : unmanaged, INumber<T>
    {
        long total = 0;
        foreach (T size in MemoryMarshal.Cast<byte, T>(sizes)[..count])
        {
            total += long.CreateTruncating(size);
        }

        return total;
    }

    /// <summary>
    /// Lists each row's elements into <paramref name="places"/>, in order, and where each row starts among them into
    /// <paramref name="starts"/>; false when a row starts before the one before it ends.
    /// </summary>
    private static bool Place<T>(ReadOnlySpan<byte> offsets, ReadOnlySpan<byte> sizes, int count, Span<int> places, Span<uint> starts)
        where T : unmanaged, INumber<T>
    {
        ReadOnlySpan<T> from = MemoryMarshal.Cast<byte, T>(offsets)[..count];
        ReadOnlySpan<T> lengths = MemoryMarshal.Cast<byte, T>(sizes)[..count];
        int at = 0;
        long end = 0;
        for (int i = 0; i < count; i++)
        {
            long start = long.CreateTruncating(from[i]);
            int size = int.CreateTruncating(lengths[i]);
            starts[i] = (uint)at;
            if (size == 0)
            {
                continue;
            }

            if (start < end)
            {
                return false;
            }

            for (int k = 0; k < size; k++)
            {
                places[at + k] = (int)start + k;
            }

            at += size;
            end = start + size;
        }

        return true;
    }

    /// <summary>
    /// Writes each wanted row's offset and size from the pair of offsets <paramref name="starts"/>
    /// names in <paramref name="values"/>, refusing a pair that does not lie in the elements.
    /// </summary>
    private static void Spans<T>(
        ReadOnlySpan<byte> values, ReadOnlySpan<int> starts, ReadOnlySpan<int> wanted, int elementsLength,
        Span<byte> offsets, Span<byte> sizes)
        where T : unmanaged, INumber<T>
    {
        ReadOnlySpan<T> pairs = MemoryMarshal.Cast<byte, T>(values);
        Span<T> into = MemoryMarshal.Cast<byte, T>(offsets);
        Span<T> lengths = MemoryMarshal.Cast<byte, T>(sizes);
        T limit = T.CreateSaturating(elementsLength);
        for (int i = 0; i < starts.Length; i++)
        {
            T start = pairs[starts[i]];
            T end = pairs[starts[i] + 1];
            if (start < T.Zero || end < start || end > limit)
            {
                throw new VortexFormatException(
                    $"{Id} row {wanted[i]} spans [{start}, {end}) of a {elementsLength}-element child.");
            }

            into[i] = start;
            lengths[i] = end - start;
        }
    }

    /// <summary>
    /// Writes <c>sizes[i] = offsets[i + 1] - offsets[i]</c>, refusing a decreasing pair.
    /// </summary>
    /// <param name="offsets">n + 1 offsets, as <paramref name="ptype"/>.</param>
    /// <param name="ptype">Their physical type.</param>
    /// <param name="sizes">n sizes of room, in the same physical type.</param>
    /// <param name="count">n.</param>
    /// <remarks>
    /// Subtracting each offset from the next is the only per-row work a list decode does, so the
    /// physical type is resolved once, before the loop, instead of per row: what remains is a
    /// shifted subtract over vectors, with the monotonicity check as one <c>LessThanAny</c> per
    /// block. A block that fails it falls to the scalar loop, which raises with the offending index.
    /// </remarks>
    private static void Differences(
        ReadOnlySpan<byte> offsets, PType ptype, Span<byte> sizes, int count)
    {
        switch (ptype)
        {
            case PType.U8:
                Differences<byte>(offsets, sizes, count);
                break;
            case PType.U16:
                Differences<ushort>(offsets, sizes, count);
                break;
            case PType.U32:
                Differences<uint>(offsets, sizes, count);
                break;
            case PType.U64:
                Differences<ulong>(offsets, sizes, count);
                break;
            case PType.I8:
                Differences<sbyte>(offsets, sizes, count);
                break;
            case PType.I16:
                Differences<short>(offsets, sizes, count);
                break;
            case PType.I32:
                Differences<int>(offsets, sizes, count);
                break;
            default:
                Differences<long>(offsets, sizes, count);
                break;
        }
    }

    private static void Differences<T>(ReadOnlySpan<byte> offsets, Span<byte> sizes, int count)
        where T : unmanaged, INumber<T>
    {
        ReadOnlySpan<T> source = MemoryMarshal.Cast<byte, T>(offsets)[..(count + 1)];
        Span<T> destination = MemoryMarshal.Cast<byte, T>(sizes)[..count];

        int i = 0;
        if (Vector.IsHardwareAccelerated)
        {
            int lanes = Vector<T>.Count;
            for (; i <= count - lanes; i += lanes)
            {
                Vector<T> low = Vector.LoadUnsafe(in source[i]);
                Vector<T> high = Vector.LoadUnsafe(in source[i + 1]);
                if (Vector.LessThanAny(high, low))
                {
                    // One pair in this block decreases; the scalar loop below finds which.
                    break;
                }

                (high - low).StoreUnsafe(ref destination[i]);
            }
        }

        for (; i < count; i++)
        {
            T low = source[i];
            T high = source[i + 1];
            if (high < low)
            {
                throw new VortexFormatException(
                    $"{Id} offsets must not decrease; offset {i + 1} is {high} after {low}.");
            }

            destination[i] = high - low;
        }
    }
}
