using System;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Text;
using Vorticity.Arrays.Decoders.Canonical;
using Vorticity.Arrays.Metadata;
using Vorticity.Buffers;
using Vorticity.Types;

namespace Vorticity.Arrays.Decoders.Compressed;

/// <summary>
/// Decodes <c>vortex.onpair</c> into a canonical varbin view. A code is a <c>u16</c> naming one of
/// up to 65536 dictionary tokens of at most sixteen bytes, and there is no escape code because a
/// conformant dictionary holds all 256 single-byte tokens; decoding a row is therefore a plain
/// concatenation of the tokens its codes name, with the row boundaries living on the decoded side.
/// </summary>
/// <remarks>
/// The children are <c>[dict_offsets, codes, codes_offsets, uncompressed_lengths, validity?]</c>,
/// and their lengths come from the metadata rather than from the wire, because slot children do
/// not persist their own.
/// </remarks>
internal sealed partial class OnPairDecoder : ArrayDecoder
{
    /// <summary>The wire id.</summary>
    public const string Id = "vortex.onpair";

    /// <summary>The longest dictionary token, in bytes.</summary>
    private const int MaxTokenSize = 16;

    /// <summary>
    /// The largest decoded heap a selective decode will keep on the stack instead of renting.
    /// </summary>
    /// <remarks>
    /// Sized so that a take of the usual few dozen rows of short strings fits: 12 bytes is the
    /// longest value a view inlines, so anything at or under this bound can still turn out to need
    /// no buffer at all. Above it the arena is cheaper than the stack.
    /// </remarks>
    private const int InlineScratchBytes = 512;

    /// <summary>A code is a <c>u16</c>, so the dictionary holds at most 2^16 tokens.</summary>
    private const int MaxTokenCount = 1 << 16;

    /// <summary>The shared, stateless instance.</summary>
    public static readonly OnPairDecoder Instance = new OnPairDecoder();

    private OnPairDecoder()
    {
    }

    /// <inheritdoc/>
    public override ReadOnlySpan<byte> IdUtf8 => "vortex.onpair"u8;

    /// <inheritdoc/>
    public override ArrayEncodingId EncodingId => ArrayEncodingId.OnPair;

    /// <inheritdoc/>
    public override int ValidityChildOf(in ArrayNode node, DType dtype, int length) => 4;

    /// <inheritdoc/>
    public override bool SelectsWithoutFullDecode => true;

    // The writer tries the encoding on text among its candidates (OnPairPlan), with dictionaries
    // of at most 4,096 tokens; the reference implementation's run to 65,536.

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
        return node.BufferCount == 1 && node.ChildCount >= 4 &&
            context.ChildDecodesRange(in node, 1) && context.ChildDecodesRange(in node, 2) &&
            context.ChildDecodesRange(in node, 3) && context.ValidityDecodesRange(in node, 4);
    }

    /// <summary>
    /// Decodes a range of rows from its own slice of the code stream: the range's code offsets
    /// bound the slice, and its lengths size its heap, as the whole node's do for the whole stream.
    /// </summary>
    /// <remarks>
    /// The dictionary is every range's, and is decoded and checked whole for each: it is bounded by
    /// 65536 tokens of sixteen bytes, where the rows a range saves decoding are not bounded at all.
    /// </remarks>
    /// <inheritdoc/>
    public override int DecodeRange(
        ArrayDecodeContext context, in ArrayNode node, DType dtype, int length, int start, int count)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Core(context, in node, dtype, length, wanted: default, selective: false, start, count);
    }

    /// <summary>
    /// Decodes only the wanted rows, by concatenating only their codes.
    /// </summary>
    /// <remarks>
    /// Structurally identical to <c>FsstDecoder.DecodeSelected</c>, because the two encodings are
    /// twins at read time. `codes_offsets[i]..[i+1]` bounds row i's codes exactly, so a row is
    /// addressable without walking the rows before it, even though the reference implementation
    /// does not decode that way.
    ///
    /// A take of a few of the rows (<see cref="SparseRows"/>) reads the parts of its rows alone:
    /// their code offsets, each row's and the next (<see cref="OffsetPairs"/>), then the codes those
    /// bound, and their lengths. A denser one reads each part whole, once a batch, which costs less
    /// than naming most of it.
    ///
    /// The dictionary offset table is built once and shared across the wanted rows rather than per
    /// row. It is sized by the dictionary and not by the selection, so a take whose rows hold fewer
    /// codes than the dictionary holds tokens does without it and copies each token from the
    /// offsets.
    /// </remarks>
    /// <inheritdoc/>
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
        CanonicalSupport.RequireBinaryLike(dtype, Id);
        ArrayDecodeContext.RequireBufferCount(node.BufferCount, 1, Id);
        ArrayDecodeContext.RequireChildCount(node.ChildCount, 4, 5, Id);

        OnPairMetadata metadata = OnPairMetadata.Read(node.Metadata);
        bool ranged = !selective && (start != 0 || count != length);

        // Child 0: the dictionary's offsets, dict_size + 1 of them, which every read of the node
        // reads whole: decoded once for all of them when there is more than one.
        int tokenCount = CheckedTokenCount(metadata.DictionarySize);
        CanonicalNode dictOffsets = DecodePart(
            context, in node, 0, Id + " dict_offsets", metadata.DictionaryOffsetsPType, tokenCount + 1,
            shared: selective || ranged);

        // A take whose rows hold fewer codes than the dictionary holds tokens copies each token
        // through checked spans, straight from the offsets, rather than building a table of every
        // token for a few of them. Its kernel needs no proof about the offsets to stay in bounds, so
        // the dictionary is checked once for the node and not before every batch; the unchecked
        // kernels below rely on the check, and make it at every read.
        int codesLength = ArrayDecodeContext.CheckedLength(metadata.CodesLength, Id + " codes_len");
        bool fewCodes = selective && FewCodes(codesLength, length, wanted.Length, tokenCount);
        VortexBuffer dictionary = node.GetBuffer(0);
        ReadOnlySpan<long> tokens = default;
        Block<long> built = default;
        bool ascii = false;
        if (!fewCodes)
        {
            tokens = TokenTable(context, in node, dtype, metadata, dictOffsets, tokenCount, out ascii, out built);
        }
        else if (!context.IsNodeChecked(in node))
        {
            ValidateDictionary(dictOffsets, metadata.DictionaryOffsetsPType, tokenCount, dictionary);
            context.MarkNodeChecked(in node);
        }

        // Child 1: the code stream, whose length the metadata carries. A range decodes only the
        // slice its code offsets bound, once it has them.
        // A sparse take decodes the codes of its rows alone, once it has their offsets.
        bool sparse = selective && length > OffsetPairs.WholeRows && (long)wanted.Length * SparseRows < length;
        CanonicalNode codes = ranged || sparse
            ? default
            : DecodePart(context, in node, 1, Id + " codes", metadata.CodesPType, codesLength);

        // Child 2: the per-row code boundaries, len + 1 of them. Only the first and last are read:
        // a whole-array decode walks the codes in order and never needs the interior. A range needs
        // its own and the one after its last row.
        int offsetCount = ArrayDecodeContext.CheckedLength((ulong)length + 1, Id + " codes_offsets");
        CanonicalNode codesOffsets = sparse
            ? default
            : ranged
                ? DecodePartRange(
                    context, in node, 2, Id + " codes_offsets", metadata.CodesOffsetsPType, offsetCount, start, count + 1)
                : DecodePart(context, in node, 2, Id + " codes_offsets", metadata.CodesOffsetsPType, offsetCount);

        int produced = selective ? wanted.Length : count;

        // Child 3: the decoded length of each row, zero for a null one. Pushed down to a sparse take
        // alone: selecting it costs a canonical node and its buffer per split, which outweighs the
        // integer decoding it saves a denser one.
        CanonicalNode uncompressedLengths = sparse
            ? DecodePartSelected(
                context, in node, 3, Id + " uncompressed_lengths", metadata.UncompressedLengthsPType, length, wanted)
            : ranged
                ? DecodePartRange(
                    context, in node, 3, Id + " uncompressed_lengths", metadata.UncompressedLengthsPType, length, start, count)
                : DecodePart(context, in node, 3, Id + " uncompressed_lengths", metadata.UncompressedLengthsPType, length);

        Validity validity = sparse
            ? context.DecodeValiditySelected(in node, 4, dtype.Nullability, length, wanted)
            : ranged
                ? context.DecodeValidityRange(in node, 4, dtype.Nullability, length, start, count)
                : context.DecodeValidity(in node, 4, dtype.Nullability, length);
        if (selective && !sparse)
        {
            validity = Compute.CanonicalFilter.FilterValidity(context.Canonical, validity, wanted);
        }

        // Where the offsets and the length of row `wanted[k]` lie among those decoded: at the row, or, in a sparse take,
        // which decoded those of its rows alone, at k.
        Span<int> places = stackalloc int[StackRows];
        using Scratch<int> ordinals = new Scratch<int>(sparse ? produced : 0, places);
        for (int k = 0; k < ordinals.Span.Length; k++)
        {
            ordinals.Span[k] = k;
        }

        ReadOnlySpan<int> at = sparse ? ordinals.Span : wanted;
        int total = TotalDecodedLength(
            uncompressedLengths, metadata.UncompressedLengthsPType, count, at, wanted, selective,
            out int longestRow);

        // A heap nobody points into is not worth renting, and on a take that is the common case: a
        // value of 12 bytes or fewer lives inside its own view, so a selection of short rows leaves
        // the heap unread. Renting it anyway takes a block from the pool's smallest size class,
        // which retains only a few, so a batch of many splits allocates a fresh owner object for
        // nearly every one of them.
        // The bound on the longest row is what makes the stack safe, not the bound on the total:
        // a view over a value longer than MaxInlineViewLength holds a pointer into the heap, and a
        // pointer into a stack frame that is about to return is a use-after-free that no test over
        // short strings would ever catch.
        bool inlineOnly = selective
            && total <= InlineScratchBytes
            && longestRow <= CanonicalSupport.MaxInlineViewLength;
        Span<byte> scratch = inlineOnly ? stackalloc byte[InlineScratchBytes].Slice(0, total) : default;
        VortexBuffer heap = VortexBuffer.Empty;
        Span<byte> destination = scratch;
        if (!inlineOnly)
        {
            // Uninitialized: both paths below write exactly `total` bytes and refuse the stream
            // if they do not, so no byte of the heap survives the allocator.
            heap = CanonicalSupport.AllocateUninitialized(context, total, 1, out destination);
        }

        PType offsetsPType = metadata.CodesOffsetsPType;
        scoped ReadOnlySpan<byte> bounds = sparse ? default : codesOffsets.Values.Span;
        Span<long> boundsStack = stackalloc long[StackRows + 1];
        using Scratch<long> gathered = new Scratch<long>(sparse ? produced + 1 : 0, boundsStack);
        if (sparse)
        {
            codes = DecodeCodesOf(
                context, in node, metadata, codesLength, offsetCount, wanted, total, gathered.Span);
            codesLength = codes.Length;
            bounds = MemoryMarshal.AsBytes(gathered.Span);
            offsetsPType = PType.I64;
        }

        if (fewCodes)
        {
            DecodeRowsChecked(
                codes.Values.Span, metadata.CodesPType, bounds, offsetsPType, codesLength,
                dictOffsets.Values.Span, metadata.DictionaryOffsetsPType, tokenCount,
                dictionary.Span, uncompressedLengths.Values.Span,
                metadata.UncompressedLengthsPType, wanted, at, destination);
        }
        else if (selective)
        {
            DecodeRows(
                codes.Values.Span, metadata.CodesPType, bounds, offsetsPType, codesLength, tokens,
                dictionary.Span, uncompressedLengths.Values.Span,
                metadata.UncompressedLengthsPType, wanted, at, destination);
        }
        else
        {
            (int codeStart, int codeEnd) = CodeWindow(
                codesOffsets, metadata.CodesOffsetsPType, count, codesLength);
            if (ranged)
            {
                codes = DecodePartRange(
                    context, in node, 1, Id + " codes", metadata.CodesPType, codesLength, codeStart, codeEnd - codeStart);
                (codeStart, codeEnd) = (0, codeEnd - codeStart);
            }

            int written = Concatenate(
                codes.Values.Span, metadata.CodesPType, codeStart, codeEnd, tokens, dictionary.Span, destination);
            if (written != total)
            {
                CompressedThrow.Format(
                    $"{Id} decoded {written} bytes; its uncompressed lengths sum to {total}.");
            }
        }

        // A table built and not kept goes back.
        Buffers.Blocks.Return(built);

        int viewBytes = ArrayDecodeContext.CheckedMultiply(
            produced, CanonicalSupport.ViewSize, Id + " views");

        // Uninitialized: ViewKernels writes all sixteen bytes of every view. A null row stores a
        // zero length, so it consumes nothing of the heap and gets an empty view that is written
        // out rather than inherited from the allocator.
        VortexBuffer views = CanonicalSupport.AllocateUninitialized(
            context, viewBytes, CanonicalSupport.ViewSize, out Span<byte> writable);
        // The UTF-8 sweep runs over the dictionary and not over the heap: this encoding has no
        // escape, so every byte of the decoded heap is copied from the dictionary blob verbatim,
        // "the dictionary is ASCII" and "the heap is ASCII" are the same statement, and the blob
        // is bounded while the heap is not. Anything with a high byte in it falls through to the
        // per-heap sweep.
        //
        // The blob is bounded by its last offset and not by its length: `ValidateDictionary` has
        // already established that bound, and the bytes past it are the read padding the reference
        // implementation requires, which no token ever emits. A take of few codes sweeps the few
        // bytes it decoded instead of the whole dictionary. The sweep ran with the table's build,
        // and is kept with it.
        bool heapIsAscii = dtype.Kind == DTypeKind.Utf8 && !fewCodes && ascii;

        bool referenced = ViewKernels.BuildFromLengths(
            uncompressedLengths.Values.Span, metadata.UncompressedLengthsPType,
            selective && !sparse ? wanted : default, destination, writable, produced,
            dtype.Kind == DTypeKind.Utf8 && !heapIsAscii);

        // The heap is attached only if a view actually points into it. A value of 12 bytes or fewer
        // lives inside its own view, so a selection of short rows references nothing - and handing
        // the node a buffer nobody reads costs a buffer slot per split for no reader. The whole-
        // array path almost always has at least one long row and so almost always attaches it;
        // a take of a few short ones almost never does.
        if (total == 0 || !referenced)
        {
            // Nothing points into the heap, so the node carries no buffers - and when the decode
            // ran on the stack there is no buffer to carry.
            return context.Canonical.AddVarBinView(dtype, produced, validity, views, default);
        }

        Span<VortexBuffer> single = stackalloc VortexBuffer[1];
        single[0] = heap;
        return context.Canonical.AddVarBinView(dtype, produced, validity, views, single);
    }

    /// <summary>
    /// The start and size of every token of the node's dictionary (<see cref="BuildTokenTable"/>), its offsets checked: the
    /// table a read of the node before kept, or one made here.
    /// </summary>
    /// <remarks>
    /// The dictionary's check, the table and the sweep of the dictionary for ASCII each cost a pass over the tokens: a range
    /// of a node bigger than its batch reads the table its first range built and kept, with the sweep's verdict. What tells
    /// the node's table from another's is the key the context keeps it under, the segment and the node, which its recycling
    /// forgets; the tag, the tokens and the dictionary's length, only checks the shape is the same.
    /// </remarks>
    /// <param name="context">The decode.</param>
    /// <param name="node">The array.</param>
    /// <param name="dtype">Its type: a text's dictionary is swept for ASCII.</param>
    /// <param name="metadata">Its metadata, for the type of the dictionary's offsets.</param>
    /// <param name="dictOffsets">The dictionary's offsets, one more than its tokens.</param>
    /// <param name="tokenCount">The tokens.</param>
    /// <param name="ascii">Whether the dictionary of a text is ASCII throughout.</param>
    /// <param name="mine">The table when the context does not keep it, which the caller gives back; none otherwise.</param>
    private static ReadOnlySpan<long> TokenTable(
        ArrayDecodeContext context, scoped in ArrayNode node, DType dtype, OnPairMetadata metadata, scoped CanonicalNode dictOffsets,
        int tokenCount, out bool ascii, out Block<long> mine)
    {
        mine = default;
        VortexBuffer dictionary = node.GetBuffer(0);
        long tag = ((long)tokenCount << 32) | (uint)dictionary.Length;
        if (context.TryKeptTable(in node, tag, out ReadOnlySpan<long> kept, out long facts))
        {
            ascii = (facts & AsciiFact) != 0;
            return kept;
        }

        int dictionaryBytes = ValidateDictionary(dictOffsets, metadata.DictionaryOffsetsPType, tokenCount, dictionary);
        context.MarkNodeChecked(in node);
        Block<long> built = Buffers.Blocks.Rent<long>(tokenCount);
        try
        {
            BuildTokenTable(dictOffsets.Values.Span, metadata.DictionaryOffsetsPType, tokenCount, built, dictionary.Length);
        }
        catch
        {
            Buffers.Blocks.Return(built);
            throw;
        }

        ascii = dtype.Kind == DTypeKind.Utf8
            && Ascii.IsValid(dictionary.Span[..Math.Min(dictionaryBytes, dictionary.Length)]);

        // Kept for the node's next ranges when a reader names the node, before the decode can throw: the context
        // owns it from here, and no decode of the node's children keeps a table that would push it out of its ring.
        // A table not kept is the caller's, given back at the end; one a malformed row throws on is an array of the pool
        // that no account counts, which the collector takes.
        if (!context.KeepTable(in node, tag, (uint)dictionaryBytes | (ascii ? AsciiFact : 0), built))
        {
            mine = built;
        }

        return built;
    }

    /// <summary>A take of fewer than one row in this many of the node's reads the parts of its rows alone.</summary>
    private const int SparseRows = 64;

    /// <summary>Rows a take lists on the stack before it rents.</summary>
    private const int StackRows = 128;

    /// <summary>
    /// The codes of the rows of a sparse take and no other, one row's after another's, and in <paramref name="bounds"/> where
    /// each row's start among them, then where the last one's end.
    /// </summary>
    /// <param name="context">The decode.</param>
    /// <param name="node">The array.</param>
    /// <param name="metadata">Its metadata, for the types of its children.</param>
    /// <param name="codesLength">The codes the whole stream holds.</param>
    /// <param name="offsetCount">The offsets the array holds: its rows and one.</param>
    /// <param name="wanted">The rows, ascending.</param>
    /// <param name="total">The bytes the rows declare, which bound the codes they may name.</param>
    /// <param name="bounds">An entry a row and one more.</param>
    private static CanonicalNode DecodeCodesOf(
        ArrayDecodeContext context, scoped in ArrayNode node, OnPairMetadata metadata, int codesLength, int offsetCount,
        scoped ReadOnlySpan<int> wanted, int total, scoped Span<long> bounds)
    {
        Span<int> placesStack = stackalloc int[StackRows];
        using Scratch<int> places = new Scratch<int>(wanted.Length, placesStack);
        CanonicalSupport.RequireIntegerPType(metadata.CodesOffsetsPType, Id + " codes_offsets");
        CanonicalNode offsets = OffsetPairs.Decode(
            context, in node, 2, context.Types.Primitive(metadata.CodesOffsetsPType, Nullability.NonNullable), offsetCount,
            wanted, places.Span, first: false, Id + " codes_offsets");

        // Each row's codes, checked before one is read: within the stream, past the row's before it, as a selection asks its
        // rows to ascend, and together no more than the bytes declared, a token being a byte at least.
        ReadOnlySpan<byte> raw = offsets.Values.Span;
        Span<long> spansStack = stackalloc long[2 * StackRows];
        using Scratch<long> spans = new Scratch<long>(2 * wanted.Length, spansStack);
        Span<long> starts = spans.Span[..wanted.Length];
        Span<long> ends = spans.Span[wanted.Length..];
        WidenAt(raw, metadata.CodesOffsetsPType, places.Span, 0, starts);
        WidenAt(raw, metadata.CodesOffsetsPType, places.Span, 1, ends);
        long named = 0;
        long past = 0;
        for (int k = 0; k < wanted.Length; k++)
        {
            (long start, long end) = (starts[k], ends[k]);
            if (start < past || end < start || end > codesLength)
            {
                CompressedThrow.Format(
                    $"{Id} row {wanted[k]} spans codes [{start}, {end}) of a {codesLength}-code stream, whose rows before it end at {past}.");
            }

            bounds[k] = named;
            named += end - start;
            past = end;
        }

        bounds[wanted.Length] = named;
        if (named > total)
        {
            CompressedThrow.Format($"{Id} rows name {named} codes for the {total} bytes they declare.");
        }

        Block<int> rented = Buffers.Blocks.Rent<int>((int)named);
        try
        {
            Span<int> positions = rented.AsSpan(0, (int)named);
            for (int k = 0; k < wanted.Length; k++)
            {
                Span<int> row = positions[(int)bounds[k]..(int)bounds[k + 1]];
                int first = (int)starts[k];
                for (int c = 0; c < row.Length; c++)
                {
                    row[c] = first + c;
                }
            }

            return DecodePartSelected(context, in node, 1, Id + " codes", metadata.CodesPType, codesLength, positions);
        }
        finally
        {
            Buffers.Blocks.Return(rented);
        }
    }

    /// <summary>The bit of a kept table's facts that says its dictionary is ASCII; the low half is the dictionary's end.</summary>
    private const long AsciiFact = 1L << 32;

    /// <summary>
    /// Concatenates one wanted row at a time, each from its own window of the code stream.
    /// </summary>
    /// <remarks>
    /// The token table, built or kept once for the node, serves every wanted row, which is the
    /// whole reason this is not a loop over <see cref="Concatenate"/> over a table of its own.
    ///
    /// Each row concatenates into the remaining heap rather than a slice of exactly its own length.
    /// The 16-byte store is only legal while sixteen writable bytes remain, so an exactly-sized
    /// destination would push every token of every row onto the exact-copy path. The declared
    /// length is still enforced against what the row actually wrote.
    ///
    /// Row <c>wanted[k]</c>'s code offsets are those at <paramref name="at"/><c>[k]</c> and after it,
    /// and its length the one at <paramref name="at"/><c>[k]</c>.
    /// </remarks>
    private static void DecodeRows(
        ReadOnlySpan<byte> codes,
        PType codesPType,
        ReadOnlySpan<byte> codesOffsets,
        PType codesOffsetsPType,
        int codesLength,
        ReadOnlySpan<long> tokens,
        ReadOnlySpan<byte> dictionary,
        ReadOnlySpan<byte> lengths,
        PType lengthsPType,
        ReadOnlySpan<int> wanted,
        ReadOnlySpan<int> at,
        Span<byte> destination)
    {
        int written = 0;
        for (int k = 0; k < wanted.Length; k++)
        {
            int row = wanted[k];
            long start = CanonicalSupport.ReadInteger(codesOffsets, codesOffsetsPType, at[k]);
            long end = CanonicalSupport.ReadInteger(codesOffsets, codesOffsetsPType, at[k] + 1);
            if (start < 0 || end < start || end > codesLength)
            {
                CompressedThrow.Format(
                    $"{Id} row {row} spans codes [{start}, {end}) of a {codesLength}-code stream.");
            }

            int expected = (int)CanonicalSupport.ReadInteger(lengths, lengthsPType, at[k]);
            int got = Concatenate(
                codes, codesPType, (int)start, (int)end, tokens, dictionary,
                destination.Slice(written));
            if (got != expected)
            {
                CompressedThrow.Format(
                    $"{Id} row {row} decoded to {got} bytes; it declares {expected}.");
            }

            written += got;
        }
    }

    /// <summary>
    /// Whether the wanted rows hold fewer codes than the dictionary holds tokens, by the node's
    /// average: then copying each of their tokens through checked spans costs less than a table of
    /// every token.
    /// </summary>
    private static bool FewCodes(int codesLength, int length, int wanted, int tokenCount) =>
        (long)codesLength * wanted * FewCodesFactor < (long)tokenCount * Math.Max(length, 1);

    /// <summary>
    /// How many times a token copied through checked spans costs one copied through the table,
    /// the table's own cost being a token's worth per token.
    /// </summary>
    private const int FewCodesFactor = 2;

    /// <summary>
    /// Concatenates the wanted rows token by token from the dictionary's offsets, through checked
    /// spans, with no table: for a take whose codes are fewer than the dictionary's tokens.
    /// </summary>
    /// <remarks>
    /// Every bound is asked again rather than taken from the dictionary's check, which this read may
    /// have skipped as already made for the node: a file rewritten under the scan then costs an
    /// exception here, never a read or a write out of bounds. Each integer the rows need is widened
    /// at its physical type, resolved once for all of them rather than at every row and code: the
    /// rows' code bounds and lengths, then their codes, then the offsets of the tokens those name.
    /// </remarks>
    private static void DecodeRowsChecked(
        ReadOnlySpan<byte> codes,
        PType codesPType,
        ReadOnlySpan<byte> codesOffsets,
        PType codesOffsetsPType,
        int codesLength,
        ReadOnlySpan<byte> dictOffsets,
        PType offsetsPType,
        int tokenCount,
        ReadOnlySpan<byte> dictionary,
        ReadOnlySpan<byte> lengths,
        PType lengthsPType,
        ReadOnlySpan<int> wanted,
        ReadOnlySpan<int> at,
        Span<byte> destination)
    {
        int rows = wanted.Length;
        Block<long> rented = Buffers.Blocks.Rent<long>(3 * rows);
        try
        {
            Span<long> starts = rented.AsSpan(0, rows);
            Span<long> ends = rented.AsSpan(rows, rows);
            Span<long> expected = rented.AsSpan(2 * rows, rows);
            WidenAt(codesOffsets, codesOffsetsPType, at, 0, starts);
            WidenAt(codesOffsets, codesOffsetsPType, at, 1, ends);
            WidenAt(lengths, lengthsPType, at, 0, expected);

            long named = 0;
            for (int k = 0; k < rows; k++)
            {
                long start = starts[k];
                long end = ends[k];
                if (start < 0 || end < start || end > codesLength)
                {
                    CompressedThrow.Format(
                        $"{Id} row {wanted[k]} spans codes [{start}, {end}) of a {codesLength}-code stream.");
                }

                named += end - start;
            }

            // A token is at least a byte, so rows naming more codes than the bytes they declare are
            // refused before a code is read: what is read is bounded by the output.
            if (named > destination.Length)
            {
                CompressedThrow.Format(
                    $"{Id} rows name {named} codes for the {destination.Length} bytes they declare.");
            }

            CopyTokens(
                codes, codesPType, starts, ends, expected, (int)named, dictOffsets, offsetsPType,
                tokenCount, dictionary, wanted, destination);
        }
        finally
        {
            Buffers.Blocks.Return(rented);
        }
    }

    /// <summary>Copies the tokens the wanted rows name, their code bounds and lengths in hand.</summary>
    private static void CopyTokens(
        ReadOnlySpan<byte> codes,
        PType codesPType,
        ReadOnlySpan<long> starts,
        ReadOnlySpan<long> ends,
        ReadOnlySpan<long> expected,
        int named,
        ReadOnlySpan<byte> dictOffsets,
        PType offsetsPType,
        int tokenCount,
        ReadOnlySpan<byte> dictionary,
        ReadOnlySpan<int> wanted,
        Span<byte> destination)
    {
        Block<long> rentedFrom = Buffers.Blocks.Rent<long>(named);
        Block<long> rentedTo = Buffers.Blocks.Rent<long>(named);
        Block<int> rentedTokens = Buffers.Blocks.Rent<int>(named);
        try
        {
            Span<long> from = rentedFrom;
            Span<long> to = rentedTo;
            Span<int> tokens = rentedTokens;

            // The codes land where their tokens' starts will, each checked against the dictionary
            // before an offset is read at it.
            WidenRanges(codes, codesPType, starts, ends, from);
            for (int c = 0; c < named; c++)
            {
                long code = from[c];
                if ((ulong)code >= (ulong)tokenCount)
                {
                    CompressedThrow.Format(
                        $"{Id} code {code} names a token the {tokenCount}-entry dictionary does not hold.");
                }

                tokens[c] = (int)code;
            }

            WidenAt(dictOffsets, offsetsPType, tokens, 0, from);
            WidenAt(dictOffsets, offsetsPType, tokens, 1, to);

            int written = 0;
            int next = 0;
            for (int k = 0; k < wanted.Length; k++)
            {
                int length = (int)expected[k];
                Span<byte> into = destination.Slice(written, length);
                int got = 0;
                for (int stop = next + (int)(ends[k] - starts[k]); next < stop; next++)
                {
                    long start = from[next];
                    long end = to[next];
                    if (start < 0 || end <= start || end > dictionary.Length || end - start > into.Length - got)
                    {
                        CompressedThrow.Format(
                            $"{Id} row {wanted[k]} decodes past the {length} bytes it declares, or through a " +
                            $"token outside its {dictionary.Length}-byte dictionary.");
                    }

                    dictionary[(int)start..(int)end].CopyTo(into[got..]);
                    got += (int)(end - start);
                }

                if (got != length)
                {
                    CompressedThrow.Format($"{Id} row {wanted[k]} decoded to {got} bytes; it declares {length}.");
                }

                written += got;
            }
        }
        finally
        {
            Buffers.Blocks.Return(rentedTokens);
            Buffers.Blocks.Return(rentedTo);
            Buffers.Blocks.Return(rentedFrom);
        }
    }

    /// <summary>
    /// Element <c>indices[k] + shift</c> of an integer buffer for every <c>k</c>, widened as
    /// <see cref="CanonicalSupport.ReadInteger"/> widens one, the physical type resolved once.
    /// </summary>
    private static void WidenAt(
        ReadOnlySpan<byte> bytes, PType ptype, ReadOnlySpan<int> indices, int shift, Span<long> destination)
    {
        CanonicalSupport.RequireIntegerPType(ptype, Id);
        switch (ptype)
        {
            case PType.U8:
                WidenAt<byte>(bytes, indices, shift, destination);
                break;
            case PType.U16:
                WidenAt<ushort>(bytes, indices, shift, destination);
                break;
            case PType.U32:
                WidenAt<uint>(bytes, indices, shift, destination);
                break;
            case PType.U64:
                WidenAt<ulong>(bytes, indices, shift, destination);
                break;
            case PType.I8:
                WidenAt<sbyte>(bytes, indices, shift, destination);
                break;
            case PType.I16:
                WidenAt<short>(bytes, indices, shift, destination);
                break;
            case PType.I32:
                WidenAt<int>(bytes, indices, shift, destination);
                break;
            default:
                WidenAt<long>(bytes, indices, shift, destination);
                break;
        }
    }

    private static void WidenAt<T>(
        ReadOnlySpan<byte> bytes, ReadOnlySpan<int> indices, int shift, Span<long> destination)
        where T : unmanaged, IBinaryInteger<T>
    {
        ReadOnlySpan<T> typed = MemoryMarshal.Cast<byte, T>(bytes);
        for (int k = 0; k < indices.Length; k++)
        {
            destination[k] = long.CreateSaturating(typed[indices[k] + shift]);
        }
    }

    /// <summary>
    /// Elements <c>[starts[k], ends[k])</c> of an integer buffer for every <c>k</c>, one range after
    /// another, widened as <see cref="CanonicalSupport.ReadInteger"/> widens one, the physical type
    /// resolved once.
    /// </summary>
    private static void WidenRanges(
        ReadOnlySpan<byte> bytes, PType ptype, ReadOnlySpan<long> starts, ReadOnlySpan<long> ends, Span<long> destination)
    {
        CanonicalSupport.RequireIntegerPType(ptype, Id);
        switch (ptype)
        {
            case PType.U8:
                WidenRanges<byte>(bytes, starts, ends, destination);
                break;
            case PType.U16:
                WidenRanges<ushort>(bytes, starts, ends, destination);
                break;
            case PType.U32:
                WidenRanges<uint>(bytes, starts, ends, destination);
                break;
            case PType.U64:
                WidenRanges<ulong>(bytes, starts, ends, destination);
                break;
            case PType.I8:
                WidenRanges<sbyte>(bytes, starts, ends, destination);
                break;
            case PType.I16:
                WidenRanges<short>(bytes, starts, ends, destination);
                break;
            case PType.I32:
                WidenRanges<int>(bytes, starts, ends, destination);
                break;
            default:
                WidenRanges<long>(bytes, starts, ends, destination);
                break;
        }
    }

    private static void WidenRanges<T>(
        ReadOnlySpan<byte> bytes, ReadOnlySpan<long> starts, ReadOnlySpan<long> ends, Span<long> destination)
        where T : unmanaged, IBinaryInteger<T>
    {
        ReadOnlySpan<T> typed = MemoryMarshal.Cast<byte, T>(bytes);
        int next = 0;
        for (int k = 0; k < starts.Length; k++)
        {
            foreach (T value in typed[(int)starts[k]..(int)ends[k]])
            {
                destination[next++] = long.CreateSaturating(value);
            }
        }
    }

    /// <summary>
    /// Packs each token's start and size into one <see cref="long"/>: <c>start | size &lt;&lt; 32</c>.
    /// </summary>
    /// <remarks>
    /// Unpacked, describing one token costs <c>offsets[code]</c> and <c>offsets[code + 1]</c> --
    /// two bounds-checked loads on every code of the stream. Packed it is one load and one shift,
    /// and there are at most 65 536 tokens against usually far more codes.
    /// <see cref="ValidateDictionary"/> has already proved every offset lies inside the blob, never
    /// decreases and spans at most <see cref="MaxTokenSize"/>, so the table needs no checking of
    /// its own and every size fits comfortably in the high half. A table kept for a node's next
    /// ranges (<see cref="ArrayDecodeContext.KeepTable"/>) holds those proofs: its entries, not the
    /// offsets read again, bound every copy.
    /// </remarks>
    internal static void BuildTokenTable(
        ReadOnlySpan<byte> dictOffsets, PType offsetsPType, int tokenCount, Span<long> tokens, int dictionaryLength)
    {
        // The offsets' type is resolved once for the table, not once an offset.
        switch (offsetsPType)
        {
            case PType.U8:
                Tokens<byte>(dictOffsets, tokenCount, tokens, dictionaryLength);
                break;
            case PType.U16:
                Tokens<ushort>(dictOffsets, tokenCount, tokens, dictionaryLength);
                break;
            case PType.U32:
                Tokens<uint>(dictOffsets, tokenCount, tokens, dictionaryLength);
                break;
            case PType.U64:
                Tokens<ulong>(dictOffsets, tokenCount, tokens, dictionaryLength);
                break;
            case PType.I8:
                Tokens<sbyte>(dictOffsets, tokenCount, tokens, dictionaryLength);
                break;
            case PType.I16:
                Tokens<short>(dictOffsets, tokenCount, tokens, dictionaryLength);
                break;
            case PType.I32:
                Tokens<int>(dictOffsets, tokenCount, tokens, dictionaryLength);
                break;
            case PType.I64:
                Tokens<long>(dictOffsets, tokenCount, tokens, dictionaryLength);
                break;
            default:
                NotIntegers(offsetsPType);
                break;
        }
    }

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void NotIntegers(PType ptype) =>
        CompressedThrow.Format($"{Id}'s dictionary offsets must be an integer physical type; the file says {(byte)ptype}.");

    private static void Tokens<T>(ReadOnlySpan<byte> bytes, int tokenCount, Span<long> tokens, int dictionaryLength)
        where T : unmanaged, IBinaryInteger<T>
    {
        ReadOnlySpan<T> offsets = MemoryMarshal.Cast<byte, T>(bytes)[..(tokenCount + 1)];
        tokens = tokens[..tokenCount];

        // A token whose sixteen bytes from its start would run past the blob carries NearEnd, so
        // the concatenation finds such a token among many with one or rather than a compare each.
        int wideStart = dictionaryLength - MaxTokenSize;
        int previous = (int)Offset(offsets[0]);
        for (int t = 0; t < tokens.Length; t++)
        {
            int next = (int)Offset(offsets[t + 1]);
            tokens[t] = (uint)previous | (previous > wideStart ? NearEnd : 0) | ((long)(next - previous) << 32);
            previous = next;
        }
    }

    /// <summary>
    /// An offset as <see cref="CanonicalSupport.ReadInteger"/> reads one: a 64-bit unsigned one
    /// saturated to <see cref="long.MaxValue"/>, the others extended as their sign says.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long Offset<T>(T value)
        where T : unmanaged, IBinaryInteger<T> =>
        typeof(T) == typeof(ulong)
            ? (long)Math.Min(Unsafe.As<T, ulong>(ref value), (ulong)long.MaxValue)
            : long.CreateTruncating(value);

    /// <summary>The concatenation itself, with the code width resolved once.</summary>
    /// <remarks>
    /// Internal rather than private so that the kernel benchmarks can call it in the same process.
    /// It has no callers outside this file.
    /// </remarks>
    internal static int Concatenate(
        ReadOnlySpan<byte> codes,
        PType codesPType,
        int codeStart,
        int codeEnd,
        ReadOnlySpan<long> tokens,
        ReadOnlySpan<byte> dictionary,
        Span<byte> destination) => codesPType switch
        {
            PType.U8 => ConcatenateCore<byte>(codes, codeStart, codeEnd, tokens, dictionary, destination),
            PType.U16 => ConcatenateCore<ushort>(codes, codeStart, codeEnd, tokens, dictionary, destination),
            PType.U32 => ConcatenateCore<uint>(codes, codeStart, codeEnd, tokens, dictionary, destination),
            _ => ConcatenateCore<ulong>(codes, codeStart, codeEnd, tokens, dictionary, destination),
        };

    /// <summary>
    /// The concatenation with the code's physical type resolved by the JIT rather than by a switch
    /// per code.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Resolving the code width once per instantiation is what makes the inner loop cheap: moving
    /// one token otherwise costs a switch on the code's physical type, a compare against the token
    /// count, two bounds-checked loads from the offsets table, a compare of <c>written + size</c>
    /// against the destination length, and a compare of <c>start</c> against the blob's wide-store
    /// limit.
    /// </para>
    /// <para>
    /// The destination bound disappears rather than moving, and only because the
    /// wide path already implies it: <c>written &lt;= wideLimit</c> is
    /// <c>written + MaxTokenSize &lt;= destination.Length</c>, and a token is at most
    /// <see cref="MaxTokenSize"/> bytes, so <c>written + size</c> is inside by construction. The
    /// exact-copy path keeps the check, because there it is load-bearing.
    /// </para>
    /// </remarks>
    private static int ConcatenateCore<TCode>(
        ReadOnlySpan<byte> codes,
        int codeStart,
        int codeEnd,
        ReadOnlySpan<long> tokens,
        ReadOnlySpan<byte> dictionary,
        Span<byte> destination)
        where TCode : unmanaged
    {
        if (destination.Length >= 2 * StageBytes)
        {
            return Staged<TCode>(codes, codeStart, codeEnd, tokens, dictionary, destination);
        }

        return Direct<TCode>(codes, codeStart, codeEnd, tokens, dictionary, destination);
    }

    /// <summary>Bytes of output gathered in a first-level-cache buffer before they go out.</summary>
    private const int StageBytes = 8 * 1024;

    /// <summary>A token whose sixteen bytes from its start would run past the blob: bit 31 of its start.</summary>
    private const long NearEnd = 1L << 31;

    /// <summary>
    /// The concatenation of a large output: the tokens go into a buffer of
    /// <see cref="StageBytes"/> that stays in the first-level cache, eight at a time, and each full
    /// buffer goes out in one copy.
    /// </summary>
    /// <remarks>
    /// A token is written as sixteen bytes and the next overwrites the slack, so every line of the
    /// output takes several stores that overlap. Into memory the cache does not hold, each line
    /// is fetched before those stores can land, and the stores queue behind it: a scan window's
    /// output took three times as long a code as a node's that fits the first level. Gathered in
    /// a buffer that stays there, they land at once, and the copy out writes whole lines.
    /// </remarks>
    [SkipLocalsInit]
    private static int Staged<TCode>(
        ReadOnlySpan<byte> codes,
        int codeStart,
        int codeEnd,
        ReadOnlySpan<long> tokens,
        ReadOnlySpan<byte> dictionary,
        Span<byte> destination)
        where TCode : unmanaged
    {
        ReadOnlySpan<TCode> typed = MemoryMarshal.Cast<byte, TCode>(codes);
        Span<byte> stage = stackalloc byte[StageBytes + (Block * MaxTokenSize)];
        ref byte stageRef = ref MemoryMarshal.GetReference(stage);
        ref TCode codeRef = ref MemoryMarshal.GetReference(typed);
        ref long tokenRef = ref MemoryMarshal.GetReference(tokens);
        ref byte source = ref MemoryMarshal.GetReference(dictionary);
        int wideStart = dictionary.Length - MaxTokenSize;
        int written = 0;
        nint i = codeStart;
        nint filled = 0;
        while (i < codeEnd)
        {
            i = Blocks(ref codeRef, i, codeEnd, ref tokenRef, (uint)tokens.Length, ref source, ref stageRef, StageBytes, ref filled);
            if (i < codeEnd && filled < StageBytes)
            {
                // A block the fast loop would not take: a code past the dictionary, which raises
                // here, or a token too near the blob's end, copied exactly.
                uint code = WidenToken(typed[(int)i]);
                if (code >= (uint)tokens.Length)
                {
                    CompressedThrow.Format(
                        $"{Id} code {code} names a token the {tokens.Length}-entry dictionary does " +
                        "not hold.");
                }

                long packed = tokens[(int)code];
                int start = (int)(packed & (NearEnd - 1));
                int size = (int)(packed >> 32);
                if (start <= wideStart)
                {
                    Vector128.LoadUnsafe(ref Unsafe.Add(ref source, (uint)start)).StoreUnsafe(ref Unsafe.Add(ref stageRef, filled));
                }
                else
                {
                    dictionary.Slice(start, size).CopyTo(stage.Slice((int)filled, size));
                }

                filled += size;
                i++;
            }

            if (filled >= StageBytes || i >= codeEnd)
            {
                if ((uint)written + (uint)filled > (uint)destination.Length)
                {
                    CompressedThrow.Format(
                        $"{Id}: the code stream decodes to more than the {destination.Length} bytes " +
                        "its uncompressed lengths account for.");
                }

                stage[..(int)filled].CopyTo(destination[written..]);
                written += (int)filled;
                filled = 0;
            }
        }

        return written;
    }

    /// <summary>Codes a step of <see cref="Blocks{TCode}"/>.</summary>
    private const int Block = 8;

    /// <summary>
    /// Eight codes at a time into <paramref name="stage"/> while their tokens all lie in the
    /// dictionary, none too near the blob's end, and the stage has not reached
    /// <paramref name="limit"/>; returns where it stopped.
    /// </summary>
    /// <remarks>
    /// The codes are checked against the dictionary by one vector compare and the tokens' ends by
    /// one or of their packed words, so a code costs its load, its token's load, its sixteen-byte
    /// copy and its share of a tree of sums of the sizes before it, three additions deep. Calls
    /// nothing, so that its state stays in registers.
    /// </remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static nint Blocks<TCode>(
        ref TCode codes, nint i, nint end, ref long tokens, uint tokenCount, ref byte source, ref byte stage, nint limit,
        ref nint filled)
        where TCode : unmanaged
    {
        nint at = filled;
        while (i <= end - Block && at < limit)
        {
            ref TCode block = ref Unsafe.Add(ref codes, i);
            if (!AllTokens(ref block, tokenCount))
            {
                break;
            }

            long p0 = Unsafe.Add(ref tokens, (nint)WidenToken(block));
            long p1 = Unsafe.Add(ref tokens, (nint)WidenToken(Unsafe.Add(ref block, 1)));
            long p2 = Unsafe.Add(ref tokens, (nint)WidenToken(Unsafe.Add(ref block, 2)));
            long p3 = Unsafe.Add(ref tokens, (nint)WidenToken(Unsafe.Add(ref block, 3)));
            long p4 = Unsafe.Add(ref tokens, (nint)WidenToken(Unsafe.Add(ref block, 4)));
            long p5 = Unsafe.Add(ref tokens, (nint)WidenToken(Unsafe.Add(ref block, 5)));
            long p6 = Unsafe.Add(ref tokens, (nint)WidenToken(Unsafe.Add(ref block, 6)));
            long p7 = Unsafe.Add(ref tokens, (nint)WidenToken(Unsafe.Add(ref block, 7)));
            if (((((p0 | p1) | (p2 | p3)) | ((p4 | p5) | (p6 | p7))) & NearEnd) != 0)
            {
                break;
            }

            nint w0 = (nint)(p0 >> 32);
            nint w2 = (nint)(p2 >> 32);
            nint w4 = (nint)(p4 >> 32);
            nint w6 = (nint)(p6 >> 32);
            nint w01 = w0 + (nint)(p1 >> 32);
            nint w23 = w2 + (nint)(p3 >> 32);
            nint w45 = w4 + (nint)(p5 >> 32);
            nint w67 = w6 + (nint)(p7 >> 32);
            nint w03 = w01 + w23;
            nint w05 = w03 + w45;

            ref byte into = ref Unsafe.Add(ref stage, at);
            Copy(ref source, p0, ref into);
            Copy(ref source, p1, ref Unsafe.Add(ref into, w0));
            Copy(ref source, p2, ref Unsafe.Add(ref into, w01));
            Copy(ref source, p3, ref Unsafe.Add(ref into, w01 + w2));
            Copy(ref source, p4, ref Unsafe.Add(ref into, w03));
            Copy(ref source, p5, ref Unsafe.Add(ref into, w03 + w4));
            Copy(ref source, p6, ref Unsafe.Add(ref into, w05));
            Copy(ref source, p7, ref Unsafe.Add(ref into, w05 + w6));
            at += w03 + (w45 + w67);
            i += Block;
        }

        filled = at;
        return i;

        static void Copy(ref byte source, long packed, ref byte into) =>
            Vector128.LoadUnsafe(ref Unsafe.Add(ref source, (nint)(uint)packed)).StoreUnsafe(ref into);
    }

    /// <summary>Whether each of eight codes names a token of a dictionary of <paramref name="tokenCount"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool AllTokens<TCode>(ref TCode block, uint tokenCount)
        where TCode : unmanaged
    {
        if (typeof(TCode) == typeof(ushort))
        {
            return tokenCount > ushort.MaxValue ||
                !Vector128.GreaterThanOrEqualAny(
                    Vector128.LoadUnsafe(ref Unsafe.As<TCode, ushort>(ref block)), Vector128.Create((ushort)tokenCount));
        }

        if (typeof(TCode) == typeof(byte))
        {
            return tokenCount > byte.MaxValue ||
                !Vector64.GreaterThanOrEqualAny(
                    Vector64.LoadUnsafe(ref Unsafe.As<TCode, byte>(ref block)), Vector64.Create((byte)tokenCount));
        }

        bool inside = true;
        for (int k = 0; k < Block; k++)
        {
            inside &= WidenToken(Unsafe.Add(ref block, k)) < tokenCount;
        }

        return inside;
    }

    /// <summary>The concatenation of an output small enough to be written where it goes.</summary>
    private static int Direct<TCode>(
        ReadOnlySpan<byte> codes,
        int codeStart,
        int codeEnd,
        ReadOnlySpan<long> tokens,
        ReadOnlySpan<byte> dictionary,
        Span<byte> destination)
        where TCode : unmanaged
    {
        ReadOnlySpan<TCode> typed = MemoryMarshal.Cast<byte, TCode>(codes);
        int written = 0;

        // Past these points the wide store is unsafe and the exact copy takes over: the output
        // lacks sixteen writable bytes behind it, or the token lacks sixteen readable ones ahead
        // of it.
        int wideLimit = destination.Length - MaxTokenSize;
        int wideStart = dictionary.Length - MaxTokenSize;
        ref byte output = ref MemoryMarshal.GetReference(destination);
        ref byte source = ref MemoryMarshal.GetReference(dictionary);

        // Four at a time, and the reason is the dependency chain rather than the instruction count.
        // One token per iteration serializes: the store's address needs `written`, `written` needs
        // this token's size, and the size needs a load from the table indexed by a code that was
        // itself just loaded. That is a load-to-add-to-store chain of five or six cycles that
        // nothing can overlap. Four independent table loads, then a three-add prefix sum over
        // their sizes, then four stores to addresses all known at once, costs about the same chain
        // for four tokens as the serial form costs for one.
        //
        // The block runs only when it needs no test of its own: `written <= blockLimit` is
        // `written + 4 * MaxTokenSize <= destination.Length`, so all four wide stores are inside
        // by construction, and the four starts are checked against the blob's limit with a max
        // rather than four branches.
        int blockLimit = destination.Length - (4 * MaxTokenSize);
        int tokenLimit = tokens.Length;
        int i = codeStart;
        while (true)
        {
            if (i + 4 > codeEnd || written > blockLimit)
            {
                if (i >= codeEnd)
                {
                    break;
                }

                i = One(typed, i, tokens, dictionary, destination, ref output, ref source,
                    wideLimit, wideStart, ref written);
                continue;
            }

            uint a = WidenToken(typed[i]);
            uint b = WidenToken(typed[i + 1]);
            uint c = WidenToken(typed[i + 2]);
            uint d = WidenToken(typed[i + 3]);
            if (a >= (uint)tokenLimit || b >= (uint)tokenLimit ||
                c >= (uint)tokenLimit || d >= (uint)tokenLimit)
            {
                // One of the four is out of range: the single-token step re-reads them in order
                // and raises on the offending one, with its index.
                i = One(typed, i, tokens, dictionary, destination, ref output, ref source,
                    wideLimit, wideStart, ref written);
                continue;
            }

            long pa = tokens[(int)a];
            long pb = tokens[(int)b];
            long pc = tokens[(int)c];
            long pd = tokens[(int)d];

            int sa = (int)pa;
            int sb = (int)pb;
            int sc = (int)pc;
            int sd = (int)pd;
            if (((pa | pb | pc | pd) & NearEnd) != 0)
            {
                // A token too near the end of the blob for a 16-byte read. Step one and retry the
                // block: a `break` here would give up on the wide path for the whole rest of the
                // stream because of one token at the end of the dictionary.
                i = One(typed, i, tokens, dictionary, destination, ref output, ref source,
                    wideLimit, wideStart, ref written);
                continue;
            }

            int oa = written;
            int ob = oa + (int)(pa >> 32);
            int oc = ob + (int)(pb >> 32);
            int od = oc + (int)(pc >> 32);
            written = od + (int)(pd >> 32);

            Vector128.StoreUnsafe(
                Vector128.LoadUnsafe(ref Unsafe.Add(ref source, (uint)sa)),
                ref Unsafe.Add(ref output, (uint)oa));
            Vector128.StoreUnsafe(
                Vector128.LoadUnsafe(ref Unsafe.Add(ref source, (uint)sb)),
                ref Unsafe.Add(ref output, (uint)ob));
            Vector128.StoreUnsafe(
                Vector128.LoadUnsafe(ref Unsafe.Add(ref source, (uint)sc)),
                ref Unsafe.Add(ref output, (uint)oc));
            Vector128.StoreUnsafe(
                Vector128.LoadUnsafe(ref Unsafe.Add(ref source, (uint)sd)),
                ref Unsafe.Add(ref output, (uint)od));
            i += 4;
        }

        return written;
    }

    /// <summary>One token: the path the block falls back to, and the only one that can raise.</summary>
    /// <returns>The next code index.</returns>
    private static int One<TCode>(
        ReadOnlySpan<TCode> typed,
        int i,
        ReadOnlySpan<long> tokens,
        ReadOnlySpan<byte> dictionary,
        Span<byte> destination,
        ref byte output,
        ref byte source,
        int wideLimit,
        int wideStart,
        ref int written)
        where TCode : unmanaged
    {
        uint code = WidenToken(typed[i]);
        if (code >= (uint)tokens.Length)
        {
            CompressedThrow.Format(
                $"{Id} code {code} names a token the {tokens.Length}-entry dictionary does " +
                "not hold.");
        }

        long packed = tokens[(int)code];
        int start = (int)(packed & (NearEnd - 1));
        int size = (int)(packed >> 32);

        if (written <= wideLimit && start <= wideStart)
        {
            // One 16-byte store per token, then advance by the token's real length: legal because
            // the bytes past the token are garbage the next store overwrites.
            Vector128.StoreUnsafe(
                Vector128.LoadUnsafe(ref Unsafe.Add(ref source, (uint)start)),
                ref Unsafe.Add(ref output, (uint)written));
            written += size;
            return i + 1;
        }

        if (written + size > destination.Length)
        {
            CompressedThrow.Format(
                $"{Id}: the code stream decodes to more than the {destination.Length} bytes " +
                "its uncompressed lengths account for.");
        }

        dictionary.Slice(start, size).CopyTo(destination.Slice(written, size));
        written += size;
        return i + 1;
    }

    /// <summary>Widens one code, saturating anything past a token index so the check refuses it.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint WidenToken<TCode>(TCode code)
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

        ulong wide = Unsafe.As<TCode, ulong>(ref code);
        return wide > uint.MaxValue ? uint.MaxValue : (uint)wide;
    }

    /// <summary>
    /// The offsets' walk of <see cref="ValidateDictionary"/>, with their type resolved once: each
    /// token's size, one unsigned compare for both of its bounds.
    /// </summary>
    /// <returns>The last offset.</returns>
    private static long LastOffset<T>(ReadOnlySpan<byte> bytes, int tokenCount)
        where T : unmanaged, IBinaryInteger<T>
    {
        ReadOnlySpan<T> offsets = MemoryMarshal.Cast<byte, T>(bytes)[..(tokenCount + 1)];
        long previous = Offset(offsets[0]);
        if (previous != 0)
        {
            CompressedThrow.Format($"{Id}'s dictionary offsets start at {previous}, not 0.");
        }

        for (int i = 1; i < offsets.Length; i++)
        {
            long current = Offset(offsets[i]);
            if ((ulong)(current - previous - 1) >= MaxTokenSize)
            {
                BadToken(i - 1, previous, current);
            }

            previous = current;
        }

        return previous;
    }

    /// <summary>Reports a token that is empty, runs backwards, or is longer than a token can be.</summary>
    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void BadToken(int token, long start, long end)
    {
        long size = end - start;
        if (size <= 0)
        {
            CompressedThrow.Format(
                $"{Id} dictionary token {token} spans [{start}, {end}); tokens are " +
                "non-empty and their offsets increase.");
        }

        CompressedThrow.Format(
            $"{Id} dictionary token {token} is {size} bytes; the maximum is {MaxTokenSize}.");
    }

    /// <summary>
    /// <c>validate_safety</c>: the offsets must start at zero, be strictly increasing (no empty
    /// token), describe tokens of at most <see cref="MaxTokenSize"/> bytes, and end inside the blob.
    /// </summary>
    /// <returns>
    /// The dictionary's last offset, which bounds the live bytes of the blob: everything past it is
    /// read padding that no token can emit. Returned rather than read again by
    /// the caller because this walk has it in hand, and a second
    /// <see cref="CanonicalSupport.ReadInteger"/> would be a second per-node dispatch for a value
    /// already computed.
    /// </returns>
    private static int ValidateDictionary(
        CanonicalNode dictOffsets, PType ptype, int tokenCount, VortexBuffer dictionary)
    {
        ReadOnlySpan<byte> offsets = dictOffsets.Values.Span;
        long previous = ptype switch
        {
            PType.U8 => LastOffset<byte>(offsets, tokenCount),
            PType.U16 => LastOffset<ushort>(offsets, tokenCount),
            PType.U32 => LastOffset<uint>(offsets, tokenCount),
            PType.U64 => LastOffset<ulong>(offsets, tokenCount),
            PType.I8 => LastOffset<sbyte>(offsets, tokenCount),
            PType.I16 => LastOffset<short>(offsets, tokenCount),
            PType.I32 => LastOffset<int>(offsets, tokenCount),
            PType.I64 => LastOffset<long>(offsets, tokenCount),
            _ => CanonicalSupport.ReadInteger(offsets, ptype, 0),
        };

        // The logical end, not the reference implementation's read-padded one. That decoder copies
        // a fixed sixteen bytes per token and so needs padding past the last token's start; this
        // one copies the real length and needs only the last offset to fall inside the blob, which
        // accepts a padded file too and refuses only files the reference would also refuse.
        if (previous > dictionary.Length)
        {
            CompressedThrow.Format(
                $"{Id}'s dictionary offsets end at {previous}, past its {dictionary.Length}-byte blob.");
        }

        return (int)previous;
    }

    /// <summary>
    /// The half-open range of codes this array owns, <c>codes_offsets[0]..codes_offsets[length]</c>.
    /// </summary>
    private static (int Start, int End) CodeWindow(
        CanonicalNode codesOffsets, PType ptype, int length, int codesLength)
    {
        ReadOnlySpan<byte> offsets = codesOffsets.Values.Span;
        long start = CanonicalSupport.ReadInteger(offsets, ptype, 0);
        long end = CanonicalSupport.ReadInteger(offsets, ptype, length);

        if (start < 0 || end < start || end > codesLength)
        {
            CompressedThrow.Format(
                $"{Id} codes span [{start}, {end}) of a {codesLength}-code stream.");
        }

        return ((int)start, (int)end);
    }

    /// <summary>
    /// The decoded heap's size: the sum over every row, or over the selected rows only.
    /// </summary>
    /// <remarks>
    /// Summed in <see cref="long"/> and capped, because the lengths are file-supplied: a row count
    /// of 8192 each declaring <c>u64::MAX</c> would otherwise wrap into a small allocation that the
    /// decode then overruns.
    /// </remarks>
    /// <param name="lengths">The uncompressed-lengths child.</param>
    /// <param name="ptype">Its physical type.</param>
    /// <param name="length">The array's full row count.</param>
    /// <param name="at">Where each wanted row's length lies among <paramref name="lengths"/>, for a selective decode.</param>
    /// <param name="wanted">The selection, meaningful only when <paramref name="selective"/>.</param>
    /// <param name="selective">Whether to sum the selection rather than every row.</param>
    /// <param name="longestRow">The longest single row counted, which decides stack safety.</param>
    /// <returns>The decoded heap's size in bytes.</returns>
    private static int TotalDecodedLength(
        CanonicalNode lengths, PType ptype, int length, ReadOnlySpan<int> at, ReadOnlySpan<int> wanted, bool selective,
        out int longestRow)
    {
        // Typed once rather than per row, because otherwise every iteration goes through
        // `ReadInteger`'s switch on the physical type just to add one number, and this loop runs
        // over every row of the scan. The overflow cap is checked at the end instead of per row --
        // a sum of at most 2^31 values each below 2^63 cannot wrap a `long`, so the running total
        // is exact until it is tested.
        ReadOnlySpan<byte> raw = lengths.Values.Span;
        int count = selective ? at.Length : length;
        (long total, long longest, int negative) = ViewKernels.SumLengths(
            raw, ptype, selective ? at : default, count);

        if (negative >= 0)
        {
            CompressedThrow.Format(
                $"{Id} row {(selective ? wanted[negative] : negative)} declares a negative " +
                "uncompressed length.");
        }

        if (total > int.MaxValue)
        {
            CompressedThrow.Format($"{Id} uncompressed lengths sum past {int.MaxValue} bytes.");
        }

        longestRow = (int)Math.Min(longest, int.MaxValue);
        return (int)total;
    }


    /// <summary>Decodes one non-nullable integer child and checks its shape.</summary>
    /// <param name="context">The decode.</param>
    /// <param name="node">The array.</param>
    /// <param name="childIndex">The child's position.</param>
    /// <param name="name">The child, as a message names it: a constant, so that naming it costs nothing until it is needed.</param>
    /// <param name="ptype">The child's integer type.</param>
    /// <param name="length">The child's rows.</param>
    /// <param name="shared">Whether every read of the node reads the child whole, which then decodes it once for all of them.</param>
    private static CanonicalNode DecodePart(
        ArrayDecodeContext context,
        in ArrayNode node,
        int childIndex,
        string name,
        PType ptype,
        int length,
        bool shared = false)
    {
        CanonicalSupport.RequireIntegerPType(ptype, name);
        DType childType = context.Types.Primitive(ptype, Nullability.NonNullable);
        int index = shared
            ? context.DecodeWholeChild(in node, childIndex, childType, length)
            : context.DecodeChild(in node, childIndex, childType, length);
        return CanonicalSupport.RequirePrimitiveChild(context, index, ptype, length, name);
    }

    /// <summary>
    /// Decodes <paramref name="count"/> values of one non-nullable integer child from
    /// <paramref name="start"/>, as <see cref="DecodePart"/> decodes them all.
    /// </summary>
    private static CanonicalNode DecodePartRange(
        ArrayDecodeContext context,
        in ArrayNode node,
        int childIndex,
        string name,
        PType ptype,
        int length,
        int start,
        int count)
    {
        CanonicalSupport.RequireIntegerPType(ptype, name);
        DType childType = context.Types.Primitive(ptype, Nullability.NonNullable);
        int index = context.DecodeChildRange(in node, childIndex, childType, length, start, count);
        return CanonicalSupport.RequirePrimitiveChild(context, index, ptype, count, name);
    }

    /// <summary>Decodes the values of one non-nullable integer child at <paramref name="wanted"/>, ascending, alone.</summary>
    private static CanonicalNode DecodePartSelected(
        ArrayDecodeContext context,
        scoped in ArrayNode node,
        int childIndex,
        string name,
        PType ptype,
        int length,
        scoped ReadOnlySpan<int> wanted)
    {
        CanonicalSupport.RequireIntegerPType(ptype, name);
        DType childType = context.Types.Primitive(ptype, Nullability.NonNullable);
        int index = context.DecodeChildSelected(in node, childIndex, childType, length, wanted);
        return CanonicalSupport.RequirePrimitiveChild(context, index, ptype, wanted.Length, name);
    }

    private static int CheckedTokenCount(uint dictionarySize)
    {
        if (dictionarySize == 0)
        {
            CompressedThrow.Format($"{Id} declares an empty dictionary.");
        }

        if (dictionarySize > MaxTokenCount)
        {
            CompressedThrow.Format(
                $"{Id} declares {dictionarySize} dictionary tokens; a code is a u16, so at most " +
                $"{MaxTokenCount} are addressable.");
        }

        return (int)dictionarySize;
    }
}
