using System;
using Vorticity.Buffers;
using Vorticity.Types;
using Vorticity.Types.Numerics;

namespace Vorticity.Arrays.Decoders.Canonical;

/// <summary>Zero-filled canonical nodes, for all-null and zero-row arrays.</summary>
/// <remarks>
/// The recursion walks the dtype rather than any file data, so its depth is the dtype's depth,
/// which parsing has already bounded; the depth budget here is a second guard.
/// </remarks>
internal static class CanonicalFill
{
    private const int Align = CanonicalSupport.MaxRequiredAlignment;
    private const int StackFields = 32;

    /// <summary>
    /// Builds a canonical node of <paramref name="dtype"/> and <paramref name="length"/> rows whose
    /// value bytes are all zero.
    /// </summary>
    /// <param name="context">The decode context owning the arena.</param>
    /// <param name="dtype">The dtype to build.</param>
    /// <param name="length">Row count.</param>
    /// <param name="validity">The validity the result carries.</param>
    /// <returns>The new canonical node's index.</returns>
    /// <exception cref="VortexFormatException">
    /// <paramref name="dtype"/> is a Map or a Union, which have no zeroed canonical form.
    /// </exception>
    internal static int BuildZeroed(
        ArrayDecodeContext context, DType dtype, int length, Validity validity) =>
        BuildZeroed(context.Canonical, context, dtype, length, validity, depth: 1);

    /// <summary>
    /// <see cref="BuildZeroed(ArrayDecodeContext, DType, int, Validity)"/> in an arena outside any
    /// decode: a column a reader adds to a batch it already holds, whose rows were charged against
    /// the ceiling when they were decoded.
    /// </summary>
    /// <param name="arena">The arena that receives the node.</param>
    /// <param name="dtype">The dtype to build.</param>
    /// <param name="length">Row count.</param>
    /// <param name="validity">The validity the result carries.</param>
    /// <returns>The new canonical node's index.</returns>
    /// <exception cref="VortexFormatException">
    /// <paramref name="dtype"/> is a Map or a Union, which have no zeroed canonical form.
    /// </exception>
    internal static int BuildZeroed(CanonicalArena arena, DType dtype, int length, Validity validity) =>
        BuildZeroed(arena, null, dtype, length, validity, depth: 1);

    /// <summary>
    /// Whether a column of <paramref name="dtype"/> may be zero-filled in place of its values: a column of nulls a writer
    /// writes as a constant, values a decoder or a filter does not read. Every dtype
    /// <see cref="BuildZeroed(ArrayDecodeContext, DType, int, Validity)"/> builds but a variant, whose nulls stay in its own
    /// encoding, which another reader may not take as a constant.
    /// </summary>
    /// <param name="dtype">The dtype.</param>
    internal static bool CanBuild(DType dtype) => CanBuild(dtype, depth: 1, variants: false);

    /// <summary>
    /// Whether <see cref="BuildZeroed(ArrayDecodeContext, DType, int, Validity)"/> builds a column of <paramref name="dtype"/>:
    /// every dtype <see cref="CanBuild(DType)"/> takes, and a variant, as the batch a reader hands on for rows it kept none of, which
    /// no writer writes.
    /// </summary>
    /// <param name="dtype">The dtype.</param>
    internal static bool Builds(DType dtype) => CanBuild(dtype, depth: 1, variants: true);

    private static bool CanBuild(DType dtype, int depth, bool variants)
    {
        if (depth > VortexLimits.MaxDTypeDepth)
        {
            return false;
        }

        switch (dtype.Kind)
        {
            case DTypeKind.Null:
            case DTypeKind.Bool:
            case DTypeKind.Primitive:
            case DTypeKind.Decimal:
            case DTypeKind.Utf8:
            case DTypeKind.Binary:
                return true;
            case DTypeKind.Variant:
                return variants;
            case DTypeKind.List:
            case DTypeKind.FixedSizeList:
                return CanBuild(dtype.ElementType, depth + 1, variants);
            case DTypeKind.Extension:
                return CanBuild(dtype.StorageType, depth + 1, variants);
            case DTypeKind.Map:
                return CanBuild(dtype.KeyType, depth + 1, variants) && CanBuild(dtype.ValueType, depth + 1, variants);
            case DTypeKind.Struct:
                for (int i = 0; i < dtype.FieldCount; i++)
                {
                    if (!CanBuild(dtype.GetField(i), depth + 1, variants))
                    {
                        return false;
                    }
                }

                return true;
            default:
                return false;
        }
    }

    private static int BuildZeroed(
        CanonicalArena arena, ArrayDecodeContext? context, DType dtype, int length, Validity validity, int depth)
    {
        VortexLimits.CheckDepth(depth, VortexLimits.MaxDTypeDepth, "Canonical fill");

        if (dtype.IsDefault)
        {
            throw new VortexFormatException("A canonical array cannot be built without a dtype.");
        }

        switch (dtype.Kind)
        {
            case DTypeKind.Null:
                return arena.AddNull(dtype, length);

            case DTypeKind.Bool:
            {
                VortexBuffer bits = Allocate(
                    arena, context, CanonicalSupport.BitmapByteCount(length), Align);
                return arena.AddBool(dtype, length, validity, bits, 0);
            }

            case DTypeKind.Primitive:
            {
                PType ptype = dtype.PType;
                int bytes = ArrayDecodeContext.CheckedMultiply(length, ptype.ByteWidth(), "values");
                return arena.AddPrimitive(
                    dtype, length, validity, ptype,
                    Allocate(arena, context, bytes, Align));
            }

            case DTypeKind.Decimal:
            {
                DecimalStorageType storage = DecimalStorage.ForPrecision(dtype.Precision);
                int bytes = ArrayDecodeContext.CheckedMultiply(
                    length, DecimalStorage.ByteWidth(storage), "decimal values");
                return arena.AddDecimal(
                    dtype, length, validity, storage, dtype.Precision, dtype.Scale,
                    Allocate(arena, context, bytes, Align));
            }

            case DTypeKind.Utf8:
            case DTypeKind.Binary:
            {
                // A zeroed view is the empty view, so no data buffer is needed at all.
                int bytes = ArrayDecodeContext.CheckedMultiply(
                    length, CanonicalSupport.ViewSize, "views");
                VortexBuffer views = Allocate(arena, context, bytes, CanonicalSupport.ViewSize);
                return arena.AddVarBinView(dtype, length, validity, views, default);
            }

            case DTypeKind.List:
            {
                DType element = dtype.ElementType;
                int elements = BuildZeroed(
                    arena, context, element, 0, Validity.FromNullability(element.Nullability), depth + 1);
                int bytes = ArrayDecodeContext.CheckedMultiply(length, 8, "list offsets");
                return arena.AddListView(
                    dtype, length, validity, elements,
                    Allocate(arena, context, bytes, Align), PType.U64,
                    Allocate(arena, context, bytes, Align), PType.U64);
            }

            case DTypeKind.FixedSizeList:
            {
                DType element = dtype.ElementType;
                int count = FixedSizeListDecoder.ElementCount(length, dtype.FixedSize);
                int elements = BuildZeroed(
                    arena, context, element, count, Validity.FromNullability(element.Nullability), depth + 1);
                return arena.AddFixedSizeList(dtype, length, validity, elements, dtype.FixedSize);
            }

            case DTypeKind.Struct:
                return BuildZeroedStruct(arena, context, dtype, length, validity, depth);

            case DTypeKind.Variant:
            {
                // The struct of its metadata and its value wearing the variant dtype, the shape a read delivers, both
                // empty in every row, as a writer leaves a null row's. Their binary dtype is composed in the decode's
                // arena, never in the dtype's own, which may be the file's, shared by every lane that reads it.
                DType binary = (context?.Types ?? new DTypeArena()).Binary(Nullability.NonNullable);
                Span<int> fields = [
                    BuildZeroed(arena, context, binary, length, Validity.NonNullable, depth + 1),
                    BuildZeroed(arena, context, binary, length, Validity.NonNullable, depth + 1)];
                return arena.AddStruct(dtype, length, validity, fields);
            }

            case DTypeKind.Extension:
            {
                DType storage = dtype.StorageType;
                int child = BuildZeroed(arena, context, storage, length, validity, depth + 1);
                return arena.AddExtension(dtype, length, child);
            }

            case DTypeKind.Map:
            {
                // A list view of {key, value} entries that keeps the map dtype, as a read delivers it (MapDecoder), every
                // row empty. The entries' struct is composed in the decode's arena, never in the file's.
                DTypeArena types = context?.Types ?? new DTypeArena();
                Span<int> names = [types.InternName("key"u8), types.InternName("value"u8)];
                Span<DType> fields = [DTypeImport.Into(types, dtype.KeyType), DTypeImport.Into(types, dtype.ValueType)];
                DType entries = types.Struct(names, fields, Nullability.NonNullable);
                int elements = BuildZeroed(arena, context, entries, 0, Validity.NonNullable, depth + 1);
                int bytes = ArrayDecodeContext.CheckedMultiply(length, 8, "map offsets");
                return arena.AddListView(
                    dtype, length, validity, elements,
                    Allocate(arena, context, bytes, Align), PType.U64,
                    Allocate(arena, context, bytes, Align), PType.U64);
            }

            default:
                throw new VortexFormatException(
                    $"There is no zeroed canonical form for a {dtype.Kind} dtype.");
        }
    }

    /// <summary>The arena's zero bytes (<see cref="CanonicalArena.Zeros"/>), charged against the decode's ceiling when there is a decode.</summary>
    private static VortexBuffer Allocate(CanonicalArena arena, ArrayDecodeContext? context, int byteLength, int alignment)
    {
        if (context is not null)
        {
            CanonicalSupport.RequireStandsForWithinBudget(context, byteLength);
        }

        return arena.Zeros(byteLength, alignment);
    }

    private static int BuildZeroedStruct(
        CanonicalArena arena, ArrayDecodeContext? context, DType dtype, int length, Validity validity, int depth)
    {
        int fieldCount = dtype.FieldCount;
        Span<int> stack = stackalloc int[StackFields];
        Scratch<int> scratch = new Scratch<int>(fieldCount, stack);
        try
        {
            Span<int> fields = scratch.Span;
            for (int i = 0; i < fieldCount; i++)
            {
                DType field = dtype.GetField(i);
                fields[i] = BuildZeroed(
                    arena, context, field, length, Validity.FromNullability(field.Nullability), depth + 1);
            }

            return arena.AddStruct(dtype, length, validity, fields);
        }
        finally
        {
            scratch.Dispose();
        }
    }
}
