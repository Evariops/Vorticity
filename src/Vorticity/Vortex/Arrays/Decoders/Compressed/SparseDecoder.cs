using System;
using System.Buffers.Binary;
using Vorticity.Arrays.Decoders.Canonical;
using Vorticity.Arrays.Metadata;
using Vorticity.Buffers;
using Vorticity.Layouts;
using Vorticity.Types;
using Vorticity.Types.Numerics;

namespace Vorticity.Arrays.Decoders.Compressed;

/// <summary>
/// Decodes <c>vortex.sparse</c>: a fill value everywhere, patched at the listed rows. The fill
/// value is not part of the metadata; it sits alone in the node's single buffer as a bare protobuf
/// scalar. The node always carries exactly two children, the patch indices and the patch values,
/// even when the patch descriptor declares chunk offsets, so a third child would be a bug.
/// </summary>
internal sealed class SparseDecoder : ArrayDecoder
{
    private const string Id = "vortex.sparse";

    /// <summary>The shared, stateless instance.</summary>
    public static readonly SparseDecoder Instance = new();

    /// <inheritdoc/>
    public override ReadOnlySpan<byte> IdUtf8 => "vortex.sparse"u8;

    /// <inheritdoc/>
    public override ArrayEncodingId EncodingId => ArrayEncodingId.Sparse;

    /// <inheritdoc/>
    public override int Decode(ArrayDecodeContext context, in ArrayNode node, DType dtype, int length)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Core(context, in node, dtype, length, wanted: default, selective: false, start: 0, count: length);
    }

    /// <summary>
    /// A range is the fill over its rows, patched by the patches that fall in it: the patch set is read whole, decoded once
    /// for every range of the node, and its first patch in the range found by a binary search.
    /// </summary>
    /// <remarks>
    /// A shredded variant's typed column is sparse wherever the compressor finds nine nulls in ten, so without a range a
    /// chunk of a million rows of it was decoded whole for its first batch and held for the next ones: 16 to 21 MiB an
    /// input of a compaction, whatever its batch.
    /// </remarks>
    /// <inheritdoc/>
    public override bool DecodesRange(ArrayDecodeContext context, in ArrayNode node) => true;

    /// <inheritdoc/>
    public override int DecodeRange(
        ArrayDecodeContext context, in ArrayNode node, DType dtype, int length, int start, int count)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Core(context, in node, dtype, length, wanted: default, selective: false, start, count);
    }

    /// <summary>
    /// The selected rows: the fill over <c>wanted.Length</c> rows, patched only where a patch and a
    /// wanted row coincide.
    /// </summary>
    /// <remarks>
    /// The saving is the fill: a selective read writes it once per delivered row instead of once
    /// per row of the node. Everything else matches <c>Decode</c> line for line, which is why both
    /// go through the same core.
    /// </remarks>
    public override int DecodeSelected(
        ArrayDecodeContext context, in ArrayNode node, DType dtype, int length,
        ReadOnlySpan<int> wanted)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Core(context, in node, dtype, length, wanted, selective: true, start: 0, count: length);
    }

    /// <inheritdoc/>
    public override bool SelectsWithoutFullDecode => true;

    /// <inheritdoc/>
    public override bool EvaluatesWithoutFullDecode => true;

    /// <summary>
    /// Judges the fill once and spreads its verdict a word at a time, then judges the patches alone, each set over its
    /// row: a cost of the rows over 64 and of the values present, where decoding writes every row.
    /// </summary>
    /// <remarks>
    /// The verdicts are the comparison kernels' over the fill as a value of one row and over the patch values
    /// (<see cref="Compute.ValueVerdicts"/>), so the answer is the one the decoded column gives, a null fill or a null
    /// patch unknown. A match of bytes on no text declines.
    /// </remarks>
    /// <inheritdoc/>
    public override bool TryEvaluate(
        ArrayDecodeContext context, in ArrayNode node, DType dtype, int length, Compute.EncodedPredicate predicate,
        ref Compute.PredicateBits bits)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (predicate.Kind is Compute.EncodedPredicateKind.Prefix or Compute.EncodedPredicateKind.Contains
            && dtype.Kind is not (DTypeKind.Utf8 or DTypeKind.Binary))
        {
            return false;
        }

        ArrayDecodeContext.RequireBufferCount(node.BufferCount, 1, Id);
        ArrayDecodeContext.RequireChildCount(node.ChildCount, 2, Id);
        SparseMetadata metadata = SparseMetadata.Read(node.Metadata);
        PatchesMetadata patchesMetadata = metadata.Patches;
        int patchCount = ArrayDecodeContext.CheckedLength(patchesMetadata.Length, $"{Id} patch count");
        DType indicesType = context.Types.Primitive(patchesMetadata.IndicesPType, Nullability.NonNullable);
        int indicesIndex = context.DecodeChild(in node, 0, indicesType, patchCount);

        // The patch values judged in their encoding where it answers, a packing, a frame or a dictionary, which decodes none
        // of them; else decoded and judged one by one.
        int words = Compute.PredicateBits.WordsOf(Math.Max(patchCount, 1));
        Block<ulong> answers = Blocks.Rent<ulong>(2 * words);
        Compute.PredicateBits judged = new Compute.PredicateBits(answers.AsSpan(0, words), answers.AsSpan(words, words), patchCount);
        bool inEncoding = patchCount > 0 && context.TryEvaluateChild(in node, 1, dtype, patchCount, predicate, ref judged);
        int valuesIndex = inEncoding ? -1 : context.DecodeChild(in node, 1, dtype, patchCount);
        bool walked = context.IsNodeChecked(in node);
        Patches patches = Patches.Create(context, in patchesMetadata, length, indicesIndex, valuesIndex, Id, walked);
        if (!walked)
        {
            context.MarkNodeChecked(in node);
        }

        TypedScalar fill = TypedScalarReader.Read(node.GetBuffer(0).Span, dtype, context.Scalars, context.Types);
        int fillIndex = Canonical.ConstantCanonicalizer.Build(context, dtype, 1, in fill);
        Block<byte> rented = Blocks.Rent<byte>(Math.Max(2 * patchCount, 2));
        try
        {
            Span<byte> verdict = rented.AsSpan(0, 1);
            Span<byte> scratch = rented.AsSpan(1, 1);
            if (!Compute.ValueVerdicts.TryJudge(context.Canonical, fillIndex, predicate, verdict, scratch))
            {
                return false;
            }

            if (verdict[0] == Compute.Trilean.Unknown)
            {
                bits.FillUnknown();
            }
            else
            {
                bits.Fill(verdict[0] == Compute.Trilean.True);
            }

            if (patchCount > 0)
            {
                byte fillVerdict = verdict[0];
                Span<byte> states = rented.AsSpan(0, patchCount);
                if (inEncoding)
                {
                    for (int patch = 0; patch < patchCount; patch++)
                    {
                        ulong bit = 1UL << (patch & 63);
                        states[patch] = (judged.Truth[patch >> 6] & bit) != 0 ? Compute.Trilean.True
                            : judged.Unknown && (judged.Known[patch >> 6] & bit) == 0 ? Compute.Trilean.Unknown
                            : Compute.Trilean.False;
                    }
                }
                else
                {
                    Compute.ValueVerdicts.TryJudge(context.Canonical, valuesIndex, predicate, states, rented.AsSpan(patchCount, patchCount));
                }

                patches.Judge(states, fillVerdict, ref bits);
            }

            return true;
        }
        finally
        {
            Blocks.Return(rented);
            Blocks.Return(answers);
        }
    }

    private static int Core(
        ArrayDecodeContext context, in ArrayNode node, DType dtype, int length,
        ReadOnlySpan<int> wanted, bool selective, int start, int count)
    {
        ArrayDecodeContext.RequireBufferCount(node.BufferCount, 1, Id);
        ArrayDecodeContext.RequireChildCount(node.ChildCount, 2, Id);

        SparseMetadata metadata = SparseMetadata.Read(node.Metadata);
        PatchesMetadata patchesMetadata = metadata.Patches;

        int patchCount = ArrayDecodeContext.CheckedLength(
            patchesMetadata.Length, $"{Id} patch count");

        // A selective read is one of the reads of a node larger than the batch, and each reads the
        // whole patch set: decoded once for all of them, as a range's is, when there are enough
        // patches for that to pay. A range short of the node is always one of several.
        bool ranged = !selective && (start != 0 || count != length);
        bool whole = ranged || (selective && patchCount >= Patches.RetainedFrom);
        DType indicesType = context.Types.Primitive(
            patchesMetadata.IndicesPType, Nullability.NonNullable);
        int indicesIndex = whole
            ? context.DecodeWholeChild(in node, 0, indicesType, patchCount)
            : context.DecodeChild(in node, 0, indicesType, patchCount);
        int valuesIndex = whole
            ? context.DecodeWholeChild(in node, 1, dtype, patchCount)
            : context.DecodeChild(in node, 1, dtype, patchCount);

        // The reference writes the values of patches that all hold one value as a constant, which a
        // decode hands over as one value and a length: expanded, the patches read it as any other.
        if (context.Canonical.GetNode(valuesIndex).Kind == CanonicalKind.Constant)
        {
            valuesIndex = context.Canonical.MaterializeConstant(valuesIndex);
        }

        bool walked = context.IsNodeChecked(in node);
        Patches patches = Patches.Create(
            context, in patchesMetadata, length, indicesIndex, valuesIndex, Id, walked);
        if (!walked)
        {
            context.MarkNodeChecked(in node);
        }

        // The fill value is interpreted against the array's own dtype, exactly as
        // `ScalarValue::from_proto_bytes(scalar_bytes, dtype, session)` does.
        TypedScalar fill = TypedScalarReader.Read(
            node.GetBuffer(0).Span, dtype, context.Scalars, context.Types);

        if (context.Canonical.GetNode(valuesIndex).Kind
            is not (CanonicalKind.Primitive or CanonicalKind.Decimal or CanonicalKind.Bool or CanonicalKind.VarBinView))
        {
            return Assemble(context, dtype, in fill, valuesIndex, in patches, wanted, selective, ranged, start, count);
        }

        ValueReader values = ValueReader.Of(context.Canonical, valuesIndex, Id);
        ValidityReader valuesValidity = ValidityReader.Of(context.Canonical, values.Validity);

        bool fillIsNull = fill.IsNull;
        bool tracked = fillIsNull || !values.Validity.IsAllValid;

        // A VarBinView fill longer than 12 bytes cannot be inlined into its view, so it needs a
        // data buffer of its own at index 0 - which shifts every copied patch view's buffer index
        // by one. The bytes must be copied: they live in the scalar store, which a batch reset
        // clears.
        bool hasFillBuffer = false;
        VortexBuffer fillBuffer = VortexBuffer.Empty;
        ReadOnlySpan<byte> fillBytes = default;
        if (values.Kind == CanonicalKind.VarBinView && !fillIsNull)
        {
            fillBytes = dtype.Kind == DTypeKind.Utf8 ? fill.AsUtf8 : fill.AsBinary;
            if (fillBytes.Length > 12)
            {
                fillBuffer = CompressedValues.Allocate(
                    context, fillBytes.Length, 8, Id, out Span<byte> fillDestination);
                fillBytes.CopyTo(fillDestination);
                hasFillBuffer = true;
            }
        }

        DataBufferSet dataBuffers = DataBufferSet.Collect(
            context.Canonical, in values, hasFillBuffer, fillBuffer);
        try
        {
            // The buffer is left uninitialized when there is a fill, because the fill covers every
            // row before a single patch is applied. A null fill writes nothing at all, since its
            // null rows are the zeros, so that case keeps them. Bool needs no special case:
            // `CreateUninitialized` declines for a bitmap on its own, because a bitmap's last byte
            // holds bits past the row count that nothing writes. Zeroing first would mean filling
            // the whole node only to tile over it.
            //
            // The output is as long as the selection, which is where a selective read saves: the
            // fill is written once per delivered row rather than once per row of the node.
            int produced = selective ? wanted.Length : count;

            ValueWriter writer = fillIsNull
                ? ValueWriter.Create(context, in values, produced, hasFillBuffer ? 1 : 0, Id)
                : ValueWriter.CreateUninitialized(
                    context, in values, produced, hasFillBuffer ? 1 : 0, Id);
            ValidityWriter validity = ValidityWriter.Create(context, produced, tracked, Id);

            if (!fillIsNull)
            {
                WriteFill(in writer, in fill, dtype, fillBytes, produced);
            }

            if (tracked && !fillIsNull)
            {
                validity.SetValidRange(0, produced);
            }

            // The case the encoding exists for, taken whole. The general loop below asks three
            // questions per patch that are really properties of the array: what kind the writer is,
            // whether the patch value is null, and whether validity is tracked. When the fill is
            // not null and no patch value is, the per-patch validity work is redundant, because
            // `SetValidRange` above has already set every bit it would set again, so the fast path
            // is a pure scatter typed on both the index width and the value width.
            //
            // Primitive only. `Copy` also shifts a VarBinView's buffer index and writes a bit for a
            // Bool, and `ApplyAll` does neither; a Decimal is fixed-width but goes through the same
            // `Copy` and is left with the general loop rather than assumed.
            if (writer.Kind == CanonicalKind.Primitive && valuesValidity.IsAllValid && !fillIsNull)
            {
                if (selective)
                {
                    Patches.ApplySelected(in patches, values.Bytes, writer.Width, wanted, writer.Bytes);
                }
                else if (ranged)
                {
                    Patches.ApplyRange(in patches, values.Bytes, writer.Width, start, count, writer.Bytes);
                }
                else
                {
                    patches.ApplyAll(values.Bytes, writer.Width, writer.Bytes);
                }

                return writer.Complete(
                    context, dtype, validity.Complete(context, dtype, Id), dataBuffers.Buffers);
            }

            if (selective)
            {
                // The same loop, at the positions the selection leaves. A patch only survives if
                // its row was wanted, and it then lands at that row's index in the selection, not
                // at its index in the node. The walk is driven off the wanted side and searches the
                // patches, because a take asks for a handful of rows while the patch list can be
                // long, and walking it whole per batch would undo the saving.
                int from = 0;
                for (int w = 0; w < wanted.Length && from < patches.Count; w++)
                {
                    int found = Patches.Find(in patches, wanted[w], from);
                    if (found < 0)
                    {
                        from = ~found;
                        continue;
                    }

                    from = found + 1;
                    Place(in writer, in validity, in values, in valuesValidity, found, w, tracked);
                }
            }
            else
            {
                // A range walks its own patches alone, each placed at its row less the range's start.
                int first = ranged ? Patches.FirstAtOrAfter(in patches, start, 0) : 0;
                int last = ranged ? Patches.FirstAtOrAfter(in patches, start + count, first) : patches.Count;
                for (int i = first; i < last; i++)
                {
                    Place(
                        in writer, in validity, in values, in valuesValidity,
                        i, patches.GetPosition(i) - start, tracked);
                }
            }

            return writer.Complete(
                context, dtype, validity.Complete(context, dtype, Id), dataBuffers.Buffers);
        }
        finally
        {
            dataBuffers.Dispose();
        }
    }

    /// <summary>
    /// The rows of a sparse array whose patch values are not one flat buffer, a fixed-size list, a list or a struct: the
    /// runs of the fill between the runs of patches, each a slice, concatenated once.
    /// </summary>
    /// <remarks>
    /// Vortex 0.95 writes a column of 16-byte identifiers that is mostly one value as a sparse fixed-size list, which no
    /// row-at-a-time copy of flat values can expand. The fill is built once at the output's length, every row of it the
    /// same, so each gap is a slice of its first rows; each run of patches at consecutive rows is a slice of the values. A
    /// slice is a record over the same bytes, and the concatenation writes the output once.
    /// </remarks>
    private static int Assemble(
        ArrayDecodeContext context, DType dtype, scoped in TypedScalar fill, int valuesIndex, in Patches patches,
        ReadOnlySpan<int> wanted, bool selective, bool ranged, int start, int count)
    {
        int produced = selective ? wanted.Length : count;
        int fillIndex = ConstantCanonicalizer.Build(context, dtype, produced, in fill);
        if (produced == 0)
        {
            return fillIndex;
        }

        int first = selective || !ranged ? 0 : Patches.FirstAtOrAfter(in patches, start, 0);
        int last = selective || !ranged ? patches.Count : Patches.FirstAtOrAfter(in patches, start + count, first);
        int placed = selective ? Math.Min(wanted.Length, patches.Count) : last - first;
        if (placed == 0)
        {
            return fillIndex;
        }

        Span<int> stack = stackalloc int[32];
        Scratch<int> scratch = new Scratch<int>((2 * placed) + 1, stack);
        try
        {
            Span<int> parts = scratch.Span;
            int partCount = 0;
            if (selective)
            {
                // Each wanted row is the fill or one patch; runs of either become one slice.
                int from = 0;
                int fillRun = 0;
                int patchRun = 0;
                int patchFirst = 0;
                for (int w = 0; w < wanted.Length; w++)
                {
                    int found = from < patches.Count ? Patches.Find(in patches, wanted[w], from) : ~patches.Count;
                    if (found < 0)
                    {
                        from = ~found;
                        if (patchRun > 0)
                        {
                            parts[partCount++] = CanonicalSlice.Slice(context, valuesIndex, patchFirst, patchRun);
                            patchRun = 0;
                        }

                        fillRun++;
                        continue;
                    }

                    from = found + 1;
                    if (fillRun > 0)
                    {
                        parts[partCount++] = CanonicalSlice.Slice(context, fillIndex, 0, fillRun);
                        fillRun = 0;
                    }

                    if (patchRun > 0 && found != patchFirst + patchRun)
                    {
                        parts[partCount++] = CanonicalSlice.Slice(context, valuesIndex, patchFirst, patchRun);
                        patchRun = 0;
                    }

                    if (patchRun == 0)
                    {
                        patchFirst = found;
                    }

                    patchRun++;
                }

                if (patchRun > 0)
                {
                    parts[partCount++] = CanonicalSlice.Slice(context, valuesIndex, patchFirst, patchRun);
                }

                if (fillRun > 0)
                {
                    parts[partCount++] = CanonicalSlice.Slice(context, fillIndex, 0, fillRun);
                }
            }
            else
            {
                int at = 0;
                for (int i = first; i < last;)
                {
                    int row = patches.GetPosition(i) - start;
                    if (row < at)
                    {
                        CompressedThrow.Format($"{Id} patch {i} at row {row + start} repeats or precedes the one before it.");
                    }

                    if (row > at)
                    {
                        parts[partCount++] = CanonicalSlice.Slice(context, fillIndex, 0, row - at);
                    }

                    int run = 1;
                    while (i + run < last && patches.GetPosition(i + run) - start == row + run)
                    {
                        run++;
                    }

                    parts[partCount++] = CanonicalSlice.Slice(context, valuesIndex, i, run);
                    at = row + run;
                    i += run;
                }

                if (at < produced)
                {
                    parts[partCount++] = CanonicalSlice.Slice(context, fillIndex, 0, produced - at);
                }
            }

            return partCount == 1 ? parts[0] : CanonicalConcat.Concat(context, dtype, produced, parts[..partCount]);
        }
        finally
        {
            scratch.Dispose();
        }
    }

    /// <summary>Writes patch <paramref name="patch"/> at output row <paramref name="at"/>.</summary>
    private static void Place(
        in ValueWriter writer, in ValidityWriter validity, in ValueReader values,
        in ValidityReader valuesValidity, int patch, int at, bool tracked)
    {
        bool valid = valuesValidity.IsValid(patch);
        if (valid)
        {
            writer.Copy(in values, patch, at);
        }
        else
        {
            writer.ClearRow(at);
        }

        if (!tracked)
        {
            return;
        }

        if (valid)
        {
            validity.SetValid(at);
        }
        else
        {
            validity.SetInvalid(at);
        }
    }

    private static void WriteFill(
        in ValueWriter writer, in TypedScalar fill, DType dtype, ReadOnlySpan<byte> fillBytes, int length)
    {
        switch (writer.Kind)
        {
            case CanonicalKind.Primitive:
            {
                // DType.PType raises InvalidOperationException off a non-Primitive dtype, and
                // file-driven input must never reach an invalid-operation throw, so the mismatch
                // is checked rather than relied on: the patch values decoded to a Primitive but
                // the node's own dtype is something else.
                if (dtype.Kind != DTypeKind.Primitive)
                {
                    CompressedThrow.Format(
                        $"{Id}'s patch values decoded to a Primitive under the dtype {dtype}.");
                }

                // WriteTo repeats the value over the whole destination in one call.
                fill.WriteTo(writer.Bytes, dtype.PType);
                return;
            }


            case CanonicalKind.Bool:

                // Both values are written, not just `true`. Leaning on the allocator's zeros for a
                // `false` fill would make the buffer's coverage depend on the fill's value, which
                // is the very property the uninitialized allocation above has to reason about. A
                // run written either way is also one vectorized fill rather than a
                // read-modify-write per row.
                writer.FillBits(0, length, fill.AsBool);
                return;

            case CanonicalKind.Decimal:
            {
                Span<byte> row = stackalloc byte[Int256.ByteCount];
                fill.AsDecimal.Unscaled.WriteLittleEndianBytes(row);
                int width = writer.Width;
                RequireNarrowable(row, width);
                for (int i = 0; i < length; i++)
                {
                    writer.WriteRow(i, row[..width]);
                }

                return;
            }

            default:
            {
                // Arrow BinaryView: [0..4) length, then either 12 inline bytes or
                // prefix / buffer index / offset. The fill's own buffer is index 0 when present.
                Span<byte> view = stackalloc byte[ValueReader.ViewWidth];
                view.Clear();
                BinaryPrimitives.WriteUInt32LittleEndian(view, (uint)fillBytes.Length);
                if (fillBytes.Length <= 12)
                {
                    fillBytes.CopyTo(view[4..]);
                }
                else
                {
                    fillBytes[..4].CopyTo(view[4..8]);
                }

                for (int i = 0; i < length; i++)
                {
                    writer.WriteRow(i, view);
                }

                return;
            }
        }
    }

    // The scalar's own byte width is chosen by the wire (1/2/4/8/16/32); the output's comes from
    // the patch values' canonical storage. They usually agree, and when they do not the value must
    // still be exactly representable - never silently truncated.
    private static void RequireNarrowable(ReadOnlySpan<byte> littleEndian, int width)
    {
        if (width >= littleEndian.Length)
        {
            return;
        }

        byte extension = (littleEndian[width - 1] & 0x80) != 0 ? (byte)0xFF : (byte)0x00;
        for (int i = width; i < littleEndian.Length; i++)
        {
            if (littleEndian[i] != extension)
            {
                CompressedThrow.Format(
                    $"{Id}'s fill value does not fit the {width}-byte decimal storage of its " +
                    "patch values.");
            }
        }
    }
}
