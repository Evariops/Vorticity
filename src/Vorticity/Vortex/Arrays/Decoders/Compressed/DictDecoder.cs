using System;
using System.Runtime.CompilerServices;
using Vorticity.Arrays.Decoders.Canonical;
using Vorticity.Arrays.Metadata;
using Vorticity.Buffers;
using Vorticity.Types;

namespace Vorticity.Arrays.Decoders.Compressed;

/// <summary>
/// Decodes <c>vortex.dict</c> by gathering the dictionary values through the codes, from a
/// <c>codes</c> child of the array's own length and a <c>values</c> child of the declared
/// dictionary length. The codes' nullability is not simply the array's: the metadata flag decides
/// it and its absence falls back to the array's dtype rather than meaning non-nullable, because
/// that dtype governs how the codes child's own validity is read. Every code is bounds-checked
/// against the dictionary length before it indexes anything, and dictionary keys are matched by
/// bit pattern, never canonicalized, so that the special float values stay distinct.
/// </summary>
internal sealed class DictDecoder : ArrayDecoder
{
    private const string Id = "vortex.dict";

    /// <summary>The shared, stateless instance.</summary>
    public static readonly DictDecoder Instance = new();

    /// <inheritdoc/>
    public override ReadOnlySpan<byte> IdUtf8 => "vortex.dict"u8;

    /// <inheritdoc/>
    public override ArrayEncodingId EncodingId => ArrayEncodingId.Dict;

    /// <inheritdoc/>
    public override bool ReadsPresence(in ArrayNode node, DType dtype, int length) => true;

    /// <inheritdoc/>
    public override bool SelectsWithoutFullDecode => true;

    /// <inheritdoc/>
    public override bool EvaluatesWithoutFullDecode => true;

    /// <summary>
    /// Compares the dictionary's values and expands the answer through the codes, so the column's
    /// rows are never built.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A dictionary of a few labels over many rows answers an equality with one comparison per
    /// label and one pass of code lookups, rather than one comparison per row over values that had
    /// to be materialized first. The kernel that compares the values is the same one the evaluator
    /// would have run over the decoded column, so the answer is the same answer, three-valued and
    /// row for row.
    /// </para>
    /// <para>
    /// It gives up on a dictionary wider than the rows it covers: there is nothing to win by
    /// comparing more values than there are rows, and the codes still have to be walked.
    /// </para>
    /// <para>
    /// A code is bounds-checked before it indexes the answers, and the check is what stops a
    /// corrupt file reading past them.
    /// </para>
    /// <para>
    /// There is no extreme beside it, and that is a decision rather than an omission: the read path
    /// takes a column's bounds from the zone maps the writer left, so nothing here ever asks a
    /// dictionary for its smallest value. The one caller that computes an extreme works over a
    /// column already decoded, so an extreme on this path would be correct and unreachable.
    /// </para>
    /// <para>
    /// The chunk-level probe is the neighbour, not the duplicate: it prunes whole chunks that
    /// cannot hold the literal before they are read, while this answers the rows of a chunk that
    /// was read. The two compose, and share one decode of the values child.
    /// </para>
    /// <para>
    /// A range, a set and a prefix match are answered as a comparison is: the distinct values judged
    /// once, the answers spread over the rows by their codes.
    /// </para>
    /// </remarks>
    public override bool TryEvaluate(
        ArrayDecodeContext context, in ArrayNode node, DType dtype, int length, Compute.EncodedPredicate predicate,
        ref Compute.PredicateBits bits)
    {
        if (predicate.Kind is Compute.EncodedPredicateKind.Prefix or Compute.EncodedPredicateKind.Contains
            && dtype.Kind is not (DTypeKind.Utf8 or DTypeKind.Binary))
        {
            return false;
        }

        Block<byte> rented = Blocks.Rent<byte>(length);
        try
        {
            Span<byte> states = rented;
            if (!TryAnswer(context, in node, dtype, length, predicate, states))
            {
                return false;
            }

            bits.FromStates(states);
            return true;
        }
        finally
        {
            Blocks.Return(rented);
        }
    }

    private static bool TryAnswer(
        ArrayDecodeContext context, in ArrayNode node, DType dtype, int length, Compute.EncodedPredicate predicate,
        Span<byte> destination)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArrayDecodeContext.RequireBufferCount(node.BufferCount, 0, Id);
        ArrayDecodeContext.RequireChildCount(node.ChildCount, 2, Id);

        DictMetadata metadata = DictMetadata.Read(node.Metadata);
        if (!metadata.CodesPType.IsInteger())
        {
            CompressedThrow.Format(
                $"{Id} codes must be an integer physical type, not {metadata.CodesPType.Name()}.");
        }

        int valuesLength = ArrayDecodeContext.CheckedLength(metadata.ValuesLength, Id, "values_len");
        if (valuesLength >= length)
        {
            return false;
        }

        Nullability codesNullability = metadata.IsNullableCodes switch
        {
            true => Nullability.Nullable,
            false => Nullability.NonNullable,
            null => dtype.Nullability,
        };

        int valuesIndex = context.DecodeChild(in node, 1, dtype, valuesLength);
        ValueReader values = ValueReader.Of(context.Canonical, valuesIndex, Id);
        if (values.Length != valuesLength)
        {
            CompressedThrow.ChildLength(Id, "values", values.Length, valuesLength);
        }

        Block<byte> rented = Blocks.Rent<byte>(2 * valuesLength);
        try
        {
            Span<byte> answers = rented.AsSpan(0, valuesLength);
            if (!Compute.ValueVerdicts.TryJudge(context.Canonical, valuesIndex, predicate, answers, rented.AsSpan(valuesLength, valuesLength)))
            {
                return false;
            }

            DType codesType = context.Types.Primitive(metadata.CodesPType, codesNullability);
            int codesIndex = CanonicalSupport.ExpandIfConstant(context, context.DecodeChild(in node, 0, codesType, length));
            CanonicalNode codesNode = context.Canonical.GetNode(codesIndex);
            if (codesNode.Kind != CanonicalKind.Primitive)
            {
                CompressedThrow.ChildKind(Id, "codes", codesNode.Kind, "a Primitive");
            }

            if (codesNode.Length != length)
            {
                CompressedThrow.ChildLength(Id, "codes", codesNode.Length, length);
            }

            ReadOnlySpan<byte> codes = codesNode.Values.Span;
            PType codesPType = metadata.CodesPType;
            ValidityReader codesValidity = ValidityReader.Of(context.Canonical, codesNode.Validity);
            if (codesValidity.IsAllInvalid)
            {
                Compute.Trilean.Fill(destination[..length], Compute.Trilean.Unknown);
                return true;
            }

            // The codes' type and the validity's mode resolved once, and on AVX-512 VBMI 64 rows a
            // permute of the answers: see CodeAnswers.
            int bad = Compute.CodeAnswers.Expand(
                answers, codes, codesPType, codesValidity.Bits, codesValidity.BitOffset,
                codesValidity.IsAllValid, destination[..length]);
            if (bad >= 0)
            {
                ThrowCode(codes, codesPType, bad, valuesLength);
            }

            return true;
        }
        finally
        {
            Blocks.Return(rented);
        }
    }

    /// <inheritdoc/>
    public override int Decode(ArrayDecodeContext context, in ArrayNode node, DType dtype, int length)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Core(context, in node, dtype, length, wanted: default, selective: false, start: 0, count: length);
    }

    /// <summary>
    /// The codes decode a range and the values are read whole, retained once for every window of
    /// the chunk and lent to each: see <see cref="ArrayDecodeContext.DecodeChildShared"/>.
    /// </summary>
    /// <inheritdoc/>
    public override bool DecodesRange(ArrayDecodeContext context, in ArrayNode node)
    {
        ArgumentNullException.ThrowIfNull(context);
        return node.ChildCount == 2 && context.ChildDecodesRange(in node, 0);
    }

    /// <summary>The range's codes over the whole values, as a take is the wanted codes over the whole values.</summary>
    /// <inheritdoc/>
    public override int DecodeRange(
        ArrayDecodeContext context, in ArrayNode node, DType dtype, int length, int start, int count)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Core(context, in node, dtype, length, wanted: default, selective: false, start, count);
    }

    /// <summary>
    /// Takes on the codes and leaves the values alone, which is the whole point of a dictionary.
    /// </summary>
    /// <remarks>
    /// The values child is shared by every row, so a take needs all of it whatever it asks for; the
    /// codes are one per row and are where the selection bites. The codes child is very often
    /// <c>fastlanes.for</c> over <c>fastlanes.bitpacked</c>, so this is also what lets the
    /// positional access underneath be reached at all.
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
        // Read before the children are decoded, which take the grant over.
        bool keep = context.KeepsEncoding;
        bool presence = context.ReadsPresence && !selective && ArrayDecodeContext.TakesPresence(dtype);

        ArrayDecodeContext.RequireBufferCount(node.BufferCount, 0, Id);
        ArrayDecodeContext.RequireChildCount(node.ChildCount, 2, Id);

        DictMetadata metadata = DictMetadata.Read(node.Metadata);

        if (!metadata.CodesPType.IsInteger())
        {
            CompressedThrow.Format(
                $"{Id} codes must be an integer physical type, not {metadata.CodesPType.Name()}.");
        }

        int valuesLength = ArrayDecodeContext.CheckedLength(metadata.ValuesLength, Id, "values_len");

        Nullability codesNullability = metadata.IsNullableCodes switch
        {
            true => Nullability.Nullable,
            false => Nullability.NonNullable,
            null => dtype.Nullability,
        };

        bool whole = !selective && start == 0 && count == length;
        DType codesType = context.Types.Primitive(metadata.CodesPType, codesNullability);
        Validity entriesHeld = Validity.AllValid;
        if (presence && count > 0)
        {
            // Every entry a value: a row holds one where it holds a code. Otherwise the codes say which.
            entriesHeld = valuesLength == 0 ? Validity.AllValid : context.DecodeWholePresence(in node, 1, dtype, valuesLength);
            if (entriesHeld.IsAllValid)
            {
                context.ReadPresenceInNext();
            }
        }

        int codesIndex = selective
            ? context.DecodeChildSelected(in node, 0, codesType, length, wanted)
            : whole
                ? context.DecodeChild(in node, 0, codesType, length)
                : context.DecodeChildRange(in node, 0, codesType, length, start, count);
        int produced = count;
        if (presence && count > 0)
        {
            return context.Presence(dtype, count, PresentRows(context, dtype, codesIndex, entriesHeld, valuesLength, count));
        }

        codesIndex = CanonicalSupport.ExpandIfConstant(context, codesIndex);
        CanonicalNode codesNode = context.Canonical.GetNode(codesIndex);
        if (codesNode.Kind != CanonicalKind.Primitive)
        {
            CompressedThrow.ChildKind(Id, "codes", codesNode.Kind, "a Primitive");
        }

        if (codesNode.PType != metadata.CodesPType)
        {
            CompressedThrow.Format(
                $"{Id}'s codes child decoded as {codesNode.PType.Name()}; " +
                $"{metadata.CodesPType.Name()} was declared.");
        }

        if (codesNode.Length != produced)
        {
            CompressedThrow.ChildLength(Id, "codes", codesNode.Length, produced);
        }

        ReadOnlySpan<byte> codes = codesNode.Values.Span;
        PType codesPType = metadata.CodesPType;
        ValidityReader codesValidity = ValidityReader.Of(context.Canonical, codesNode.Validity);

        // A take of a few rows names a few entries, and when the values' encoding reaches an entry
        // at about its own cost, only those are decoded and the rows' codes renumbered onto them: a
        // row taken from each of a file's chunks otherwise decodes every chunk's whole dictionary
        // for one of its entries. Otherwise the values are shared, and only when the codes are
        // narrowed: a take that visits a hundred batches of one chunk would decode them a hundred
        // times, and on the whole-node path the reader above has already retained the node itself,
        // so asking again here would retain the same bytes twice. Values that reach an entry by
        // inflating a frame of them are shared too, since each batch would inflate a frame again.
        int entries = valuesLength;
        Block<int> narrowed = default;
        int valuesIndex;
        // Where the values decoded whole would serve this batch alone, a range's codes are narrowed as well, and the values
        // reach an entry through the frame that holds it: decoded once for every range of the chunk, they are the chunk's for
        // a range's few.
        if (!whole && !keep && produced * NarrowedValues < valuesLength
            && (((selective || (context.ReadsPartsOfChildren && !context.ChildRetained(in node, 1))) && context.ChildSelectsByRow(in node, 1, dtype))
                || (context.ReadsNodeOnce && !context.ChildRetained(in node, 1) && context.ChildSelectsWithoutFullDecode(in node, 1, dtype))))
        {
            narrowed = Blocks.Rent<int>(2 * produced);
            entries = Narrow(codes, codesPType, in codesValidity, produced, valuesLength, narrowed);
            valuesIndex = context.DecodeChildSelected(in node, 1, dtype, valuesLength, narrowed.AsSpan(produced, entries));
            codes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(narrowed.AsSpan(0, produced));
            codesPType = PType.I32;
        }
        else
        {
            valuesIndex = whole
                ? context.DecodeChild(in node, 1, dtype, valuesLength)
                : context.DecodeWholeChild(in node, 1, dtype, valuesLength);
        }

        try
        {
            ValueReader values = ValueReader.Of(context.Canonical, valuesIndex, Id);
            if (values.Length != entries)
            {
                CompressedThrow.ChildLength(Id, "values", values.Length, entries);
            }

            if (keep)
            {
                // The consumer reads the codes and the values as they are: no gather, and a selection
                // has already narrowed the codes alone.
                return EncodedNodes.Dictionary(context, dtype, codesIndex, valuesIndex, valuesLength, Id, Id);
            }

            return Gather(context, dtype, in values, codes, codesPType, entries, produced, in codesValidity, codesNode.Validity);
        }
        finally
        {
            Blocks.Return(narrowed);
        }
    }

    /// <summary>
    /// Which rows hold a value: those whose code the codes' validity holds and names an entry <paramref name="entries"/> does,
    /// the entries' validity, the codes read only where some entry is null.
    /// </summary>
    private static Validity PresentRows(ArrayDecodeContext context, DType dtype, int codesIndex, Validity entries, int valuesLength, int count)
    {
        CanonicalNode codes = context.Canonical.GetNode(codesIndex);
        if (codes.Length != count)
        {
            CompressedThrow.ChildLength(Id, "codes", codes.Length, count);
        }

        Validity coded = codes.Validity;
        if (entries.IsAllValid || coded.Kind == ValidityKind.AllInvalid)
        {
            return coded.IsAllValid ? Validity.FromNullability(dtype.Nullability) : coded;
        }

        codes = context.Canonical.GetNode(CanonicalSupport.ExpandIfConstant(context, codesIndex));
        ReadOnlySpan<byte> values = codes.Values.Span;
        ValidityReader held = ValidityReader.Of(context.Canonical, entries);
        ValidityReader present = ValidityReader.Of(context.Canonical, coded);
        ValidityWriter rows = ValidityWriter.Create(context, count, tracked: true, Id);
        for (int row = 0; row < count; row++)
        {
            if (!present.IsValid(row))
            {
                continue;
            }

            uint code = RowKernels.CodeAt(values, codes.PType, row);
            if (code >= (uint)valuesLength)
            {
                ThrowCode(values, codes.PType, row, valuesLength);
            }

            if (held.IsValid((int)code))
            {
                rows.SetValid(row);
            }
        }

        return rows.Complete(context, dtype, Id);
    }

    /// <summary>
    /// A take narrows the values to the entries its rows name when there are fewer than a quarter as
    /// many rows as entries: the bar under which a sparse take of <c>vortex.varbin</c> measured
    /// reading a few rows faster than decoding them all.
    /// </summary>
    private const int NarrowedValues = 4;

    /// <summary>
    /// Writes, from <paramref name="scratch"/>'s <paramref name="rows"/>-th slot, the distinct codes
    /// the valid rows name, ascending, and in its first <paramref name="rows"/> slots each row's code
    /// renumbered onto them; a null row gets 0, which its validity hides.
    /// </summary>
    /// <returns>How many distinct codes.</returns>
    private static int Narrow(
        ReadOnlySpan<byte> codes, PType codesPType, in ValidityReader validity, int rows, int valuesLength, Span<int> scratch)
    {
        int words = Compute.PredicateBits.WordsOf(valuesLength);
        if (words <= rows * SeenWordsPerRow)
        {
            return NarrowBySeen(codes, codesPType, in validity, rows, valuesLength, words, scratch);
        }

        Span<int> renumbered = scratch[..rows];
        Span<int> named = scratch.Slice(rows, rows);
        int count = 0;
        for (int row = 0; row < rows; row++)
        {
            if (!validity.IsValid(row))
            {
                continue;
            }

            uint code = RowKernels.CodeAt(codes, codesPType, row);
            if (code >= (uint)valuesLength)
            {
                ThrowCode(codes, codesPType, row, valuesLength);
            }

            named[count++] = (int)code;
        }

        named = named[..count];
        named.Sort();
        int distinct = 0;
        for (int i = 0; i < named.Length; i++)
        {
            if (distinct == 0 || named[i] != named[distinct - 1])
            {
                named[distinct++] = named[i];
            }
        }

        named = named[..distinct];
        for (int row = 0; row < rows; row++)
        {
            renumbered[row] = validity.IsValid(row) ? named.BinarySearch((int)RowKernels.CodeAt(codes, codesPType, row)) : 0;
        }

        return distinct;
    }

    /// <summary>
    /// The words of a bitmap of the entries <see cref="Narrow"/> walks for each row it narrows rather than sorting the rows'
    /// codes: a word costs a clear, a scan and a rank where a row costs a sort's comparisons and a binary search.
    /// </summary>
    private const int SeenWordsPerRow = 8;

    /// <summary>
    /// <see cref="Narrow"/> by a bitmap of the entries the rows name: each code sets its bit, the set bits ascending are the
    /// entries, and a row's new code is its bit's rank, the bits set before it.
    /// </summary>
    /// <remarks>
    /// The same entries in the same order and the same codes as sorting the rows' codes and searching each, in a pass over
    /// the rows and one over the words. The rows of a census's edge narrowed so a chunk's dictionary to the few entries a
    /// granule reads, and its sort and searches came to a tenth of a window's paths.
    /// </remarks>
    [SkipLocalsInit]
    private static int NarrowBySeen(
        ReadOnlySpan<byte> codes, PType codesPType, in ValidityReader validity, int rows, int valuesLength, int words,
        Span<int> scratch)
    {
        Span<int> renumbered = scratch[..rows];
        Span<int> named = scratch.Slice(rows, rows);
        Block<ulong> rentedSeen = default;
        Block<int> rentedRanks = default;
        Span<ulong> seen = words <= 256 ? stackalloc ulong[256] : (rentedSeen = Blocks.Rent<ulong>(words));
        Span<int> ranks = words <= 256 ? stackalloc int[256] : (rentedRanks = Blocks.Rent<int>(words));
        seen = seen[..words];
        ranks = ranks[..words];
        try
        {
            seen.Clear();
            for (int row = 0; row < rows; row++)
            {
                if (!validity.IsValid(row))
                {
                    continue;
                }

                uint code = RowKernels.CodeAt(codes, codesPType, row);
                if (code >= (uint)valuesLength)
                {
                    ThrowCode(codes, codesPType, row, valuesLength);
                }

                seen[(int)(code >> 6)] |= 1UL << (int)(code & 63);
            }

            int distinct = 0;
            for (int w = 0; w < words; w++)
            {
                ranks[w] = distinct;
                ulong bits = seen[w];
                while (bits != 0)
                {
                    named[distinct++] = (w << 6) + System.Numerics.BitOperations.TrailingZeroCount(bits);
                    bits &= bits - 1;
                }
            }

            for (int row = 0; row < rows; row++)
            {
                if (!validity.IsValid(row))
                {
                    renumbered[row] = 0;
                    continue;
                }

                uint code = RowKernels.CodeAt(codes, codesPType, row);
                int word = (int)(code >> 6);
                renumbered[row] = ranks[word] + System.Numerics.BitOperations.PopCount(seen[word] & ((1UL << (int)(code & 63)) - 1));
            }

            return distinct;
        }
        finally
        {
            Blocks.Return(rentedSeen);
            Blocks.Return(rentedRanks);
        }
    }

    /// <summary>Each row's value through its code, the codes' and the values' nulls combined.</summary>
    private static int Gather(
        ArrayDecodeContext context, DType dtype, in ValueReader values, ReadOnlySpan<byte> codes, PType codesPType,
        int valuesLength, int produced, in ValidityReader codesValidity, Validity codesNodeValidity)
    {
        ValidityReader valuesValidity = ValidityReader.Of(context.Canonical, values.Validity);

        bool tracked = !codesNodeValidity.IsAllValid || !values.Validity.IsAllValid;

        DataBufferSet dataBuffers = DataBufferSet.Collect(context.Canonical, in values, false, default);
        try
        {
            // A Bool value array is bit-packed, so there is no fixed-width row to move and the
            // typed kernel has nothing to specialize on; it keeps the row-at-a-time loop. Every
            // other kind is a gather, which is what the kernel is.
            bool bitPacked = values.Kind == CanonicalKind.Bool;
            ValueWriter writer = bitPacked
                ? ValueWriter.Create(context, in values, produced, 0, Id)
                : ValueWriter.CreateUninitialized(context, in values, produced, 0, Id);
            ValidityWriter validity = ValidityWriter.Create(context, produced, tracked, Id);

            if (valuesValidity.IsAllInvalid)
            {
                // Every entry is null, so every row is, and a gather has no bitmap to read their
                // nulls from: the entries a take names can all be null where the whole dictionary
                // is not. The codes are still held to the entries, and nothing is copied.
                for (int row = 0; row < produced; row++)
                {
                    if (codesValidity.IsValid(row) && RowKernels.CodeAt(codes, codesPType, row) >= (uint)valuesLength)
                    {
                        ThrowCode(codes, codesPType, row, valuesLength);
                    }
                }

                writer.Bytes.Clear();
            }
            else if (bitPacked)
            {
                GatherBits(
                    in values, codes, codesPType, valuesLength, produced, in codesValidity,
                    in valuesValidity, tracked, ref writer, in validity);
            }
            else if (!tracked)
            {
                // The dense path: no validity to read, no validity to write, one load and one
                // store per row with the physical types resolved before the loop starts.
                int bad = RowKernels.Gather(
                    codes, codesPType, values.Bytes, values.Width, valuesLength,
                    writer.Bytes, produced);
                if (bad >= 0)
                {
                    ThrowCode(codes, codesPType, bad, valuesLength);
                }
            }
            else
            {
                int bad = RowKernels.GatherMasked(
                    codes, codesPType, values.Bytes, values.Width, valuesLength,
                    writer.Bytes, produced,
                    codesValidity.Bits, codesValidity.BitOffset,
                    valuesValidity.Bits, valuesValidity.BitOffset, valuesValidity.IsAllValid,
                    validity.Bits);
                if (bad >= 0)
                {
                    ThrowCode(codes, codesPType, bad, valuesLength);
                }

                // An all-invalid codes child has no bitmap to mask with, so the kernel would treat
                // every row as valid. It cannot happen through the reader -- an all-invalid child
                // collapses to ValidityKind.AllInvalid -- so it is handled here rather than costing
                // a test per row inside the kernel.
                if (codesValidity.IsAllInvalid)
                {
                    writer.Bytes.Clear();
                    validity.Bits.Clear();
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

    /// <summary>The row-at-a-time path a bit-packed value array still needs.</summary>
    private static void GatherBits(
        in ValueReader values, ReadOnlySpan<byte> codes, PType codesPType, int valuesLength,
        int produced, in ValidityReader codesValidity, in ValidityReader valuesValidity,
        bool tracked, ref ValueWriter writer, in ValidityWriter validity)
    {
        for (int row = 0; row < produced; row++)
        {
            if (!codesValidity.IsValid(row))
            {
                writer.ClearRow(row);
                continue;
            }

            uint code = RowKernels.CodeAt(codes, codesPType, row);
            if (code >= (uint)valuesLength)
            {
                ThrowCode(codes, codesPType, row, valuesLength);
            }

            int index = (int)code;
            writer.Copy(in values, index, row);
            if (tracked && valuesValidity.IsValid(index))
            {
                validity.SetValid(row);
            }
        }
    }

    // The bounds check that leads here is unconditional: the file is untrusted, so a code cannot be
    // assumed to respect the invariant the compressor kept.
    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    private static void ThrowCode(
        ReadOnlySpan<byte> codes, PType codesPType, int row, int valuesLength) =>
        CompressedThrow.Format(
            $"{Id} code {CompressedValues.ReadInteger(codes, codesPType, row)} at row {row} is " +
            $"outside [0, {valuesLength}).");
}
