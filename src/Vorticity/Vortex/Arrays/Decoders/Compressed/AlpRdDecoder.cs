using System;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Buffers.Binary;
using Vorticity.Arrays.Decoders.Canonical;
using Vorticity.Arrays.Metadata;
using Vorticity.Buffers;
using Vorticity.Types;

namespace Vorticity.Arrays.Decoders.Compressed;

/// <summary>
/// Decodes <c>vortex.alprd</c> into the float array it encodes: the encoding for values that use
/// their full precision and so have no short decimal form. Their bit pattern is cut in two at a
/// width the encoder chose, the high part coming from a tiny dictionary of recurring patterns and
/// the low part stored as it is, so decoding a row is one dictionary lookup, one shift and one or.
/// </summary>
/// <remarks>
/// <para>
/// The combined word is reinterpreted as the float, not converted, so every bit pattern survives,
/// NaN payloads and negative zero included; that is what makes the encoding lossless where scaling
/// would have to carry a patch for every value.
/// </para>
/// <para>
/// The children are the left parts and the right parts, followed by the patch indices and patch
/// values when the metadata declares patches. A patch here replaces a left part rather than a whole
/// float, so it takes effect before the combine; this decoder achieves that by recombining the
/// patched row from the right part it already holds, instead of mutating an intermediate buffer.
/// </para>
/// <para>
/// A code past the end of the dictionary is a format error on both the patched and the unpatched
/// path: no conformant writer emits one, and for a reader of untrusted input decoding it to
/// something plausible is worse than refusing the file.
/// </para>
/// </remarks>
internal sealed class AlpRdDecoder : ArrayDecoder
{
    /// <summary>The wire id.</summary>
    public const string Id = "vortex.alprd";

    /// <summary>The left-parts dictionary holds at most this many patterns.</summary>
    private const int MaxDictionarySize = 8;

    /// <summary>The shared, stateless instance.</summary>
    public static readonly AlpRdDecoder Instance = new AlpRdDecoder();

    private AlpRdDecoder()
    {
    }

    /// <inheritdoc/>
    public override ReadOnlySpan<byte> IdUtf8 => "vortex.alprd"u8;

    /// <inheritdoc/>
    public override ArrayEncodingId EncodingId => ArrayEncodingId.AlpRd;

    /// <inheritdoc/>
    public override bool SelectsWithoutFullDecode => true;

    /// <inheritdoc/>
    public override int Decode(ArrayDecodeContext context, in ArrayNode node, DType dtype, int length)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Core(context, in node, dtype, length, wanted: default, selective: false, start: 0, count: length);
    }

    /// <inheritdoc/>
    public override bool DecodesRange(ArrayDecodeContext context, in ArrayNode node)
    {
        ArgumentNullException.ThrowIfNull(context);
        return node.ChildCount >= 2 && context.ChildDecodesRange(in node, 0) && context.ChildDecodesRange(in node, 1);
    }

    /// <summary>
    /// The two children's range, combined, with the patches of the range applied: the patch set is
    /// read whole for each range, as ALP reads its own, since a patch index is a position in the
    /// node's row space.
    /// </summary>
    /// <inheritdoc/>
    public override int DecodeRange(
        ArrayDecodeContext context, in ArrayNode node, DType dtype, int length, int start, int count)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Core(context, in node, dtype, length, wanted: default, selective: false, start, count);
    }

    /// <summary>
    /// ALP-RD is pointwise, so a take reaches straight through it to the two children underneath.
    /// </summary>
    /// <remarks>
    /// <para>
    /// One output row comes from one input row, which is the only property a selective decode
    /// needs: the rows nobody asked for are never combined and, where the children can honour a
    /// selection, never decoded. The selection reaches both children unchanged, since they live in
    /// this node's row space. Without it, a take of a handful of rows costs a whole scan of the
    /// node.
    /// </para>
    /// <para>
    /// Patches need care: a patch replaces a left part, so the patched row is recombined with the
    /// right part it already has, which after a selective decode sits at the selected index rather
    /// than at the one the file names.
    /// </para>
    /// </remarks>
    public override int DecodeSelected(
        ArrayDecodeContext context, in ArrayNode node, DType dtype, int length,
        ReadOnlySpan<int> wanted)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Core(context, in node, dtype, length, wanted, selective: true, start: 0, count: wanted.Length);
    }

    private static int Core(
        ArrayDecodeContext context, in ArrayNode node, DType dtype, int length,
        ReadOnlySpan<int> wanted, bool selective, int start, int count)
    {
        bool ranged = !selective && (start != 0 || count != length);
        ArrayDecodeContext.RequireBufferCount(node.BufferCount, 0, Id);
        if (dtype.Kind != DTypeKind.Primitive || dtype.PType is not (PType.F32 or PType.F64))
        {
            CompressedThrow.Format($"{Id} decodes f32 or f64; this node's dtype is {dtype}.");
        }

        // Bounded before it is read, so the dictionary lands on the stack whatever the file says.
        // A message carrying more entries than the encoding allows is refused rather than served
        // from a heap allocation sized by a file-supplied count.
        int dictionaryEntries = AlpRdMetadata.CountDictionaryEntries(node.Metadata);
        if (dictionaryEntries > MaxDictionarySize)
        {
            CompressedThrow.Format(
                $"{Id} carries {dictionaryEntries} left-parts dictionary entries; the encoding " +
                $"allows at most {MaxDictionarySize}.");
        }

        Span<uint> storage = stackalloc uint[MaxDictionarySize];
        Span<uint> dictionary = storage[..dictionaryEntries];
        AlpRdMetadata metadata = AlpRdMetadata.Read(node.Metadata, dictionary);

        bool isSingle = dtype.PType == PType.F32;
        int width = isSingle ? sizeof(float) : sizeof(double);
        int bits = width * 8;

        // The combine shifts a left part by this width in a value of `bits` bits; at or past that
        // width the shift has no meaningful result, so the declared width is bounded here.
        if (metadata.RightBitWidth >= (uint)bits)
        {
            CompressedThrow.Format(
                $"{Id} declares right_bit_width = {metadata.RightBitWidth} for a {bits}-bit float.");
        }

        int dictionaryLength = CheckDictionaryLength(metadata);
        PType leftPType = metadata.LeftPartsPType;
        if (!leftPType.IsUnsignedInteger())
        {
            CompressedThrow.Format(
                $"{Id}'s left_parts_ptype is {leftPType.Name()}; the codes must be unsigned.");
        }

        int expectedChildren = metadata.HasPatches ? 4 : 2;
        ArrayDecodeContext.RequireChildCount(node.ChildCount, expectedChildren, Id);

        // The children live in this node's row space -- one row each per row here -- so a selection
        // or a range reaches them unchanged, and whether they can honour it positionally is their
        // business.
        int produced = selective ? wanted.Length : count;

        DType leftType = context.Types.Primitive(leftPType, dtype.Nullability);
        int leftIndex = selective
            ? context.DecodeChildSelected(in node, 0, leftType, length, wanted)
            : ranged
                ? context.DecodeChildRange(in node, 0, leftType, length, start, count)
                : context.DecodeChild(in node, 0, leftType, length);
        CanonicalNode left = CanonicalSupport.RequirePrimitiveChild(
            context, leftIndex, leftPType, produced, Id + " left_parts");

        PType rightPType = isSingle ? PType.U32 : PType.U64;
        DType rightType = context.Types.Primitive(rightPType, Nullability.NonNullable);
        int rightIndex = selective
            ? context.DecodeChildSelected(in node, 1, rightType, length, wanted)
            : ranged
                ? context.DecodeChildRange(in node, 1, rightType, length, start, count)
                : context.DecodeChild(in node, 1, rightType, length);
        CanonicalNode right = CanonicalSupport.RequirePrimitiveChild(
            context, rightIndex, rightPType, produced, Id + " right_parts");

        int total = ArrayDecodeContext.CheckedMultiply(produced, width, Id + " values");

        // Uninitialized: `Combine` casts the destination to exactly `produced` elements of `width`
        // bytes -- which is `total` -- and assigns every one of them. `ApplyLeftPartPatches` only
        // ever overwrites rows the combine already wrote. The one path that stops short is
        // `ThrowCode`, and it throws: the buffer is never reachable from a decode that failed.
        VortexBuffer output = CanonicalSupport.AllocateUninitialized(
            context, total, width, out Span<byte> destination);

        Combine(
            left.Values.Span, leftPType, right.Values.Span, destination, produced,
            dictionary[..dictionaryLength], (int)metadata.RightBitWidth, isSingle, wanted, start);

        if (metadata.HasPatches)
        {
            ApplyLeftPartPatches(
                context, in node, length, in metadata, leftPType, right.Values.Span, destination,
                (int)metadata.RightBitWidth, isSingle, wanted, selective, start, produced);
        }

        return context.Canonical.AddPrimitive(dtype, produced, left.Validity, dtype.PType, output);
    }

    /// <summary>
    /// <c>destination[i] = (dictionary[code[i]] &lt;&lt; rightBitWidth) | right[i]</c>, written as
    /// the float's own bit pattern.
    /// </summary>
    private static void Combine(
        ReadOnlySpan<byte> left,
        PType leftPType,
        ReadOnlySpan<byte> right,
        Span<byte> destination,
        int length,
        ReadOnlySpan<uint> dictionary,
        int rightBitWidth,
        bool isSingle,
        ReadOnlySpan<int> wanted,
        int start)
    {
        // The physical type of the left parts and the output width are properties of the node, so
        // they are resolved once here rather than asked about on every row; the loop body is then a
        // gather from a handful of dictionary entries, a shift and an or.
        switch (leftPType)
        {
            case PType.U8:
                CombineCodes<byte>(left, right, destination, length, dictionary, rightBitWidth, isSingle, wanted, start);
                break;
            case PType.U16:
                CombineCodes<ushort>(left, right, destination, length, dictionary, rightBitWidth, isSingle, wanted, start);
                break;
            case PType.U32:
                CombineCodes<uint>(left, right, destination, length, dictionary, rightBitWidth, isSingle, wanted, start);
                break;
            default:
                CombineCodes<ulong>(left, right, destination, length, dictionary, rightBitWidth, isSingle, wanted, start);
                break;
        }
    }

    private static void CombineCodes<TCode>(
        ReadOnlySpan<byte> left,
        ReadOnlySpan<byte> right,
        Span<byte> destination,
        int length,
        ReadOnlySpan<uint> dictionary,
        int rightBitWidth,
        bool isSingle,
        ReadOnlySpan<int> wanted,
        int start)
        where TCode : unmanaged
    {
        ReadOnlySpan<TCode> codes = MemoryMarshal.Cast<byte, TCode>(left)[..length];

        // The dictionary is pre-shifted once: it holds a handful of entries while the loop below
        // runs once per row, so the shift belongs here and not in the body. A code out of range
        // still reaches `ThrowCode`, since the table is only ever indexed after that test.
        //
        // Each branch keeps its own table rather than sharing a wide one. C# masks a shift count by
        // the operand's width, so shifting in a narrow type and shifting in a wide one before
        // narrowing give different values once the declared right bit width reaches the narrow
        // width -- and that width comes from the file. Each branch therefore pre-shifts at exactly
        // the width its body works in.
        //
        // Every code is checked before any is combined, in one pass a vector does many codes at a
        // time: the combine is then a lookup, an or and a store a row, with no test and no call in
        // its body -- a call the loop might make, however rare, keeps its state on the stack.
        int bad = FirstOutOfRange(codes, (uint)dictionary.Length);
        if (bad >= 0)
        {
            ThrowCode(Row(bad, wanted, start), Widen(codes[bad]), dictionary.Length);
        }

        ref TCode code = ref MemoryMarshal.GetReference(codes);

        // The dictionary holds MaxDictionarySize entries at most, and every code is in range by now:
        // the whole table is one AVX-512 register, and one permute looks up a vector of rows, eight
        // doubles or sixteen singles, where the loop below looks up one. The tables are sized to the
        // register; the entries past the dictionary are never selected.
        if (isSingle)
        {
            Span<uint> shifted = stackalloc uint[2 * MaxDictionarySize];
            for (int i = 0; i < dictionary.Length; i++)
            {
                shifted[i] = unchecked(dictionary[i] << rightBitWidth);
            }

            ref uint table = ref MemoryMarshal.GetReference(shifted);
            ref uint low = ref MemoryMarshal.GetReference(MemoryMarshal.Cast<byte, uint>(right)[..length]);
            ref uint target = ref MemoryMarshal.GetReference(MemoryMarshal.Cast<byte, uint>(destination)[..length]);
            int row = 0;
            if (Avx512F.IsSupported && typeof(TCode) != typeof(ulong))
            {
                Vector512<uint> lookup = Vector512.LoadUnsafe(ref table);
                for (; row <= length - 16; row += 16)
                {
                    (Avx512F.PermuteVar16x32(lookup, Codes16(ref Unsafe.Add(ref code, row))) | Vector512.LoadUnsafe(ref low, (nuint)row))
                        .StoreUnsafe(ref target, (nuint)row);
                }
            }
            else if (Avx2.IsSupported && typeof(TCode) != typeof(ulong))
            {
                // The eight entries are one 256-bit register on AVX2: eight rows a permute.
                Vector256<uint> lookup = Vector256.LoadUnsafe(ref table);
                for (; row <= length - 8; row += 8)
                {
                    (Avx2.PermuteVar8x32(lookup, Codes8x32(ref Unsafe.Add(ref code, row))) | Vector256.LoadUnsafe(ref low, (nuint)row))
                        .StoreUnsafe(ref target, (nuint)row);
                }
            }

            for (; row < length; row++)
            {
                Unsafe.Add(ref target, row) = unchecked(
                    Unsafe.Add(ref table, (nint)Widen(Unsafe.Add(ref code, row))) | Unsafe.Add(ref low, row));
            }

            return;
        }

        Span<ulong> wideShifted = stackalloc ulong[MaxDictionarySize];
        for (int i = 0; i < dictionary.Length; i++)
        {
            wideShifted[i] = unchecked((ulong)dictionary[i] << rightBitWidth);
        }

        ref ulong wideTable = ref MemoryMarshal.GetReference(wideShifted);
        ref ulong wide = ref MemoryMarshal.GetReference(MemoryMarshal.Cast<byte, ulong>(right)[..length]);
        ref ulong output = ref MemoryMarshal.GetReference(MemoryMarshal.Cast<byte, ulong>(destination)[..length]);
        int at = 0;
        if (Avx512F.IsSupported)
        {
            Vector512<ulong> lookup = Vector512.LoadUnsafe(ref wideTable);
            for (; at <= length - 8; at += 8)
            {
                (Avx512F.PermuteVar8x64(lookup, Codes8(ref Unsafe.Add(ref code, at))) | Vector512.LoadUnsafe(ref wide, (nuint)at))
                    .StoreUnsafe(ref output, (nuint)at);
            }
        }
        else if (Avx2.IsSupported && typeof(TCode) != typeof(ulong))
        {
            // The eight entries of 64 bits are two registers of their halves on AVX2: each code twice in the 32-bit
            // lanes of its row, a permute of the low halves and one of the high, blended into the row's 64 bits.
            Span<uint> halves = stackalloc uint[2 * MaxDictionarySize];
            for (int i = 0; i < MaxDictionarySize; i++)
            {
                ulong entry = Unsafe.Add(ref wideTable, i);
                (halves[i], halves[MaxDictionarySize + i]) = ((uint)entry, (uint)(entry >> 32));
            }

            Vector256<uint> lows = Vector256.Create<uint>(halves[..MaxDictionarySize]);
            Vector256<uint> highs = Vector256.Create<uint>(halves[MaxDictionarySize..]);
            for (; at <= length - 4; at += 4)
            {
                Vector256<uint> four = Codes4x64(ref Unsafe.Add(ref code, at));
                Vector256<uint> both = four | Avx2.ShiftLeftLogical(four.AsUInt64(), 32).AsUInt32();
                Vector256<uint> entries = Avx2.Blend(Avx2.PermuteVar8x32(lows, both), Avx2.PermuteVar8x32(highs, both), 0b1010_1010);
                (entries.AsUInt64() | Vector256.LoadUnsafe(ref wide, (nuint)at)).StoreUnsafe(ref output, (nuint)at);
            }
        }

        for (; at < length; at++)
        {
            Unsafe.Add(ref output, at) = unchecked(
                Unsafe.Add(ref wideTable, (nint)Widen(Unsafe.Add(ref code, at))) | Unsafe.Add(ref wide, at));
        }
    }

    /// <summary>Eight codes at <paramref name="code"/>, zero-extended to the lanes of a 64-bit permute.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<ulong> Codes8<TCode>(ref TCode code)
        where TCode : unmanaged
    {
        if (typeof(TCode) == typeof(ulong))
        {
            return Vector512.LoadUnsafe(ref Unsafe.As<TCode, ulong>(ref code));
        }

        if (typeof(TCode) == typeof(uint))
        {
            return Avx512F.ConvertToVector512UInt64(Vector256.LoadUnsafe(ref Unsafe.As<TCode, uint>(ref code)));
        }

        if (typeof(TCode) == typeof(ushort))
        {
            return Avx512F.ConvertToVector512UInt64(Vector128.LoadUnsafe(ref Unsafe.As<TCode, ushort>(ref code)));
        }

        // Eight bytes and no more: a sixteen-byte load could reach past the last row.
        return Avx512F.ConvertToVector512UInt64(
            Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<TCode, byte>(ref code))).AsByte());
    }

    /// <summary>
    /// Four codes at <paramref name="code"/>, zero-extended each to a 64-bit lane, as the 32-bit lanes of an AVX2 permute
    /// read them: the code in the low half, zero in the high; never a 64-bit code.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<uint> Codes4x64<TCode>(ref TCode code)
        where TCode : unmanaged
    {
        if (typeof(TCode) == typeof(uint))
        {
            return Avx2.ConvertToVector256Int64(Vector128.LoadUnsafe(ref Unsafe.As<TCode, uint>(ref code))).AsUInt32();
        }

        if (typeof(TCode) == typeof(ushort))
        {
            // Four codes of two bytes and no more: a sixteen-byte load could reach past the last row.
            return Avx2.ConvertToVector256Int64(
                Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<TCode, byte>(ref code))).AsUInt16()).AsUInt32();
        }

        return Avx2.ConvertToVector256Int64(
            Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<uint>(ref Unsafe.As<TCode, byte>(ref code))).AsByte()).AsUInt32();
    }

    /// <summary>Eight codes at <paramref name="code"/>, zero-extended to the lanes of AVX2's 32-bit permute; never a 64-bit code.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<uint> Codes8x32<TCode>(ref TCode code)
        where TCode : unmanaged
    {
        if (typeof(TCode) == typeof(uint))
        {
            return Vector256.LoadUnsafe(ref Unsafe.As<TCode, uint>(ref code));
        }

        if (typeof(TCode) == typeof(ushort))
        {
            return Avx2.ConvertToVector256Int32(Vector128.LoadUnsafe(ref Unsafe.As<TCode, ushort>(ref code))).AsUInt32();
        }

        // Eight bytes and no more: a sixteen-byte load could reach past the last row.
        return Avx2.ConvertToVector256Int32(
            Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<TCode, byte>(ref code))).AsByte()).AsUInt32();
    }

    /// <summary>Sixteen codes at <paramref name="code"/>, zero-extended to the lanes of a 32-bit permute; never a 64-bit code.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<uint> Codes16<TCode>(ref TCode code)
        where TCode : unmanaged
    {
        if (typeof(TCode) == typeof(uint))
        {
            return Vector512.LoadUnsafe(ref Unsafe.As<TCode, uint>(ref code));
        }

        if (typeof(TCode) == typeof(ushort))
        {
            return Avx512F.ConvertToVector512UInt32(Vector256.LoadUnsafe(ref Unsafe.As<TCode, ushort>(ref code)));
        }

        return Avx512F.ConvertToVector512UInt32(Vector128.LoadUnsafe(ref Unsafe.As<TCode, byte>(ref code)));
    }

    /// <summary>
    /// The first code at or past <paramref name="limit"/>, or -1: a vector pass for the file whose
    /// codes are all in range, and a walk only for one whose are not.
    /// </summary>
    private static int FirstOutOfRange<TCode>(ReadOnlySpan<TCode> codes, uint limit)
        where TCode : unmanaged
    {
        uint widest = 0;
        int i = 0;
        if (Vector128.IsHardwareAccelerated && codes.Length >= Vector128<TCode>.Count)
        {
            ref TCode first = ref MemoryMarshal.GetReference(codes);
            Vector128<TCode> max = Vector128.LoadUnsafe(ref first);
            int last = codes.Length - Vector128<TCode>.Count;
            for (i = Vector128<TCode>.Count; i <= last; i += Vector128<TCode>.Count)
            {
                max = Vector128.Max(max, Vector128.LoadUnsafe(ref first, (nuint)i));
            }

            for (int lane = 0; lane < Vector128<TCode>.Count; lane++)
            {
                widest = Math.Max(widest, Widen(max.GetElement(lane)));
            }
        }

        for (; i < codes.Length; i++)
        {
            widest = Math.Max(widest, Widen(codes[i]));
        }

        if (widest < limit)
        {
            return -1;
        }

        for (int row = 0; row < codes.Length; row++)
        {
            if (Widen(codes[row]) >= limit)
            {
                return row;
            }
        }

        return -1;
    }

    /// <summary>
    /// The row a combine index names in the file, which after a selective or a ranged decode is not
    /// the index.
    /// </summary>
    /// <remarks>
    /// Only ever called on the way to a throw, so the indirection costs nothing and buys a message
    /// that points at the row the reader can go and look at.
    /// </remarks>
    private static int Row(int index, ReadOnlySpan<int> wanted, int start) =>
        wanted.IsEmpty ? start + index : wanted[index];

    /// <summary>Widens one left-parts code, saturating so an over-large one is refused.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Widen<TCode>(TCode code)
        where TCode : unmanaged
    {
        if (typeof(TCode) == typeof(byte))
        {
            return Unsafe.As<TCode, byte>(ref code);
        }

        if (typeof(TCode) == typeof(ushort))
        {
            return Unsafe.As<TCode, ushort>(ref code);
        }

        if (typeof(TCode) == typeof(uint))
        {
            return Unsafe.As<TCode, uint>(ref code);
        }

        ulong value = Unsafe.As<TCode, ulong>(ref code);
        return value > uint.MaxValue ? uint.MaxValue : (uint)value;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    private static void ThrowCode(int row, uint code, int dictionaryLength) =>
        CompressedThrow.Format(
            $"{Id} row {row} names left-parts dictionary entry {code}, but the dictionary " +
            $"holds {dictionaryLength}.");

    /// <summary>
    /// Replaces the left part of the rows whose high bits were not in the dictionary, then
    /// recombines those rows.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Decoding the left parts into a scratch buffer, patching that and only then combining would
    /// give the same bytes, because a patch replaces the left part outright and the right part is
    /// untouched either way; recombining the patched row from the right part it already has saves
    /// the scratch buffer without changing a bit.
    /// </para>
    /// <para>
    /// The patch set is decoded whole even for a selective decode: patch indices are positions in
    /// the file's row space, so knowing which of them the selection touches means having them all.
    /// They are the rows the dictionary could not hold, a small minority or the encoder would have
    /// chosen otherwise, and the two ascending lists are then walked together once, or the patches
    /// searched for each wanted row when the rows are few enough for that to cost less.
    /// </para>
    /// </remarks>
    private static void ApplyLeftPartPatches(
        ArrayDecodeContext context,
        in ArrayNode node,
        int length,
        in AlpRdMetadata metadata,
        PType leftPType,
        ReadOnlySpan<byte> right,
        Span<byte> destination,
        int rightBitWidth,
        bool isSingle,
        ReadOnlySpan<int> wanted,
        bool selective,
        int start,
        int produced)
    {
        PatchesMetadata patchesMetadata = metadata.Patches;
        int patchCount = ArrayDecodeContext.CheckedLength(patchesMetadata.Length, Id, "patch count");

        // Anything short of the whole array reads the whole patch set, so it is decoded once for
        // every visit of the node -- every window of a scan, every batch of a take -- as ALP's is.
        bool whole = !selective && start == 0 && produced == length;
        DType indicesType = context.Types.Primitive(
            patchesMetadata.IndicesPType, Nullability.NonNullable);
        int indicesIndex = whole
            ? context.DecodeChild(in node, 2, indicesType, patchCount)
            : context.DecodeWholeChild(in node, 2, indicesType, patchCount);

        // Patch values are left parts at the left child's own physical type, always non-nullable.
        // They are raw high bits, not dictionary codes, which is why they are not bounds-checked
        // against the dictionary.
        DType valuesType = context.Types.Primitive(leftPType, Nullability.NonNullable);
        int valuesIndex = whole
            ? context.DecodeChild(in node, 3, valuesType, patchCount)
            : context.DecodeWholeChild(in node, 3, valuesType, patchCount);

        // No reader carries patch chunk offsets for this encoding, so a node declaring them
        // describes a shape nothing can honour.
        if (patchesMetadata.HasChunkOffsets)
        {
            CompressedThrow.Format(
                $"{Id} declares patch chunk offsets, which the encoding does not carry.");
        }

        bool walked = context.IsNodeChecked(in node);
        Patches patches = Patches.Create(
            context, in patchesMetadata, length, indicesIndex, valuesIndex, Id, walked);
        if (!walked)
        {
            context.MarkNodeChecked(in node);
        }

        CanonicalNode values = CanonicalSupport.RequirePrimitiveChild(
            context, valuesIndex, leftPType, patchCount, Id + " patch_values");
        if (!values.Validity.IsAllValid)
        {
            CompressedThrow.Format($"{Id} patch values must not contain nulls.");
        }

        // The patch values are read at their own width, resolved here once rather than at every
        // patch applied.
        ReadOnlySpan<byte> source = values.Values.Span;
        switch (leftPType)
        {
            case PType.U8:
                Patch(in patches, source, right, destination, rightBitWidth, isSingle, wanted, selective, start, produced);
                break;
            case PType.U16:
                Patch(in patches, MemoryMarshal.Cast<byte, ushort>(source), right, destination, rightBitWidth, isSingle, wanted, selective, start, produced);
                break;
            case PType.U32:
                Patch(in patches, MemoryMarshal.Cast<byte, uint>(source), right, destination, rightBitWidth, isSingle, wanted, selective, start, produced);
                break;
            default:
                Patch(in patches, MemoryMarshal.Cast<byte, ulong>(source), right, destination, rightBitWidth, isSingle, wanted, selective, start, produced);
                break;
        }
    }

    /// <summary>
    /// Recombines each patched row the output holds with its patch's high bits: every patch of the
    /// range, or those of the wanted rows.
    /// </summary>
    /// <remarks>
    /// Both lists ascend. A take asks for a row or two a zone among patches that may number
    /// thousands, so each wanted row is looked for among the patches from the last one found, a
    /// binary search a row. A denser selection walks the two lists together once, `at` being where
    /// the patched row landed in the selection, which is also where its right part is: the right
    /// child was decoded over the same rows. A range holds the patches of its own rows, rebased to
    /// its first, and its walk starts at the first of them.
    /// </remarks>
    private static void Patch<THigh>(
        in Patches patches,
        ReadOnlySpan<THigh> highs,
        ReadOnlySpan<byte> right,
        Span<byte> destination,
        int rightBitWidth,
        bool isSingle,
        ReadOnlySpan<int> wanted,
        bool selective,
        int start,
        int produced)
        where THigh : unmanaged
    {
        if (selective && (long)wanted.Length * (System.Numerics.BitOperations.Log2((uint)patches.Count) + 1) < patches.Count)
        {
            int from = 0;
            for (int w = 0; w < wanted.Length && from < patches.Count; w++)
            {
                int found = Patches.Find(in patches, wanted[w], from);
                if (found < 0)
                {
                    from = ~found;
                    continue;
                }

                Write(destination, w, High(highs[found]), right, rightBitWidth, isSingle);
                from = found;
            }

            return;
        }

        int at = 0;
        int first = 0;
        if (!selective && start != 0)
        {
            first = Patches.Find(in patches, start, 0);
            first = first < 0 ? ~first : first;
        }

        for (int i = first; i < patches.Count; i++)
        {
            int position = patches.GetPosition(i);
            int target;

            if (selective)
            {
                while (at < wanted.Length && wanted[at] < position)
                {
                    at++;
                }

                if (at == wanted.Length)
                {
                    return;
                }

                if (wanted[at] != position)
                {
                    continue;
                }

                target = at;
            }
            else
            {
                if (position >= start + produced)
                {
                    return;
                }

                target = position - start;
            }

            Write(destination, target, High(highs[i]), right, rightBitWidth, isSingle);
        }
    }

    /// <summary>A patch's high bits, widened from the width they are stored at.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong High<THigh>(THigh value)
        where THigh : unmanaged
    {
        if (typeof(THigh) == typeof(byte))
        {
            return Unsafe.As<THigh, byte>(ref value);
        }

        if (typeof(THigh) == typeof(ushort))
        {
            return Unsafe.As<THigh, ushort>(ref value);
        }

        if (typeof(THigh) == typeof(uint))
        {
            return Unsafe.As<THigh, uint>(ref value);
        }

        return Unsafe.As<THigh, ulong>(ref value);
    }

    private static void Write(
        Span<byte> destination,
        int index,
        ulong high,
        ReadOnlySpan<byte> right,
        int rightBitWidth,
        bool isSingle)
    {
        if (isSingle)
        {
            uint low = BinaryPrimitives.ReadUInt32LittleEndian(right.Slice(index * 4, 4));
            uint word = unchecked(((uint)high << rightBitWidth) | low);
            BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(index * 4, 4), word);
        }
        else
        {
            ulong low = BinaryPrimitives.ReadUInt64LittleEndian(right.Slice(index * 8, 8));
            ulong word = unchecked((high << rightBitWidth) | low);
            BinaryPrimitives.WriteUInt64LittleEndian(destination.Slice(index * 8, 8), word);
        }
    }

    /// <summary>
    /// The used prefix of the dictionary: <c>dict_len</c> entries out of however many the message
    /// carried, capped at <see cref="MaxDictionarySize"/>.
    /// </summary>
    private static int CheckDictionaryLength(in AlpRdMetadata metadata)
    {
        // `dict_len <= entries` is already enforced by the codec; `entries <= MaxDictionarySize` by
        // the caller. What is left is the case the kernels would divide by, or index with, nothing.
        uint declared = metadata.DictionaryLength;
        if (declared == 0)
        {
            CompressedThrow.Format($"{Id} declares an empty left-parts dictionary.");
        }

        return (int)declared;
    }
}
