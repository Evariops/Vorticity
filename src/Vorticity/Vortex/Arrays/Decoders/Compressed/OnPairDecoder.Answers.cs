using System;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Vorticity.Arrays.Decoders.Canonical;
using Vorticity.Arrays.Metadata;
using Vorticity.Buffers;
using Vorticity.Compute;
using Vorticity.Expressions;
using Vorticity.Types;

namespace Vorticity.Arrays.Decoders.Compressed;

/// <summary>The predicates the encoding answers on its rows' lengths and codes, no row decoded.</summary>
internal sealed partial class OnPairDecoder
{
    /// <inheritdoc/>
    public override bool EvaluatesWithoutFullDecode => true;

    /// <summary>
    /// Answers an equality, its negation or a prefix; anything else declines.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The rows' lengths, a child of their own, tell rows apart before a code is read: a row equal to the literal has its
    /// length, and one that starts with a prefix is no shorter. The rows left are compared a token at a time and left at the
    /// first that differs, so that nothing rests on how a writer splits a value into tokens. An equality starts at the rows'
    /// ends, since the names, paths and numbers of a column open alike more often than they end alike.
    /// </para>
    /// <para>
    /// A pattern anywhere is not answered: matched on the codes by an automaton of its bytes, as FSST's rows are, it took
    /// 26 to 30 ns a row where decoding the rows and searching their bytes takes 26 to 34.
    /// </para>
    /// </remarks>
    /// <inheritdoc/>
    public override bool TryEvaluate(
        ArrayDecodeContext context, in ArrayNode node, DType dtype, int length, EncodedPredicate predicate, ref PredicateBits bits)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Answer(context, in node, dtype, length, start: 0, count: length, predicate, ref bits);
    }

    /// <summary>As <see cref="TryEvaluate"/>, over a range of the rows, from the children a decode of the same rows reads.</summary>
    /// <inheritdoc/>
    public override bool TryEvaluateRange(
        ArrayDecodeContext context, in ArrayNode node, DType dtype, int length, int start, int count,
        EncodedPredicate predicate, ref PredicateBits bits)
    {
        ArgumentNullException.ThrowIfNull(context);
        return start >= 0 && count >= 0 && start <= length - count
            && Answer(context, in node, dtype, length, start, count, predicate, ref bits);
    }

    private static bool Answer(
        ArrayDecodeContext context, scoped in ArrayNode node, DType dtype, int length, int start, int count,
        EncodedPredicate predicate, scoped ref PredicateBits bits)
    {
        bool whole = predicate.Kind == EncodedPredicateKind.Compare && predicate.Op is ComparisonOp.Equal or ComparisonOp.NotEqual;
        if ((!whole && predicate.Kind != EncodedPredicateKind.Prefix)
            || predicate.Literal.Kind != FilterLiteralKind.Bytes
            || dtype.Kind is not (DTypeKind.Utf8 or DTypeKind.Binary)
            || node.BufferCount != 1 || node.ChildCount is not (4 or 5))
        {
            return false;
        }

        OnPairMetadata metadata = OnPairMetadata.Read(node.Metadata);
        int tokenCount = CheckedTokenCount(metadata.DictionarySize);
        ReadOnlySpan<byte> literal = predicate.Literal.BytesValue;
        bool ranged = start != 0 || count != length;
        PType lengthsPType = metadata.UncompressedLengthsPType;
        CanonicalNode lengths = ranged
            ? DecodePartRange(context, in node, 3, Id + " uncompressed_lengths", lengthsPType, length, start, count)
            : DecodePart(context, in node, 3, Id + " uncompressed_lengths", lengthsPType, length);
        bool any = Candidates(lengths.Values.Span, lengthsPType, literal.Length, whole, bits.Truth, count);
        Validity validity = ranged
            ? context.DecodeValidityRange(in node, 4, dtype.Nullability, length, start, count)
            : context.DecodeValidity(in node, 4, dtype.Nullability, length);
        bits.Wrote(unknown: false);
        bits.ApplyValidity(ValidityMask.From(context.Canonical, validity));

        // An empty literal is answered by the lengths, and so is one no row is long enough for.
        if (any && literal.Length > 0)
        {
            int offsetCount = ArrayDecodeContext.CheckedLength((ulong)length + 1, Id + " codes_offsets");
            int codesLength = ArrayDecodeContext.CheckedLength(metadata.CodesLength, Id + " codes_len");
            CanonicalNode offsets = ranged
                ? DecodePartRange(
                    context, in node, 2, Id + " codes_offsets", metadata.CodesOffsetsPType, offsetCount, start, count + 1)
                : DecodePart(context, in node, 2, Id + " codes_offsets", metadata.CodesOffsetsPType, offsetCount);
            (int first, int last) = CodeWindow(offsets, metadata.CodesOffsetsPType, count, codesLength);
            CanonicalNode codes = ranged
                ? DecodePartRange(context, in node, 1, Id + " codes", metadata.CodesPType, codesLength, first, last - first)
                : DecodePart(context, in node, 1, Id + " codes", metadata.CodesPType, codesLength);
            CanonicalNode dictOffsets = DecodePart(
                context, in node, 0, Id + " dict_offsets", metadata.DictionaryOffsetsPType, tokenCount + 1, shared: ranged);
            ReadOnlySpan<long> tokens = TokenTable(
                context, in node, dtype, metadata, dictOffsets, tokenCount, out _, out Block<long> built);

            Block<int> widened = default;
            Block<ushort> narrowed = default;
            Block<byte> padded = default;
            try
            {
                Rows rows = new Rows(
                    Bounds(offsets.Values.Span, metadata.CodesOffsetsPType, count + 1, ref widened), ranged ? first : 0,
                    Codes(codes.Values.Span, metadata.CodesPType, ref narrowed), tokens, node.GetBuffer(0).Span);

                // The literal with a token's bytes past its end, so that sixteen are read from any of its own.
                padded = Buffers.Blocks.Rent<byte>(literal.Length + MaxTokenSize);
                Span<byte> needle = padded.AsSpan(0, literal.Length + MaxTokenSize);
                literal.CopyTo(needle);
                needle[literal.Length..].Clear();
                if (Selected(bits.Truth) >= tokenCount)
                {
                    Edges(in rows, needle, literal.Length, whole, bits.Truth);
                }

                if (whole)
                {
                    Equal(in rows, needle, literal.Length, bits.Truth);
                }
                else
                {
                    Opening(in rows, needle, literal.Length, bits.Truth);
                }
            }
            finally
            {
                Buffers.Blocks.Return(padded);
                Buffers.Blocks.Return(narrowed);
                Buffers.Blocks.Return(widened);
                Buffers.Blocks.Return(built);
            }
        }

        if (whole && predicate.Op == ComparisonOp.NotEqual)
        {
            bits.Invert();
        }

        return true;
    }

    /// <summary>What the rows are compared through: where each one's codes lie, the codes, and the tokens they name.</summary>
    private readonly ref struct Rows(
        ReadOnlySpan<int> bounds, int origin, ReadOnlySpan<ushort> codes, ReadOnlySpan<long> tokens, ReadOnlySpan<byte> dictionary)
    {
        /// <summary>Where the codes of each row start, and of the last one end.</summary>
        internal readonly ReadOnlySpan<int> Bounds = bounds;

        /// <summary>The bound of the first of <see cref="Codes"/>.</summary>
        internal readonly int Origin = origin;

        internal readonly ReadOnlySpan<ushort> Codes = codes;

        /// <summary>The start and size of each token (<see cref="BuildTokenTable"/>).</summary>
        internal readonly ReadOnlySpan<long> Tokens = tokens;

        internal readonly ReadOnlySpan<byte> Dictionary = dictionary;

        /// <summary>The codes of a row of a byte or more, whose bounds the file says: one at least.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal ReadOnlySpan<ushort> Of(int row)
        {
            long from = (long)Bounds[row] - Origin;
            long to = (long)Bounds[row + 1] - Origin;
            if (from < 0 || to <= from || to > Codes.Length)
            {
                BadRow(row, from, to, Codes.Length);
            }

            return Codes[(int)from..(int)to];
        }

        /// <summary>The token a code names, which the file says too.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal long Token(int code)
        {
            if ((uint)code >= (uint)Tokens.Length)
            {
                BadCode(code, Tokens.Length);
            }

            return Tokens[code];
        }
    }

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void BadRow(int row, long from, long to, int stream) =>
        CompressedThrow.Format($"{Id} row {row} spans codes [{from}, {to}) of a {stream}-code stream for the bytes it declares.");

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void BadCode(int code, int tokens) =>
        CompressedThrow.Format($"{Id} code {code} names a token the {tokens}-entry dictionary does not hold.");

    /// <summary>The rows <paramref name="kept"/> selects.</summary>
    private static int Selected(ReadOnlySpan<ulong> kept)
    {
        int count = 0;
        foreach (ulong word in kept)
        {
            count += BitOperations.PopCount(word);
        }

        return count;
    }

    /// <summary>
    /// Clears, among the rows of <paramref name="kept"/>, those whose first token is not what the literal starts with, or
    /// whose last token is not what it ends with when <paramref name="last"/>: a read of each token's answer, worked out once,
    /// with no branch on what it is, which one row in a few takes the other way.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Edges(in Rows rows, ReadOnlySpan<byte> needle, int wanted, bool last, Span<ulong> kept)
    {
        ReadOnlySpan<long> tokens = rows.Tokens;
        Block<byte> rented = Buffers.Blocks.Rent<byte>(tokens.Length);
        try
        {
            Span<byte> agrees = rented.AsSpan(0, tokens.Length);
            for (int t = 0; t < agrees.Length; t++)
            {
                long token = tokens[t];
                int size = (int)(token >> 32);
                bool agreed = last
                    ? size <= wanted && Agrees(rows.Dictionary, token, needle, wanted - size, size)
                    : Agrees(rows.Dictionary, token, needle, 0, Math.Min(size, wanted));
                agrees[t] = agreed ? (byte)1 : (byte)0;
            }

            for (int w = 0; w < kept.Length; w++)
            {
                ulong word = 0;
                for (ulong left = kept[w]; left != 0; left &= left - 1)
                {
                    int bit = BitOperations.TrailingZeroCount(left);
                    ReadOnlySpan<ushort> codes = rows.Of((w << 6) + bit);
                    int code = codes[last ? codes.Length - 1 : 0];
                    if ((uint)code >= (uint)agrees.Length)
                    {
                        BadCode(code, agrees.Length);
                    }

                    word |= (ulong)agrees[code] << bit;
                }

                kept[w] = word;
            }
        }
        finally
        {
            Buffers.Blocks.Return(rented);
        }
    }

    /// <summary>
    /// Clears, among the rows of <paramref name="kept"/>, those that do not start with the first <paramref name="wanted"/>
    /// bytes of <paramref name="needle"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Opening(in Rows rows, ReadOnlySpan<byte> needle, int wanted, Span<ulong> kept)
    {
        for (int w = 0; w < kept.Length; w++)
        {
            ulong word = kept[w];
            for (ulong left = word; left != 0; left &= left - 1)
            {
                int bit = BitOperations.TrailingZeroCount(left);
                ReadOnlySpan<ushort> codes = rows.Of((w << 6) + bit);
                int at = 0;
                for (int next = 0; at < wanted && next < codes.Length; next++)
                {
                    long token = rows.Token(codes[next]);
                    int size = (int)(token >> 32);
                    if (!Agrees(rows.Dictionary, token, needle, at, Math.Min(size, wanted - at)))
                    {
                        break;
                    }

                    at += size;
                }

                word &= at >= wanted ? ulong.MaxValue : ~(1UL << bit);
            }

            kept[w] = word;
        }
    }

    /// <summary>
    /// Clears, among the rows of <paramref name="kept"/>, those that are not the first <paramref name="wanted"/> bytes of
    /// <paramref name="needle"/>, their tokens compared from the last.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Equal(in Rows rows, ReadOnlySpan<byte> needle, int wanted, Span<ulong> kept)
    {
        for (int w = 0; w < kept.Length; w++)
        {
            ulong word = kept[w];
            for (ulong left = word; left != 0; left &= left - 1)
            {
                int bit = BitOperations.TrailingZeroCount(left);
                ReadOnlySpan<ushort> codes = rows.Of((w << 6) + bit);
                int at = wanted;
                int next = codes.Length;
                while (at > 0 && next > 0)
                {
                    long token = rows.Token(codes[next - 1]);
                    int size = (int)(token >> 32);
                    if (size > at || !Agrees(rows.Dictionary, token, needle, at - size, size))
                    {
                        break;
                    }

                    at -= size;
                    next--;
                }

                word &= at == 0 && next == 0 ? ulong.MaxValue : ~(1UL << bit);
            }

            kept[w] = word;
        }
    }

    /// <summary>
    /// Whether the first <paramref name="size"/> bytes of a token, sixteen at most, are those of <paramref name="needle"/>
    /// from <paramref name="at"/>, which has sixteen there: one comparison of sixteen, the others masked, where the token has
    /// as many behind it.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Agrees(ReadOnlySpan<byte> dictionary, long token, ReadOnlySpan<byte> needle, int at, int size)
    {
        int start = (int)(token & (NearEnd - 1));
        if (Vector128.IsHardwareAccelerated && (token & NearEnd) == 0)
        {
            uint equal = Vector128.Equals(
                Vector128.Create(dictionary.Slice(start, MaxTokenSize)), Vector128.Create(needle.Slice(at, MaxTokenSize)))
                .ExtractMostSignificantBits();
            return (~equal & ((1U << size) - 1)) == 0;
        }

        return dictionary.Slice(start, size).SequenceEqual(needle.Slice(at, size));
    }

    /// <summary>
    /// A bit a row, in <paramref name="into"/>, whose length is at least <paramref name="wanted"/>, or, when
    /// <paramref name="exact"/>, is it; whether some row's is.
    /// </summary>
    private static bool Candidates(ReadOnlySpan<byte> lengths, PType ptype, int wanted, bool exact, Span<ulong> into, int rows) => ptype switch
    {
        PType.U8 => Candidates<byte>(lengths, wanted, exact, into, rows),
        PType.U16 => Candidates<ushort>(lengths, wanted, exact, into, rows),
        PType.U32 => Candidates<uint>(lengths, wanted, exact, into, rows),
        PType.U64 => Candidates<ulong>(lengths, wanted, exact, into, rows),
        PType.I8 => Candidates<sbyte>(lengths, wanted, exact, into, rows),
        PType.I16 => Candidates<short>(lengths, wanted, exact, into, rows),
        PType.I32 => Candidates<int>(lengths, wanted, exact, into, rows),
        _ => Candidates<long>(lengths, wanted, exact, into, rows),
    };

    private static bool Candidates<T>(ReadOnlySpan<byte> bytes, int wanted, bool exact, Span<ulong> into, int rows)
        where T : unmanaged, IBinaryInteger<T>, IMinMaxValue<T>
    {
        into = into[..PredicateBits.WordsOf(rows)];
        if (int.CreateSaturating(T.MaxValue) < wanted)
        {
            // No length of this type is as long.
            into.Clear();
            return false;
        }

        ReadOnlySpan<T> lengths = MemoryMarshal.Cast<byte, T>(bytes)[..rows];
        T least = T.CreateTruncating(wanted);
        ulong any = 0;
        Span<T> tail = stackalloc T[64];
        for (int w = 0; w < into.Length; w++)
        {
            scoped ReadOnlySpan<T> of = lengths[(w << 6)..];
            if (of.Length < 64)
            {
                tail.Clear();
                of.CopyTo(tail);
                of = tail;
            }

            ulong word = ComparisonKernels.Bounded(of, least, atMost: false);
            word &= exact ? ComparisonKernels.Bounded(of, least, atMost: true) : ulong.MaxValue;
            int past = ((w + 1) << 6) - rows;
            word &= past > 0 ? ulong.MaxValue >> past : ulong.MaxValue;
            into[w] = word;
            any |= word;
        }

        return any != 0;
    }

    /// <summary>
    /// The bounds of the rows' codes as 32-bit integers: the child's own when it holds such, otherwise widened or narrowed
    /// into <paramref name="made"/>, one no 32-bit integer holds saturated, past any stream. Each row's are checked as it is read.
    /// </summary>
    private static ReadOnlySpan<int> Bounds(ReadOnlySpan<byte> offsets, PType ptype, int count, ref Block<int> made)
    {
        if (ptype is PType.U32 or PType.I32)
        {
            // An unsigned one past a signed one's reach reads as negative, which no row's may be.
            return MemoryMarshal.Cast<byte, int>(offsets)[..count];
        }

        made = Buffers.Blocks.Rent<int>(count);
        Span<int> into = made.AsSpan(0, count);
        switch (ptype)
        {
            case PType.U8: Convert<byte, int>(offsets, into); break;
            case PType.U16: Convert<ushort, int>(offsets, into); break;
            case PType.U64: Convert<ulong, int>(offsets, into); break;
            case PType.I8: Convert<sbyte, int>(offsets, into); break;
            case PType.I16: Convert<short, int>(offsets, into); break;
            default: Convert<long, int>(offsets, into); break;
        }

        return into;
    }

    /// <summary>
    /// The codes as 16-bit integers: the child's own when it holds such, otherwise converted into <paramref name="made"/>, a
    /// code past them refused, as no dictionary holds a token for one.
    /// </summary>
    private static ReadOnlySpan<ushort> Codes(ReadOnlySpan<byte> codes, PType ptype, ref Block<ushort> made)
    {
        if (ptype == PType.U16)
        {
            return MemoryMarshal.Cast<byte, ushort>(codes);
        }

        int count = codes.Length / ptype.ByteWidth();
        made = Buffers.Blocks.Rent<ushort>(count);
        Span<ushort> into = made.AsSpan(0, count);
        switch (ptype)
        {
            case PType.U8: Convert<byte, ushort>(codes, into); break;
            case PType.U32: ConvertCodes<uint>(codes, into); break;
            case PType.U64: ConvertCodes<ulong>(codes, into); break;
            case PType.I8: ConvertCodes<sbyte>(codes, into); break;
            case PType.I16: ConvertCodes<short>(codes, into); break;
            case PType.I32: ConvertCodes<int>(codes, into); break;
            default: ConvertCodes<long>(codes, into); break;
        }

        return into;
    }

    private static void Convert<TFrom, TInto>(ReadOnlySpan<byte> bytes, Span<TInto> into)
        where TFrom : unmanaged, IBinaryInteger<TFrom>
        where TInto : unmanaged, IBinaryInteger<TInto>
    {
        ReadOnlySpan<TFrom> from = MemoryMarshal.Cast<byte, TFrom>(bytes)[..into.Length];
        for (int i = 0; i < from.Length; i++)
        {
            into[i] = TInto.CreateSaturating(from[i]);
        }
    }

    private static void ConvertCodes<T>(ReadOnlySpan<byte> bytes, Span<ushort> into)
        where T : unmanaged, IBinaryInteger<T>
    {
        ReadOnlySpan<T> from = MemoryMarshal.Cast<byte, T>(bytes)[..into.Length];
        for (int i = 0; i < from.Length; i++)
        {
            long code = long.CreateSaturating(from[i]);
            if (code is < 0 or > ushort.MaxValue)
            {
                CompressedThrow.Format($"{Id} code {code} names no token: a dictionary holds {MaxTokenCount} at most.");
            }

            into[i] = (ushort)code;
        }
    }
}
