// vortex.onpair's answers on lengths and codes, against the same questions asked of the rows' bytes: an equality, its
// negation and a prefix over random rows of a dictionary whose tokens nest and overlap, cut from rows at every length, with
// their first byte and their last changed. The rows are split into tokens at random, not as one writer would, since the
// format does not say how: two equal rows need not have equal codes.
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Vorticity.Arrays;
using Vorticity.Compute;
using Vorticity.Expressions;
using Vorticity.Types;
using Xunit;

namespace Vorticity.Tests.Arrays.Decoders.Compressed;

public sealed class OnPairPredicateTests
{
    /// <summary>
    /// Tokens of one byte to sixteen that open and end alike, the last of them within sixteen bytes of the dictionary's end,
    /// where no sixteen can be read.
    /// </summary>
    private static readonly string[] Tokens =
        ["a", "b", "c", "ab", "abc", "abcabc", "bca", "cab", "abcabcabcabcabca", "abcabcabcabcabcb", "bcabcabcabcabcab", "d", "da", "ad", "abd", "dd"];

    /// <summary>Rows on either side of a word of the answer's, with nulls and without.</summary>
    public static TheoryData<int, bool> Rows => new()
    {
        { 1, false }, { 1, true }, { 63, false }, { 64, true }, { 65, true }, { 130, false }, { 700, true }, { 700, false },
    };

    [Theory]
    [MemberData(nameof(Rows))]
    public void EveryRowAnswersAsItsBytesDo(int rows, bool nulls)
    {
        Random random = new Random(rows + (nulls ? 1 : 0));
        Column column = Column.Random(random, rows, nulls);
        using DecodeHarness harness = column.Load(PType.U32, PType.U16, PType.U32);
        List<string> literals = ["", "a", "abc", "e", new string('a', 300)];
        for (int n = 0; n < 12; n++)
        {
            string source = column.Values[random.Next(rows)] ?? "abcab";
            literals.Add(source);
            literals.Add(source + "a");
            for (int cut = 1; cut < source.Length; cut += 1 + random.Next(4))
            {
                literals.Add(source[..cut]);
                literals.Add(source[..(cut - 1)] + (source[cut - 1] == 'd' ? 'a' : 'd'));
                literals.Add((source[0] == 'd' ? 'a' : 'd') + source[1..cut]);
            }
        }

        int selected = 0;
        foreach (string literal in literals)
        {
            foreach ((int start, int count) in new[] { (0, rows), (rows / 3, rows - (rows / 3)), (rows / 2, 1), (rows - 1, 1) })
            {
                selected += Check(harness, column, EncodedPredicate.Compare(ComparisonOp.Equal, FilterLiteral.From(literal)), v => v == literal, start, count);
                Check(harness, column, EncodedPredicate.Compare(ComparisonOp.NotEqual, FilterLiteral.From(literal)), v => v != literal, start, count);
                selected += Check(
                    harness, column, EncodedPredicate.Prefix(FilterLiteral.From(literal)), v => v.StartsWith(literal, StringComparison.Ordinal), start, count);
            }
        }

        Assert.True(selected > 0 || column.Values.All(static v => v is null));
    }

    /// <summary>The lengths, the codes and their offsets may each be of any integer type that holds them.</summary>
    [Fact]
    public void TheChildrenMayBeOfAnyIntegerType()
    {
        Column small = Column.Random(new Random(3), 30, nulls: true, most: 3);
        Column large = Column.Random(new Random(4), 500, nulls: true);
        foreach (PType ptype in new[] { PType.U8, PType.U16, PType.U32, PType.U64, PType.I8, PType.I16, PType.I32, PType.I64 })
        {
            Column column = ptype.ByteWidth() == 1 ? small : large;
            foreach ((PType lengths, PType codes, PType offsets) in new[]
                     {
                         (ptype, PType.U16, PType.U32), (PType.U32, ptype, PType.U32), (PType.U32, PType.U16, ptype), (ptype, ptype, ptype),
                     })
            {
                using DecodeHarness harness = column.Load(lengths, codes, offsets);
                foreach (string literal in new[] { "", "a", "abc", column.Values.First(static v => v is { Length: > 2 })!, new string('a', 200) })
                {
                    int rows = column.Values.Length;
                    foreach ((int start, int count) in new[] { (0, rows), (7, rows - 9) })
                    {
                        Check(harness, column, EncodedPredicate.Compare(ComparisonOp.Equal, FilterLiteral.From(literal)), v => v == literal, start, count);
                        Check(
                            harness, column, EncodedPredicate.Prefix(FilterLiteral.From(literal)),
                            v => v.StartsWith(literal, StringComparison.Ordinal), start, count);
                    }
                }
            }
        }
    }

    /// <summary>What the codes do not tell cheaply is left to the rows' bytes: an order, a pattern anywhere, a literal that is no text.</summary>
    [Fact]
    public void AnythingElseDeclines()
    {
        Column column = Column.Random(new Random(5), 20, nulls: false);
        using DecodeHarness harness = column.Load(PType.U32, PType.U16, PType.U32);
        FilterLiteral text = FilterLiteral.From("abc");
        foreach (EncodedPredicate predicate in new[]
                 {
                     EncodedPredicate.Compare(ComparisonOp.Less, text), EncodedPredicate.Compare(ComparisonOp.GreaterOrEqual, text),
                     EncodedPredicate.Contains(text), EncodedPredicate.In([text, FilterLiteral.From("a")]),
                     EncodedPredicate.Between(text, true, text, true), EncodedPredicate.Compare(ComparisonOp.Equal, FilterLiteral.From(3L)),
                 })
        {
            Assert.False(TryAnswer(harness, 20, predicate, 0, 20, out _, out _));
        }
    }

    /// <summary>A row whose bounds or code the file gets wrong is refused when a predicate reads it, and not when its length answers.</summary>
    [Theory]
    [InlineData(3u, 2u, 0)]
    [InlineData(2u, 2u, 0)]
    [InlineData(3u, 101u, 0)]
    [InlineData(uint.MaxValue - 1, uint.MaxValue, 0)]
    [InlineData(2u, 3u, 2)]
    [InlineData(2u, 3u, 65_535)]
    public void ARowOutsideItsCodesOrItsTokensIsRefused(uint start, uint end, int code)
    {
        uint[] offsets = [.. Enumerable.Range(0, 101).Select(static i => (uint)i)];
        ushort[] codes = new ushort[100];
        uint[] lengths = [.. Enumerable.Repeat(1u, 100)];
        (offsets[2], offsets[3], codes[2]) = (start, end, (ushort)code);
        for (int few = 0; few < 2; few++)
        {
            // As many rows of the literal's length as tokens, which go through an answer a token first, then the one row alone.
            lengths.AsSpan().Fill(few == 0 ? 1u : 0u);
            lengths[2] = 1;
            using DecodeHarness harness = DecodeHarness.Load(
                Root(2, 100, PType.U32, PType.U16, PType.U32, nulls: false),
                Encoding.UTF8.GetBytes("ab"), TestBuffers.UInt32(0, 1, 2), TestBuffers.UInt16(codes), TestBuffers.UInt32(offsets),
                TestBuffers.UInt32(lengths));
            foreach (EncodedPredicate predicate in new[]
                     {
                         EncodedPredicate.Compare(ComparisonOp.Equal, FilterLiteral.From("a")),
                         EncodedPredicate.Compare(ComparisonOp.NotEqual, FilterLiteral.From("b")), EncodedPredicate.Prefix(FilterLiteral.From("a")),
                     })
            {
                Assert.Throws<VortexFormatException>(() => TryAnswer(harness, 100, predicate, 0, 100, out _, out _));
            }

            Assert.True(TryAnswer(harness, 100, EncodedPredicate.Prefix(FilterLiteral.From("aa")), 0, 100, out ulong[] truth, out _));
            Assert.All(truth, static word => Assert.Equal(0UL, word));
        }
    }

    /// <summary>A dictionary a decode refuses is refused by a predicate that reads its tokens.</summary>
    [Fact]
    public void AMalformedDictionaryIsRefused()
    {
        foreach (uint[] offsets in new uint[][] { [1, 2, 3], [0, 0, 2], [0, 2, 1], [0, 1, 9] })
        {
            using DecodeHarness harness = DecodeHarness.Load(
                Root(2, 1, PType.U32, PType.U16, PType.U32, nulls: false),
                Encoding.UTF8.GetBytes("abc"), TestBuffers.UInt32(offsets), TestBuffers.UInt16(0), TestBuffers.UInt32(0, 1), TestBuffers.UInt32(1));
            Assert.Throws<VortexFormatException>(
                () => TryAnswer(harness, 1, EncodedPredicate.Compare(ComparisonOp.Equal, FilterLiteral.From("a")), 0, 1, out _, out _));
        }
    }

    /// <summary>Asserts a predicate's answer over a range of the rows, and gives back how many it selected.</summary>
    private static int Check(
        DecodeHarness harness, Column column, EncodedPredicate predicate, Func<string, bool> expected, int start, int count)
    {
        Assert.True(TryAnswer(harness, column.Values.Length, predicate, start, count, out ulong[] truth, out ulong[]? known));
        int selected = 0;
        for (int row = 0; row < count; row++)
        {
            string? value = column.Values[start + row];
            bool chosen = (truth[row >> 6] >> (row & 63) & 1) != 0;
            Assert.True((value is not null && expected(value)) == chosen, $"{predicate.Kind} [{start}, +{count}) row {row}: '{value}'");
            Assert.Equal(value is not null, known is null || (known[row >> 6] >> (row & 63) & 1) != 0);
            selected += chosen ? 1 : 0;
        }

        if ((count & 63) != 0)
        {
            Assert.Equal(0UL, truth[^1] >> (count & 63));
        }

        return selected;
    }

    private static bool TryAnswer(
        DecodeHarness harness, int length, EncodedPredicate predicate, int start, int count, out ulong[] truth, out ulong[]? known)
    {
        ArrayNode root = harness.Scan.Nodes.Root;
        ArrayDecoder decoder = ArrayDecoderTable.Require(harness.Scan, root.Encoding, root.EncodingSpecIndex);
        Assert.True(decoder.EvaluatesWithoutFullDecode);
        truth = new ulong[PredicateBits.WordsOf(count)];
        ulong[] told = new ulong[truth.Length];

        // The words come as the last answer left them.
        truth.AsSpan().Fill(0x5555_5555_5555_5555);
        told.AsSpan().Fill(0x3333_3333_3333_3333);
        PredicateBits bits = new PredicateBits(truth, told, count);
        DType dtype = harness.Types.Utf8(root.ChildCount == 5 ? Nullability.Nullable : Nullability.NonNullable);
        bool answered = start == 0 && count == length
            ? decoder.TryEvaluate(harness.Scan.Decode, in root, dtype, length, predicate, ref bits)
            : decoder.TryEvaluateRange(harness.Scan.Decode, in root, dtype, length, start, count, predicate, ref bits);
        known = bits.Unknown ? told : null;
        return answered;
    }

    private static TestNode Root(int tokens, int codes, PType lengthsType, PType codesType, PType offsetsType, bool nulls)
    {
        TestNode root = new TestNode("vortex.onpair")
            .WithMetadata(TestMetadata.OnPair((uint)tokens, (ulong)codes, lengthsType, codesType, offsetsType))
            .WithBuffer(0)
            .WithChild(new TestNode("vortex.primitive").WithBuffer(1))
            .WithChild(new TestNode("vortex.primitive").WithBuffer(2))
            .WithChild(new TestNode("vortex.primitive").WithBuffer(3))
            .WithChild(new TestNode("vortex.primitive").WithBuffer(4));
        return nulls ? root.WithChild(new TestNode("vortex.bool").WithBuffer(5)) : root;
    }

    /// <summary>Rows and the codes they are made of.</summary>
    private sealed record Column(string?[] Values, int[] Codes, int[] Offsets)
    {
        internal static Column Random(Random random, int rows, bool nulls, int most = 8)
        {
            string?[] values = new string?[rows];
            List<int> codes = [];
            int[] offsets = new int[rows + 1];
            for (int row = 0; row < rows; row++)
            {
                StringBuilder text = new();
                bool one = nulls && random.Next(6) == 0;
                for (int c = one ? 0 : random.Next(most); c > 0; c--)
                {
                    int token = random.Next(Tokens.Length);
                    text.Append(Tokens[token]);
                    codes.Add(token);
                }

                values[row] = one ? null : text.ToString();
                offsets[row + 1] = codes.Count;
            }

            return new Column(values, [.. codes], offsets);
        }

        internal DecodeHarness Load(PType lengths, PType codes, PType offsets)
        {
            uint[] starts = new uint[Tokens.Length + 1];
            for (int t = 0; t < Tokens.Length; t++)
            {
                starts[t + 1] = starts[t] + (uint)Tokens[t].Length;
            }

            bool nulls = Values.Contains(null);
            List<byte[]> buffers =
            [
                Encoding.UTF8.GetBytes(string.Concat(Tokens)), TestBuffers.UInt32(starts), Integers(codes, Codes), Integers(offsets, Offsets),
                Integers(lengths, [.. Values.Select(static v => v?.Length ?? 0)]),
            ];
            if (nulls)
            {
                buffers.Add(TestBuffers.Bitmap([.. Values.Select(static v => v is not null)]));
            }

            return DecodeHarness.Load(Root(Tokens.Length, Codes.Length, lengths, codes, offsets, nulls), [.. buffers]);
        }

        private static byte[] Integers(PType ptype, int[] values)
        {
            int width = ptype.ByteWidth();
            byte[] bytes = new byte[values.Length * width];
            Span<byte> word = stackalloc byte[8];
            for (int i = 0; i < values.Length; i++)
            {
                BinaryPrimitives.WriteInt64LittleEndian(word, values[i]);
                Assert.True(width > 1 || values[i] <= 127);
                word[..width].CopyTo(bytes.AsSpan(i * width));
            }

            return bytes;
        }
    }
}
