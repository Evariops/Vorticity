using System;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Vorticity.Arrays.Decoders.Canonical;
using Vorticity.Arrays.Metadata;
using Vorticity.Buffers;
using Vorticity.Types;

namespace Vorticity.Arrays.Decoders.Compressed;

/// <summary>
/// Decodes <c>vortex.fsst</c> into a canonical varbin view. The row boundaries sit on the decoded
/// side: <c>uncompressed_lengths</c> is the only thing that says where a value ends, and must
/// account for the decoded heap exactly, while <c>codes_offsets</c> bounds the compressed stream
/// and each row's slice of it. Only the three-buffer shape is read; the two-buffer one keeps its
/// codes in a nested <c>vortex.varbin</c> child, and canonicalizing that child inlines its short
/// values into the views, leaving no contiguous code stream to decode from.
/// </summary>
internal sealed class FsstDecoder : ArrayDecoder
{
    /// <summary>The wire id.</summary>
    public const string Id = "vortex.fsst";

    /// <summary>The shared, stateless instance.</summary>
    public static readonly FsstDecoder Instance = new FsstDecoder();

    private FsstDecoder()
    {
    }

    /// <inheritdoc/>
    public override ReadOnlySpan<byte> IdUtf8 => "vortex.fsst"u8;

    /// <inheritdoc/>
    public override ArrayEncodingId EncodingId => ArrayEncodingId.Fsst;

    /// <inheritdoc/>
    public override int ValidityChildOf(in ArrayNode node, DType dtype, int length) => 2;

    /// <inheritdoc/>
    public override bool SelectsWithoutFullDecode => true;

    /// <inheritdoc/>
    public override bool EvaluatesWithoutFullDecode => true;

    /// <summary>
    /// Answers an equality, its negation, a prefix or a pattern anywhere on the codes (<see cref="CompareStates"/>,
    /// <see cref="PrefixStates"/>, <see cref="ContainsStates"/>), a state a row; anything else declines.
    /// </summary>
    /// <inheritdoc/>
    public override bool TryEvaluate(
        ArrayDecodeContext context, in ArrayNode node, DType dtype, int length, Compute.EncodedPredicate predicate,
        ref Compute.PredicateBits bits)
    {
        if (predicate.Kind is not (Compute.EncodedPredicateKind.Compare or Compute.EncodedPredicateKind.Prefix
            or Compute.EncodedPredicateKind.Contains))
        {
            return false;
        }

        Block<byte> rented = Blocks.Rent<byte>(length);
        try
        {
            Span<byte> states = rented;
            bool answered = predicate.Kind switch
            {
                Compute.EncodedPredicateKind.Prefix => PrefixStates(context, in node, dtype, length, predicate.Literal, states),
                Compute.EncodedPredicateKind.Contains => ContainsStates(context, in node, dtype, length, predicate.Literal, states),
                _ => CompareStates(context, in node, dtype, length, predicate.Op, predicate.Literal, states),
            };
            if (answered)
            {
                bits.FromStates(states);
            }

            return answered;
        }
        finally
        {
            Blocks.Return(rented);
        }
    }

    /// <summary>
    /// Answers an equality, or its negation, over a range of the rows on their codes (<see cref="CompareStates"/>): a read
    /// of a chunk by its granules, whose region holds the codes and the offsets of their rows alone.
    /// </summary>
    /// <inheritdoc/>
    public override bool TryEvaluateRange(
        ArrayDecodeContext context, in ArrayNode node, DType dtype, int length, int start, int count,
        Compute.EncodedPredicate predicate, ref Compute.PredicateBits bits)
    {
        if (predicate.Kind != Compute.EncodedPredicateKind.Compare || start < 0 || count < 0 || start > length - count)
        {
            return false;
        }

        Block<byte> rented = Blocks.Rent<byte>(count);
        try
        {
            Span<byte> states = rented;
            if (!CompareStates(context, in node, dtype, length, predicate.Op, predicate.Literal, states, start, count))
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

    /// <summary>
    /// Answers an equality by compressing the literal and comparing code for code, so the column is
    /// never decompressed; rows <c>[start, start + count)</c> alone when <paramref name="count"/> says how many.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Equal values compress to equal codes, and equal codes decompress to equal values, so code
    /// equality is value equality. The first half holds because compression takes the longest
    /// symbol that matches at each position, where the table leaves no choice, which the literal's
    /// compression checks at each of its positions and declines otherwise; the second is
    /// decompression being a function.
    /// </para>
    /// <para>
    /// Only equality and its negation. An ordering on codes is not an ordering on the bytes they
    /// stand for -- a symbol's code says nothing about where its bytes sort -- so anything else
    /// declines and the scan decodes the column instead.
    /// </para>
    /// <para>
    /// Most rows are rejected by their offsets alone: a row whose code slice is not the needle's
    /// length cannot equal it, and that is two integer reads against touching its bytes. Only the
    /// rows of the right length are compared, which on a selective equality is few.
    /// </para>
    /// <para>
    /// The uncompressed lengths are not read at all. They size the decoded heap, and there is no
    /// heap here.
    /// </para>
    /// </remarks>
    private static bool CompareStates(
        ArrayDecodeContext context, in ArrayNode node, DType dtype, int length,
        Expressions.ComparisonOp op, Expressions.FilterLiteral literal, Span<byte> destination, int start = 0, int count = -1)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (op is not (Expressions.ComparisonOp.Equal or Expressions.ComparisonOp.NotEqual) ||
            literal.Kind != Expressions.FilterLiteralKind.Bytes ||
            node.BufferCount != 3)
        {
            return false;
        }

        CanonicalSupport.RequireBinaryLike(dtype, Id);
        ArrayDecodeContext.RequireChildCount(node.ChildCount, 2, 3, Id);

        FsstMetadata metadata = FsstMetadata.Read(node.Metadata);
        FsstSymbolTable table = FsstSymbolTable.Create(
            node.GetBuffer(0).Span, node.GetBuffer(1).Span, Id);

        ReadOnlySpan<byte> needle = literal.BytesValue;
        Block<byte> rented = Blocks.Rent<byte>(FsstSymbolTable.MaxCompressedLength(needle.Length) + 1);
        try
        {
            if (!table.TryCompress(needle, rented, out int needleLength))
            {
                return false;
            }

            ReadOnlySpan<byte> wanted = rented.AsSpan(0, needleLength);
            PType offsetsPType = metadata.CodesOffsetsPType;
            scoped ReadOnlySpan<byte> raw;
            scoped ReadOnlySpan<byte> stream;
            scoped ValidityReader rows;
            if (count < 0)
            {
                RowCodes(context, in node, dtype, length, offsetsPType, out raw, out stream, out rows);
            }
            else
            {
                RowCodesRange(context, in node, dtype, length, start, count, offsetsPType, out raw, out stream, out rows);
                length = count;
            }

            byte match = op == Expressions.ComparisonOp.Equal
                ? Compute.Trilean.True
                : Compute.Trilean.False;
            byte miss = op == Expressions.ComparisonOp.Equal
                ? Compute.Trilean.False
                : Compute.Trilean.True;

            // The physical type of the offsets is resolved once for the whole loop: reading each
            // offset through a switch on the type would put that switch on every row, and this loop
            // reads two offsets a row.
            switch (offsetsPType)
            {
                case PType.U8: Match<byte>(raw, stream, wanted, in rows, length, match, miss, destination); break;
                case PType.U16: Match<ushort>(raw, stream, wanted, in rows, length, match, miss, destination); break;
                case PType.U32: Match<uint>(raw, stream, wanted, in rows, length, match, miss, destination); break;
                case PType.U64: Match<ulong>(raw, stream, wanted, in rows, length, match, miss, destination); break;
                case PType.I8: Match<sbyte>(raw, stream, wanted, in rows, length, match, miss, destination); break;
                case PType.I16: Match<short>(raw, stream, wanted, in rows, length, match, miss, destination); break;
                case PType.I32: Match<int>(raw, stream, wanted, in rows, length, match, miss, destination); break;
                case PType.I64: Match<long>(raw, stream, wanted, in rows, length, match, miss, destination); break;
                default: return false;
            }

            return true;
        }
        finally
        {
            Blocks.Return(rented);
        }
    }

    /// <summary>
    /// Answers a prefix on the codes: the codes every row that starts with the prefix shares are
    /// compared as bytes, and only the few bytes past them are decoded.
    /// </summary>
    /// <remarks>
    /// <para>
    /// It rests on the rule <see cref="CompareStates"/> rests on, that compression takes the longest
    /// symbol matching at each position; <see cref="FsstPrefix"/> says why that fixes the codes a
    /// row starting with the prefix opens with.
    /// </para>
    /// <para>
    /// A row whose codes do not start that way is rejected without a byte decoded, and a row that
    /// passes decodes a code or a few. The block decode of the column, which measured as costly as
    /// decoding each row only as far as the prefix, and the views over it, are not built at all.
    /// </para>
    /// </remarks>
    private static bool PrefixStates(
        ArrayDecodeContext context, in ArrayNode node, DType dtype, int length,
        Expressions.FilterLiteral literal, Span<byte> destination)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (literal.Kind != Expressions.FilterLiteralKind.Bytes ||
            dtype.Kind is not (DTypeKind.Utf8 or DTypeKind.Binary) ||
            node.BufferCount != 3)
        {
            return false;
        }

        CanonicalSupport.RequireBinaryLike(dtype, Id);
        ArrayDecodeContext.RequireChildCount(node.ChildCount, 2, 3, Id);

        FsstMetadata metadata = FsstMetadata.Read(node.Metadata);
        FsstSymbolTable table = FsstSymbolTable.Create(
            node.GetBuffer(0).Span, node.GetBuffer(1).Span, Id);

        ReadOnlySpan<byte> prefix = literal.BytesValue;
        Block<byte> rented = Blocks.Rent<byte>(FsstSymbolTable.MaxCompressedLength(prefix.Length) + 1);
        try
        {
            if (!FsstPrefix.TryCreate(table, prefix, rented, out FsstPrefix starts))
            {
                return false;
            }

            PType offsetsPType = metadata.CodesOffsetsPType;
            RowCodes(context, in node, dtype, length, offsetsPType, out ReadOnlySpan<byte> raw, out ReadOnlySpan<byte> stream, out ValidityReader rows);
            switch (offsetsPType)
            {
                case PType.U8: Prefix<byte>(raw, stream, in starts, in rows, length, destination); break;
                case PType.U16: Prefix<ushort>(raw, stream, in starts, in rows, length, destination); break;
                case PType.U32: Prefix<uint>(raw, stream, in starts, in rows, length, destination); break;
                case PType.U64: Prefix<ulong>(raw, stream, in starts, in rows, length, destination); break;
                case PType.I8: Prefix<sbyte>(raw, stream, in starts, in rows, length, destination); break;
                case PType.I16: Prefix<short>(raw, stream, in starts, in rows, length, destination); break;
                case PType.I32: Prefix<int>(raw, stream, in starts, in rows, length, destination); break;
                case PType.I64: Prefix<long>(raw, stream, in starts, in rows, length, destination); break;
                default: return false;
            }

            return true;
        }
        finally
        {
            Blocks.Return(rented);
        }
    }

    /// <summary>
    /// Answers a pattern anywhere in the rows on their codes, by the automaton <see cref="FsstContains"/> builds over the
    /// chunk's symbols: a code a step, no byte decoded.
    /// </summary>
    private static bool ContainsStates(
        ArrayDecodeContext context, in ArrayNode node, DType dtype, int length,
        Expressions.FilterLiteral literal, Span<byte> destination)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (literal.Kind != Expressions.FilterLiteralKind.Bytes ||
            dtype.Kind is not (DTypeKind.Utf8 or DTypeKind.Binary) ||
            node.BufferCount != 3)
        {
            return false;
        }

        CanonicalSupport.RequireBinaryLike(dtype, Id);
        ArrayDecodeContext.RequireChildCount(node.ChildCount, 2, 3, Id);

        FsstMetadata metadata = FsstMetadata.Read(node.Metadata);
        FsstSymbolTable table = FsstSymbolTable.Create(node.GetBuffer(0).Span, node.GetBuffer(1).Span, Id);
        using FsstContains? pattern = FsstContains.Create(table, literal.BytesValue);
        if (pattern is null)
        {
            return false;
        }

        PType offsetsPType = metadata.CodesOffsetsPType;
        RowCodes(context, in node, dtype, length, offsetsPType, out ReadOnlySpan<byte> raw, out ReadOnlySpan<byte> stream, out ValidityReader rows);
        switch (offsetsPType)
        {
            case PType.U8: Contains<byte>(raw, stream, pattern, in rows, length, destination); break;
            case PType.U16: Contains<ushort>(raw, stream, pattern, in rows, length, destination); break;
            case PType.U32: Contains<uint>(raw, stream, pattern, in rows, length, destination); break;
            case PType.U64: Contains<ulong>(raw, stream, pattern, in rows, length, destination); break;
            case PType.I8: Contains<sbyte>(raw, stream, pattern, in rows, length, destination); break;
            case PType.I16: Contains<short>(raw, stream, pattern, in rows, length, destination); break;
            case PType.I32: Contains<int>(raw, stream, pattern, in rows, length, destination); break;
            case PType.I64: Contains<long>(raw, stream, pattern, in rows, length, destination); break;
            default: return false;
        }

        return true;
    }

    /// <summary>Marks the rows that hold the pattern, with the offsets typed once, as <see cref="Prefix{T}"/>.</summary>
    /// <remarks>Not inlined, as <see cref="Match{T}"/> is not.</remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Contains<T>(
        ReadOnlySpan<byte> raw, ReadOnlySpan<byte> stream, FsstContains pattern,
        in ValidityReader rows, int length, Span<byte> destination)
        where T : unmanaged, System.Numerics.IBinaryInteger<T>
    {
        ReadOnlySpan<T> offsets = System.Runtime.InteropServices.MemoryMarshal
            .Cast<byte, T>(raw)[..(length + 1)];
        long origin = Origin(offsets[0], stream.Length);
        long previous = origin;
        bool allValid = rows.IsAllValid;
        for (int row = 0; row < length; row++)
        {
            long next = long.CreateSaturating(offsets[row + 1]);
            if (next < previous || next - origin > stream.Length)
            {
                BadSpan(row, previous, next, stream.Length);
            }

            int start = (int)(previous - origin);
            int size = (int)(next - previous);
            previous = next;

            if (!allValid && !rows.IsValid(row))
            {
                destination[row] = Compute.Trilean.Unknown;
                continue;
            }

            destination[row] = pattern.Match(stream.Slice(start, size)) ? Compute.Trilean.True : Compute.Trilean.False;
        }
    }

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
        return node.BufferCount == 3 && node.ChildCount >= 2 &&
            context.ChildDecodesRange(in node, 0) && context.ChildDecodesRange(in node, 1) &&
            context.ValidityDecodesRange(in node, 2);
    }

    /// <summary>
    /// Decodes the range's slice of the code stream in one pass, as the whole node decodes the
    /// whole stream: the range's code offsets bound its slice, and its lengths size its heap.
    /// </summary>
    /// <inheritdoc/>
    public override int DecodeRange(
        ArrayDecodeContext context, in ArrayNode node, DType dtype, int length, int start, int count)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Core(context, in node, dtype, length, wanted: default, selective: false, start, count);
    }

    /// <summary>
    /// Decodes only the wanted rows, by decompressing only their codes.
    /// </summary>
    /// <remarks>
    /// This is possible because <c>codes_offsets[i]..[i+1]</c> bounds row <c>i</c>'s codes exactly,
    /// so a row's compressed bytes are addressable without walking the rows before it. Decoding the
    /// stream in one pass and cutting the result with the uncompressed lengths is the right shape
    /// for a full scan and the wrong one for a take; the general rule that a variable-length
    /// encoding cannot reach a row without the rows before it does not hold for this one.
    ///
    /// A take of a few of the rows (<see cref="SparseRows"/>) reads of <c>codes_offsets</c> the offsets its
    /// rows need alone, each row's and the next (<see cref="OffsetPairs"/>); a denser one reads them whole, which
    /// costs less than naming most of them.
    /// </remarks>
    /// <inheritdoc/>
    public override int DecodeSelected(
        ArrayDecodeContext context, in ArrayNode node, DType dtype, int length,
        ReadOnlySpan<int> wanted)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Core(context, in node, dtype, length, wanted, selective: true, start: 0, count: wanted.Length);
    }

    [SkipLocalsInit]
    private static int Core(
        ArrayDecodeContext context, in ArrayNode node, DType dtype, int length,
        ReadOnlySpan<int> wanted, bool selective, int start, int count)
    {
        CanonicalSupport.RequireBinaryLike(dtype, Id);
        if (node.BufferCount == 2)
        {
            CompressedThrow.Format(
                $"{Id} in its two-buffer form stores its codes as a nested vortex.varbin array; " +
                "this build reads only the three-buffer form.");
        }

        ArrayDecodeContext.RequireBufferCount(node.BufferCount, 3, Id);
        ArrayDecodeContext.RequireChildCount(node.ChildCount, 2, 3, Id);

        FsstMetadata metadata = FsstMetadata.Read(node.Metadata);

        // The padded decode tables are built once per call and handed to whichever path runs. That
        // is not once per take: a take's rows are spread over the file, so each tends to land in
        // its own split and pay its own build. Sharing one prepared table across the splits of a
        // scan would have to live in the scan's own scratch rather than here.
        Span<byte> symbolScratch = stackalloc byte[FsstSymbolTable.SymbolScratchBytes];
        Span<byte> widthScratch = stackalloc byte[FsstSymbolTable.WidthScratchBytes];
        FsstDecodeTable table = FsstSymbolTable
            .Create(node.GetBuffer(0).Span, node.GetBuffer(1).Span, Id)
            .Prepare(symbolScratch, widthScratch);

        int produced = count;
        bool ranged = !selective && (start != 0 || count != length);

        // The lengths are pushed down: one per wanted row is all the views need, and the child is
        // free to specialize its own take.
        PType lengthsPType = metadata.UncompressedLengthsPType;
        CanonicalSupport.RequireIntegerPType(lengthsPType, Id + " uncompressed_lengths");
        DType lengthsType = context.Types.Primitive(lengthsPType, Nullability.NonNullable);
        int lengthsIndex = selective
            ? context.DecodeChildSelected(in node, 0, lengthsType, length, wanted)
            : ranged
                ? context.DecodeChildRange(in node, 0, lengthsType, length, start, count)
                : context.DecodeChild(in node, 0, lengthsType, length);
        CanonicalNode uncompressedLengths = CanonicalSupport.RequirePrimitiveChild(
            context, lengthsIndex, lengthsPType, produced, Id + " uncompressed_lengths");

        // VarBin offsets are len + 1, and they bound the code stream rather than the decoded one: a
        // range of rows needs its own offsets and the one after its last row.
        PType offsetsPType = metadata.CodesOffsetsPType;
        CanonicalSupport.RequireIntegerPType(offsetsPType, Id + " codes_offsets");
        int offsetCount = ArrayDecodeContext.CheckedLength((ulong)length + 1, Id + " codes_offsets");
        DType offsetsType = context.Types.Primitive(offsetsPType, Nullability.NonNullable);
        bool sparse = selective && length > OffsetPairs.WholeRows && (long)wanted.Length * SparseRows < length;
        Span<int> pairsStack = stackalloc int[StackRows];
        using Scratch<int> pairs = new Scratch<int>(sparse ? wanted.Length : 0, pairsStack);
        CanonicalNode codesOffsets;
        if (sparse)
        {
            codesOffsets = OffsetPairs.Decode(
                context, in node, 1, offsetsType, offsetCount, wanted, pairs.Span, first: false, Id + " codes_offsets");
        }
        else
        {
            int offsetsIndex = ranged
                ? context.DecodeChildRange(in node, 1, offsetsType, offsetCount, start, count + 1)
                : context.DecodeChild(in node, 1, offsetsType, offsetCount);
            codesOffsets = CanonicalSupport.RequirePrimitiveChild(
                context, offsetsIndex, offsetsPType, ranged ? count + 1 : offsetCount, Id + " codes_offsets");
        }

        Validity validity = ranged
            ? context.DecodeValidityRange(in node, 2, dtype.Nullability, length, start, count)
            : context.DecodeValidity(in node, 2, dtype.Nullability, length);
        if (selective)
        {
            validity = Compute.CanonicalFilter.FilterValidity(context.Canonical, validity, wanted);
        }

        VortexBuffer codes = node.GetBuffer(2);

        int total = TotalDecodedLength(uncompressedLengths, lengthsPType, produced);
        // Uninitialized: the decode writes exactly `total` bytes and the check below refuses the
        // stream if it does not, so no byte of the heap survives the allocator.
        VortexBuffer heap = CanonicalSupport.AllocateUninitialized(
            context, total, 1, out Span<byte> destination);

        uint escapeBits = 0;
        if (selective)
        {
            DecodeRows(table, codesOffsets, offsetsPType, codes, uncompressedLengths,
                lengthsPType, wanted, sparse ? pairs.Span : wanted, destination, ref escapeBits);
        }
        else
        {
            ReadOnlySpan<byte> stream = CodeStream(codesOffsets, offsetsPType, produced, codes);
            int written = table.Decode(stream, destination, Id, ref escapeBits);
            if (written != total)
            {
                CompressedThrow.Format(
                    $"{Id} decoded {written} bytes; its uncompressed lengths sum to {total}.");
            }
        }

        // The validity sweep is skipped only when the heap is provably ASCII, and the proof is two
        // facts about where its bytes came from rather than a look at the bytes: every byte is
        // either one of the first `width` bytes of some symbol, all below 0x80 whenever
        // `SymbolsAreAscii` holds, or a byte the escape path wrote, all of which `escapeBits` has
        // accumulated. ASCII is valid text, so there is nothing left to check. Anything else falls
        // through to validating the whole heap, for the same guarantee at the price of reading it.
        bool heapIsAscii = table.SymbolsAreAscii && (escapeBits & 0x80) == 0;
        bool requireUtf8 = dtype.Kind == DTypeKind.Utf8 && !heapIsAscii;

        int viewBytes = ArrayDecodeContext.CheckedMultiply(
            produced, CanonicalSupport.ViewSize, Id + " views");

        // Uninitialized: the view kernel writes all sixteen bytes of every view, null rows included.
        // A null row declares a zero length, so it consumes nothing of the heap and gets an empty
        // view, which is written rather than inherited from the allocator.
        VortexBuffer views = CanonicalSupport.AllocateUninitialized(
            context, viewBytes, CanonicalSupport.ViewSize, out Span<byte> writable);
        // No `wanted` indirection: the lengths child was decoded selectively, so it already holds
        // exactly the produced rows in selection order.
        ViewKernels.BuildFromLengths(
            uncompressedLengths.Values.Span, lengthsPType, default, destination, writable, produced,
            requireUtf8);

        if (total == 0)
        {
            return context.Canonical.AddVarBinView(dtype, produced, validity, views, default);
        }

        Span<VortexBuffer> single = stackalloc VortexBuffer[1];
        single[0] = heap;
        return context.Canonical.AddVarBinView(dtype, produced, validity, views, single);
    }

    /// <summary>
    /// Decompresses one wanted row at a time, each from its own slice of the code stream.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Each row is decoded into the remaining heap rather than into a slice of exactly its own
    /// length, and the difference is not cosmetic. The kernel's fast path is an 8-byte store per
    /// symbol that it may only take while 8 bytes of slack remain; handed a destination cut to the
    /// row's exact size, every symbol in every row would fall to the narrow tail path instead. The
    /// declared length is still enforced - the kernel's return value must equal it - so cutting the
    /// span adds nothing a check does not already give.
    /// </para>
    /// <para>
    /// The offsets are read at their type, resolved once, and each row's decoded size is kept and
    /// checked against its declared length once the rows are decoded, the lengths at their type
    /// too: read through a switch, the two offsets and the length cost a row three dispatches.
    /// Row <c>wanted[k]</c>'s offsets are those at <paramref name="at"/><c>[k]</c> and after it.
    /// </para>
    /// </remarks>
    private static void DecodeRows(
        in FsstDecodeTable table,
        CanonicalNode offsets,
        PType offsetsPType,
        VortexBuffer codes,
        CanonicalNode lengths,
        PType lengthsPType,
        ReadOnlySpan<int> wanted,
        ReadOnlySpan<int> at,
        Span<byte> destination,
        ref uint escapeBits)
    {
        ReadOnlySpan<byte> rawOffsets = offsets.Values.Span;
        ReadOnlySpan<byte> stream = codes.Span;
        Span<int> stack = stackalloc int[StackRows];
        using Scratch<int> sizes = new Scratch<int>(wanted.Length, stack);
        switch (offsetsPType)
        {
            case PType.U8:
                DecodeRows<byte>(table, rawOffsets, stream, wanted, at, destination, sizes.Span, ref escapeBits);
                break;
            case PType.U16:
                DecodeRows<ushort>(table, rawOffsets, stream, wanted, at, destination, sizes.Span, ref escapeBits);
                break;
            case PType.U32:
                DecodeRows<uint>(table, rawOffsets, stream, wanted, at, destination, sizes.Span, ref escapeBits);
                break;
            case PType.U64:
                DecodeRows<ulong>(table, rawOffsets, stream, wanted, at, destination, sizes.Span, ref escapeBits);
                break;
            case PType.I8:
                DecodeRows<sbyte>(table, rawOffsets, stream, wanted, at, destination, sizes.Span, ref escapeBits);
                break;
            case PType.I16:
                DecodeRows<short>(table, rawOffsets, stream, wanted, at, destination, sizes.Span, ref escapeBits);
                break;
            case PType.I32:
                DecodeRows<int>(table, rawOffsets, stream, wanted, at, destination, sizes.Span, ref escapeBits);
                break;
            default:
                DecodeRows<long>(table, rawOffsets, stream, wanted, at, destination, sizes.Span, ref escapeBits);
                break;
        }

        ReadOnlySpan<byte> rawLengths = lengths.Values.Span;
        switch (lengthsPType)
        {
            case PType.U8:
                RequireDeclared<byte>(rawLengths, sizes.Span, wanted);
                break;
            case PType.U16:
                RequireDeclared<ushort>(rawLengths, sizes.Span, wanted);
                break;
            case PType.U32:
                RequireDeclared<uint>(rawLengths, sizes.Span, wanted);
                break;
            case PType.U64:
                RequireDeclared<ulong>(rawLengths, sizes.Span, wanted);
                break;
            case PType.I8:
                RequireDeclared<sbyte>(rawLengths, sizes.Span, wanted);
                break;
            case PType.I16:
                RequireDeclared<short>(rawLengths, sizes.Span, wanted);
                break;
            case PType.I32:
                RequireDeclared<int>(rawLengths, sizes.Span, wanted);
                break;
            default:
                RequireDeclared<long>(rawLengths, sizes.Span, wanted);
                break;
        }
    }

    /// <summary>
    /// A take of fewer than one row in this many of the node's reads the offsets of its rows alone.
    /// </summary>
    private const int SparseRows = 256;

    /// <summary>Rows of a selection whose decoded sizes are kept on the stack.</summary>
    private const int StackRows = 256;

    /// <summary>The rows of <see cref="DecodeRows"/>, their offsets at <typeparamref name="T"/>.</summary>
    private static void DecodeRows<T>(
        in FsstDecodeTable table,
        ReadOnlySpan<byte> rawOffsets,
        ReadOnlySpan<byte> stream,
        ReadOnlySpan<int> wanted,
        ReadOnlySpan<int> at,
        Span<byte> destination,
        Span<int> sizes,
        ref uint escapeBits)
        where T : unmanaged, System.Numerics.IBinaryInteger<T>
    {
        ReadOnlySpan<T> typed = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, T>(rawOffsets);
        int written = 0;
        for (int k = 0; k < wanted.Length; k++)
        {
            int lies = at[k];
            long start = long.CreateSaturating(typed[lies]);
            long end = long.CreateSaturating(typed[lies + 1]);
            if (start < 0 || end < start || end > stream.Length)
            {
                BadRow(wanted[k], start, end, stream.Length);
            }

            int got = table.Decode(
                stream.Slice((int)start, (int)(end - start)), destination.Slice(written), Id,
                ref escapeBits);
            sizes[k] = got;
            written += got;
        }
    }

    /// <summary>Refuses a wanted row whose decoded size is not the length it declares.</summary>
    private static void RequireDeclared<T>(ReadOnlySpan<byte> rawLengths, ReadOnlySpan<int> sizes, ReadOnlySpan<int> wanted)
        where T : unmanaged, System.Numerics.IBinaryInteger<T>
    {
        ReadOnlySpan<T> declared = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, T>(rawLengths)[..sizes.Length];
        for (int k = 0; k < sizes.Length; k++)
        {
            long expected = long.CreateSaturating(declared[k]);
            if (sizes[k] != expected)
            {
                CompressedThrow.Format(
                    $"{Id} row {wanted[k]} decoded to {sizes[k]} bytes; it declares {expected}.");
            }
        }
    }

    /// <summary>Refuses a wanted row whose codes do not lie in the codes buffer.</summary>
    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void BadRow(int row, long start, long end, int stream) =>
        CompressedThrow.Format(
            $"{Id} row {row} spans codes [{start}, {end}) of a {stream}-byte codes buffer.");

    /// <summary>
    /// The extent of the code stream, <c>offsets[0]..offsets[length]</c>, validated against the
    /// codes buffer.
    /// </summary>
    private static ReadOnlySpan<byte> CodeStream(
        CanonicalNode offsets, PType ptype, int length, VortexBuffer codes)
    {
        ReadOnlySpan<byte> raw = offsets.Values.Span;
        long start = CanonicalSupport.ReadInteger(raw, ptype, 0);
        long end = CanonicalSupport.ReadInteger(raw, ptype, length);

        if (start < 0 || end < start || end > codes.Length)
        {
            // Not the generic throw helper: a ref struct cannot be its type argument.
            CompressedThrow.Format(
                $"{Id} codes span [{start}, {end}) of a {codes.Length}-byte codes buffer.");
        }

        return codes.Span.Slice((int)start, (int)(end - start));
    }

    /// <summary>The offsets child's bytes, the code stream they bound, and the column's validity.</summary>
    private static void RowCodes(
        ArrayDecodeContext context, in ArrayNode node, DType dtype, int length, PType offsetsPType,
        out ReadOnlySpan<byte> raw, out ReadOnlySpan<byte> stream, out ValidityReader rows)
    {
        CanonicalSupport.RequireIntegerPType(offsetsPType, Id + " codes_offsets");
        int offsetCount = ArrayDecodeContext.CheckedLength(
            (ulong)length + 1, Id + " codes_offsets");
        DType offsetsType = context.Types.Primitive(offsetsPType, Nullability.NonNullable);
        int offsetsIndex = context.DecodeChild(in node, 1, offsetsType, offsetCount);
        CanonicalNode codesOffsets = CanonicalSupport.RequirePrimitiveChild(
            context, offsetsIndex, offsetsPType, offsetCount, Id + " codes_offsets");

        stream = CodeStream(codesOffsets, offsetsPType, length, node.GetBuffer(2));
        raw = codesOffsets.Values.Span;

        Validity validity = context.DecodeValidity(in node, 2, dtype.Nullability, length);
        rows = ValidityReader.Of(context.Canonical, validity);
    }

    /// <summary>
    /// As <see cref="RowCodes"/>, for rows <c>[start, start + count)</c> alone: their offsets, the codes those bound, and
    /// their validity, each read as a decode of the same rows reads them.
    /// </summary>
    private static void RowCodesRange(
        ArrayDecodeContext context, in ArrayNode node, DType dtype, int length, int start, int count, PType offsetsPType,
        out ReadOnlySpan<byte> raw, out ReadOnlySpan<byte> stream, out ValidityReader rows)
    {
        CanonicalSupport.RequireIntegerPType(offsetsPType, Id + " codes_offsets");
        int offsetCount = ArrayDecodeContext.CheckedLength((ulong)length + 1, Id + " codes_offsets");
        DType offsetsType = context.Types.Primitive(offsetsPType, Nullability.NonNullable);
        int offsetsIndex = context.DecodeChildRange(in node, 1, offsetsType, offsetCount, start, count + 1);
        CanonicalNode codesOffsets = CanonicalSupport.RequirePrimitiveChild(
            context, offsetsIndex, offsetsPType, count + 1, Id + " codes_offsets");

        stream = CodeStream(codesOffsets, offsetsPType, count, node.GetBuffer(2));
        raw = codesOffsets.Values.Span;

        Validity validity = context.DecodeValidityRange(in node, 2, dtype.Nullability, length, start, count);
        rows = ValidityReader.Of(context.Canonical, validity);
    }

    /// <summary>Marks the rows that start with a prefix, with the offsets typed once, as <see cref="Match{T}"/>.</summary>
    /// <remarks>Not inlined, as <see cref="Match{T}"/> is not.</remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Prefix<T>(
        ReadOnlySpan<byte> raw, ReadOnlySpan<byte> stream, in FsstPrefix starts,
        in ValidityReader rows, int length, Span<byte> destination)
        where T : unmanaged, System.Numerics.IBinaryInteger<T>
    {
        ReadOnlySpan<T> offsets = System.Runtime.InteropServices.MemoryMarshal
            .Cast<byte, T>(raw)[..(length + 1)];
        long origin = Origin(offsets[0], stream.Length);
        long previous = origin;

        // Asked once: a column with no nulls, the common one, costs no call a row to say so.
        bool allValid = rows.IsAllValid;
        for (int row = 0; row < length; row++)
        {
            long next = long.CreateSaturating(offsets[row + 1]);
            if (next < previous || next - origin > stream.Length)
            {
                BadSpan(row, previous, next, stream.Length);
            }

            int start = (int)(previous - origin);
            int size = (int)(next - previous);
            previous = next;

            if (!allValid && !rows.IsValid(row))
            {
                destination[row] = Compute.Trilean.Unknown;
                continue;
            }

            destination[row] = starts.Match(stream.Slice(start, size))
                ? Compute.Trilean.True
                : Compute.Trilean.False;
        }
    }

    /// <summary>
    /// Refuses a row whose codes run backwards or past the stream: out of the loops that read the
    /// offsets, whose state a message built inline would push to the stack.
    /// </summary>
    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void BadSpan(int row, long previous, long next, int stream) =>
        CompressedThrow.Format($"{Id} row {row} spans codes [{previous}, {next}) of a {stream}-byte stream.");

    /// <summary>
    /// The first offset of the rows' codes as a long. Every offset is read saturated, so that one past a long, of 64-bit
    /// unsigned offsets, falls past the stream and into <see cref="BadSpan"/>, where a checked conversion threw the
    /// arithmetic's overflow; the first one alone, which the others are measured from, is refused here.
    /// </summary>
    private static long Origin<T>(T first, int stream)
        where T : System.Numerics.IBinaryInteger<T>
    {
        long origin = long.CreateSaturating(first);
        if (origin == long.MaxValue)
        {
            BadSpan(0, origin, origin, stream);
        }

        return origin;
    }

    /// <summary>Marks the rows whose code slice is the needle's, with the offsets typed once.</summary>
    /// <typeparam name="T">The physical type of <c>codes_offsets</c>.</typeparam>
    /// <param name="raw">The offsets child's bytes.</param>
    /// <param name="stream">The code stream the offsets bound.</param>
    /// <param name="wanted">The needle's codes.</param>
    /// <param name="rows">The column's validity.</param>
    /// <param name="length">The row count.</param>
    /// <param name="match">The state a matching row takes.</param>
    /// <param name="miss">The state every other valid row takes.</param>
    /// <param name="destination">Receives one state per row.</param>
    /// <remarks>
    /// Not inlined: the private static callers that replaced the decoder's overrides took a loop of each offset type in,
    /// and the method grown so far past the inlining budget called the code slice's <c>SequenceEqual</c> a row, where
    /// the loop alone inlines it. A prefix over 65,536 rows took 6 % longer for it.
    /// </remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Match<T>(
        ReadOnlySpan<byte> raw, ReadOnlySpan<byte> stream, ReadOnlySpan<byte> wanted,
        in ValidityReader rows, int length, byte match, byte miss, Span<byte> destination)
        where T : unmanaged, System.Numerics.IBinaryInteger<T>
    {
        ReadOnlySpan<T> offsets = System.Runtime.InteropServices.MemoryMarshal
            .Cast<byte, T>(raw)[..(length + 1)];
        long origin = Origin(offsets[0], stream.Length);
        long previous = origin;
        int needleLength = wanted.Length;
        bool allValid = rows.IsAllValid;
        for (int row = 0; row < length; row++)
        {
            long next = long.CreateSaturating(offsets[row + 1]);
            if (next < previous || next - origin > stream.Length)
            {
                BadSpan(row, previous, next, stream.Length);
            }

            int start = (int)(previous - origin);
            int size = (int)(next - previous);
            previous = next;

            if (!allValid && !rows.IsValid(row))
            {
                destination[row] = Compute.Trilean.Unknown;
                continue;
            }

            // The length alone rejects a row without touching its bytes, which is most of them.
            destination[row] = size == needleLength && stream.Slice(start, size).SequenceEqual(wanted)
                ? match
                : miss;
        }
    }

    /// <summary>The sum of the per-row uncompressed lengths, which is the decoded heap's size.</summary>
    /// <remarks>
    /// Summed in <see cref="long"/> and capped: the lengths are file-supplied, and a row count of
    /// 8192 with a declared length of <c>u64::MAX</c> each would otherwise overflow into a small
    /// allocation that the decode then overruns.
    /// </remarks>
    private static int TotalDecodedLength(CanonicalNode lengths, PType ptype, int length)
    {
        // Typed once rather than per row, so that adding one number does not go through a switch on
        // the physical type. The overflow cap moves to the end -- a sum of at most 2^31 values each
        // below 2^63 cannot wrap a `long`, so the running total is exact until it is tested.
        (long total, _, int negative) = ViewKernels.SumLengths(
            lengths.Values.Span, ptype, default, length);

        if (negative >= 0)
        {
            CompressedThrow.Format($"{Id} row {negative} declares a negative uncompressed length.");
        }

        if (total > int.MaxValue)
        {
            CompressedThrow.Format($"{Id} uncompressed lengths sum past {int.MaxValue} bytes.");
        }

        return (int)total;
    }
}
