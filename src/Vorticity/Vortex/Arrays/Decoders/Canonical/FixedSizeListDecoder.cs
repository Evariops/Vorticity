using System;
using Vorticity.Arrays.Metadata;
using Vorticity.Types;

namespace Vorticity.Arrays.Decoders.Canonical;

/// <summary>
/// Decodes <c>vortex.fixed_size_list</c>: positional groups over an elements child of
/// <c>length * list_size</c> values, with an optional validity child after it. The list size is a
/// <c>u32</c>, so the product is checked for overflow; a list size of zero is legal, so nothing
/// here divides by it.
/// </summary>
internal sealed class FixedSizeListDecoder : ArrayDecoder
{
    /// <summary>The wire id, UTF-8.</summary>
    public const string Id = "vortex.fixed_size_list";

    /// <summary>The shared, stateless instance.</summary>
    public static readonly FixedSizeListDecoder Instance = new FixedSizeListDecoder();

    private FixedSizeListDecoder()
    {
    }

    /// <inheritdoc/>
    public override ReadOnlySpan<byte> IdUtf8 => "vortex.fixed_size_list"u8;

    /// <inheritdoc/>
    public override ArrayEncodingId EncodingId => ArrayEncodingId.FixedSizeList;

    /// <summary>Elements a selection lists on the stack before it rents.</summary>
    private const int StackElements = 256;

    /// <inheritdoc/>
    public override int Decode(ArrayDecodeContext context, in ArrayNode node, DType dtype, int length)
    {
        ArgumentNullException.ThrowIfNull(context);

        Require(in node, dtype);
        uint size = dtype.FixedSize;
        int elementsLength = ElementCount(length, size);

        int elementsIndex = context.DecodeChild(in node, 0, dtype.ElementType, elementsLength);
        Validity validity = context.DecodeValidity(in node, 1, dtype.Nullability, length);

        return context.Canonical.AddFixedSizeList(dtype, length, validity, elementsIndex, size);
    }

    /// <inheritdoc/>
    public override bool DecodesRange(ArrayDecodeContext context, in ArrayNode node)
    {
        ArgumentNullException.ThrowIfNull(context);
        return node.ChildCount is 1 or 2 && context.ChildDecodesRange(in node, 0) && context.ValidityDecodesRange(in node, 1);
    }

    /// <inheritdoc/>
    public override bool MaterializesNothing(ArrayDecodeContext context, in ArrayNode node, DType dtype)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Holds(in node, dtype) && context.ChildMaterializesNothing(in node, 0, dtype.ElementType) && context.ValidityMaterializesNothing(in node, 1);
    }

    /// <summary>The rows' elements, a range of the elements child as long as the rows by the list size.</summary>
    /// <inheritdoc/>
    public override int DecodeRange(ArrayDecodeContext context, in ArrayNode node, DType dtype, int length, int start, int count)
    {
        ArgumentNullException.ThrowIfNull(context);

        Require(in node, dtype);
        int elements = Elements(context, in node, dtype, length, start, count);
        Validity validity = context.DecodeValidityRange(in node, 1, dtype.Nullability, length, start, count);
        return context.Canonical.AddFixedSizeList(dtype, count, validity, elements, dtype.FixedSize);
    }

    /// <inheritdoc/>
    public override bool SelectsWithoutFullDecode => true;

    /// <summary>Where the elements select, and the validity: a row is as many elements as the list size, side by side.</summary>
    /// <inheritdoc/>
    public override bool SelectsWithoutFullDecodeOf(ArrayDecodeContext context, in ArrayNode node, DType dtype)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Holds(in node, dtype)
            && context.ChildSelectsWithoutFullDecode(in node, 0, dtype.ElementType)
            && (node.ChildCount == 1 || context.ChildSelectsWithoutFullDecode(in node, 1, context.Types.Bool(Nullability.NonNullable)));
    }

    /// <inheritdoc/>
    /// <remarks>What a row costs is its elements' to say.</remarks>
    public override bool SelectsByRow => false;

    /// <summary>
    /// The wanted rows' elements: one range of them when the rows follow each other, a range the rows are gathered from
    /// when half its rows or more are wanted, and one selection of the elements they name otherwise.
    /// </summary>
    /// <inheritdoc/>
    public override int DecodeSelected(ArrayDecodeContext context, in ArrayNode node, DType dtype, int length, ReadOnlySpan<int> wanted)
    {
        ArgumentNullException.ThrowIfNull(context);

        Require(in node, dtype);
        uint size = dtype.FixedSize;
        int count = wanted.Length;
        if (Dense(wanted, dtype) && DecodesRange(context, in node))
        {
            int first = wanted[0];
            int span = wanted[^1] + 1 - first;
            int range = DecodeRange(context, in node, dtype, length, first, span);
            return span == count ? range : Gather(context, range, first, wanted);
        }

        int elements = size == 0 ? Elements(context, in node, dtype, length, 0, 0) : Selected(context, in node, dtype, length, wanted);
        Validity validity = context.DecodeValiditySelected(in node, 1, dtype.Nullability, length, wanted);
        return context.Canonical.AddFixedSizeList(dtype, count, validity, elements, size);
    }

    /// <summary>The elements of rows <paramref name="start"/> to <paramref name="start"/> + <paramref name="count"/>; none for a list size of zero, whose child has none.</summary>
    private static int Elements(ArrayDecodeContext context, in ArrayNode node, DType dtype, int length, int start, int count)
    {
        uint size = dtype.FixedSize;
        int elementsLength = ElementCount(length, size);
        return size == 0
            ? context.DecodeChild(in node, 0, dtype.ElementType, 0)
            : context.DecodeChildRange(in node, 0, dtype.ElementType, elementsLength, start * (int)size, count * (int)size);
    }

    /// <summary>The elements the wanted rows name, one selection of the elements child.</summary>
    private static int Selected(ArrayDecodeContext context, in ArrayNode node, DType dtype, int length, ReadOnlySpan<int> wanted)
    {
        int elementsLength = ElementCount(length, dtype.FixedSize);
        int size = (int)dtype.FixedSize;
        Span<int> stack = stackalloc int[StackElements];
        using Scratch<int> places = new Scratch<int>(wanted.Length * size, stack);
        Span<int> into = places.Span;
        int at = 0;
        foreach (int row in wanted)
        {
            int start = row * size;
            for (int i = 0; i < size; i++)
            {
                into[at++] = start + i;
            }
        }

        return context.DecodeChildSelected(in node, 0, dtype.ElementType, elementsLength, into);
    }

    /// <summary>
    /// Whether half the rows from the first wanted to the last are wanted, an index an element costing more than the elements
    /// between, and no two of them are <see cref="Layouts.FlatLayoutReader.GapOf"/> apart: a chunk read by its granules
    /// holds the rows between two closer ones, and may not hold those between two further apart.
    /// </summary>
    private static bool Dense(ReadOnlySpan<int> wanted, DType dtype)
    {
        if (wanted.IsEmpty || wanted[^1] + 1 - wanted[0] > 2L * wanted.Length)
        {
            return false;
        }

        int gap = Layouts.FlatLayoutReader.GapOf(dtype);
        for (int i = 1; i < wanted.Length; i++)
        {
            if (wanted[i] - wanted[i - 1] >= gap)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The wanted rows out of the rows decoded from <paramref name="first"/> on.</summary>
    private static int Gather(ArrayDecodeContext context, int range, int first, ReadOnlySpan<int> wanted)
    {
        Span<int> stack = stackalloc int[StackElements];
        using Scratch<int> rebased = new Scratch<int>(wanted.Length, stack);
        Span<int> rows = rebased.Span;
        for (int i = 0; i < rows.Length; i++)
        {
            rows[i] = wanted[i] - first;
        }

        return Compute.CanonicalFilter.Apply(context.Canonical, range, rows);
    }

    private static void Require(in ArrayNode node, DType dtype)
    {
        EncodingMetadata.RequireEmpty(node.Metadata, Id);
        ArrayDecodeContext.RequireBufferCount(node.BufferCount, 0, Id);
        CanonicalSupport.RequireKind(dtype, DTypeKind.FixedSizeList, Id);
        ArrayDecodeContext.RequireChildCount(node.ChildCount, 1, 2, Id);
    }

    /// <summary>Whether the node is a list over its elements, which a question of them takes for granted.</summary>
    private static bool Holds(in ArrayNode node, DType dtype) =>
        node.ChildCount is 1 or 2 && !dtype.IsDefault && dtype.Kind == DTypeKind.FixedSizeList;

    /// <summary><c>length * size</c>, refusing to overflow. Shared with the constant builder.</summary>
    internal static int ElementCount(int length, uint size)
    {
        if (size > int.MaxValue)
        {
            throw new VortexFormatException(
                $"{Id} declares {size} elements per row, which cannot be addressed.");
        }

        return ArrayDecodeContext.CheckedMultiply(length, (int)size, Id + " elements");
    }
}
