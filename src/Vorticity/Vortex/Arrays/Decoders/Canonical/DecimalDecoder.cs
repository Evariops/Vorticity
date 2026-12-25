using System;
using Vorticity.Arrays.Metadata;
using Vorticity.Buffers;
using Vorticity.Types;
using Vorticity.Types.Numerics;

namespace Vorticity.Arrays.Decoders.Canonical;

/// <summary>Decodes <c>vortex.decimal</c>: little-endian two's-complement unscaled values.</summary>
/// <remarks>
/// The values buffer's stride is both stated in the node's metadata and derivable from the dtype's
/// precision, and the two have to agree closely enough to be safe: a storage narrower than the
/// precision needs would truncate every value, so it is refused here.
/// </remarks>
internal sealed class DecimalDecoder : ArrayDecoder
{
    /// <summary>The wire id, UTF-8.</summary>
    public const string Id = "vortex.decimal";

    /// <summary>The shared, stateless instance.</summary>
    public static readonly DecimalDecoder Instance = new DecimalDecoder();

    private DecimalDecoder()
    {
    }

    /// <inheritdoc/>
    public override ReadOnlySpan<byte> IdUtf8 => "vortex.decimal"u8;

    /// <inheritdoc/>
    public override ArrayEncodingId EncodingId => ArrayEncodingId.Decimal;

    /// <inheritdoc/>
    public override int Decode(ArrayDecodeContext context, in ArrayNode node, DType dtype, int length)
    {
        ArgumentNullException.ThrowIfNull(context);
        VortexBuffer values = Values(in node, dtype, length, out DecimalStorageType storage, out _);
        Validity validity = context.DecodeValidity(in node, 0, dtype.Nullability, length);
        return context.Canonical.AddDecimal(
            dtype, length, validity, storage, dtype.Precision, dtype.Scale, values);
    }

    /// <inheritdoc/>
    public override bool DecodesRange(ArrayDecodeContext context, in ArrayNode node)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.ValidityDecodesRange(in node, 0);
    }

    /// <inheritdoc/>
    public override bool MaterializesNothing(ArrayDecodeContext context, in ArrayNode node, DType dtype)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.ValidityMaterializesNothing(in node, 0);
    }

    /// <summary>A window onto the values buffer: no byte moves, whatever the range.</summary>
    /// <inheritdoc/>
    public override int DecodeRange(
        ArrayDecodeContext context, in ArrayNode node, DType dtype, int length, int start, int count)
    {
        ArgumentNullException.ThrowIfNull(context);
        VortexBuffer values = Values(in node, dtype, length, out DecimalStorageType storage, out int width);
        Validity validity = context.DecodeValidityRange(in node, 0, dtype.Nullability, length, start, count);
        return context.Canonical.AddDecimal(
            dtype, count, validity, storage, dtype.Precision, dtype.Scale,
            values.Slice((int)((long)start * width), (int)((long)count * width)));
    }

    /// <inheritdoc/>
    public override bool SelectsWithoutFullDecode => true;

    /// <summary>The wanted values gathered out of the buffer as it lies, and the wanted rows' validity.</summary>
    /// <inheritdoc/>
    public override int DecodeSelected(
        ArrayDecodeContext context, in ArrayNode node, DType dtype, int length, ReadOnlySpan<int> wanted)
    {
        ArgumentNullException.ThrowIfNull(context);
        VortexBuffer values = Values(in node, dtype, length, out DecimalStorageType storage, out int width);
        Validity validity = context.DecodeValiditySelected(in node, 0, dtype.Nullability, length, wanted);
        VortexBuffer gathered = CanonicalSupport.GatherFixed(context, values, width, length, wanted, Id);
        return context.Canonical.AddDecimal(
            dtype, wanted.Length, validity, storage, dtype.Precision, dtype.Scale, gathered);
    }

    /// <summary>The node's values, every row of them, checked against its dtype and its length.</summary>
    private static VortexBuffer Values(
        in ArrayNode node, DType dtype, int length, out DecimalStorageType storage, out int width)
    {
        DecimalMetadata metadata = DecimalMetadata.Read(node.Metadata);
        ArrayDecodeContext.RequireBufferCount(node.BufferCount, 1, Id);
        CanonicalSupport.RequireKind(dtype, DTypeKind.Decimal, Id);

        storage = metadata.ValuesType;
        DecimalStorageType required = DecimalStorage.ForPrecision(dtype.Precision);
        width = DecimalStorage.ByteWidth(storage);
        if (width < DecimalStorage.ByteWidth(required))
        {
            throw new VortexFormatException(
                $"{Id} stores {storage} values, which cannot hold a decimal of precision " +
                $"{dtype.Precision}; {required} is the narrowest legal storage.");
        }

        VortexBuffer values = node.GetBuffer(0);
        CanonicalSupport.RequireExactBuffer(values, length, width, Id + " values");
        return values;
    }
}
