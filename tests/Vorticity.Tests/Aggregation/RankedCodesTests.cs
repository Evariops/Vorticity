using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Vorticity.Aggregating;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Compute;
using Vorticity.Layouts;
using Vorticity.Types;
using Xunit;

namespace Vorticity.Tests.Aggregation;

/// <summary>
/// The extremes of the texts of a dictionary's rows, read by the ranks of its values once enough rows are, against the rows'
/// own: values under two codes, nulls among the values and the rows, values no row names, rows selected, groups that come as
/// the rows do, are let go and merged, and dictionaries published or not.
/// </summary>
public sealed class RankedCodesTests
{
    private static readonly DTypeArena Types = new DTypeArena();

    /// <summary>The rows of a batch: whole words and a rest.</summary>
    private const int Rows = 700;

    private const int Batches = 6;

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    public void TheExtremesOfAGroupAreItsRowsOwn(bool max, bool selected, bool published)
    {
        Random random = new Random(20_261_228);
        BytesExtremeSlot<string> slot = new BytesExtremeSlot<string>(null!, max);
        List<string?> expected = [];
        int number = 0;
        int since = 0;
        for (int chunk = 0; chunk < 8; chunk++)
        {
            // A chunk without a null row is read by its codes alone, and one of many values is not ranked.
            bool nulls = chunk % 2 == 1;
            (RetainingArena arena, int node, string?[] texts) = Chunk(random, chunk == 5 ? 5_000 : 60, nulls, published, said: false);
            for (int batch = 0; batch < Batches; batch++)
            {
                int groups = 20 + (10 * since++);
                while (expected.Count < groups)
                {
                    expected.Add(null);
                }

                RetainingArena lent = new RetainingArena();
                int slice = CanonicalSlice.SliceAcross(arena, lent, node, batch * Rows, Rows);
                int[] of = [.. Enumerable.Range(0, Rows).Select(_ => random.Next(groups))];
                ulong[] kept = selected ? [.. Enumerable.Range(0, (Rows + 63) / 64).Select(_ => (ulong)random.NextInt64())] : [];
                slot.EnsureGroups(groups);
                BatchInput input = new BatchInput(++number, lent, slice, Rows, kept);
                slot.StepRows(input.Window(0, 256), of);
                slot.StepRows(input.Window(256, Rows), of);
                for (int row = 0; row < Rows; row++)
                {
                    if (!selected || ((kept[row >> 6] >> (row & 63)) & 1) != 0)
                    {
                        expected[of[row]] = Better(expected[of[row]], texts[(batch * Rows) + row], max);
                    }
                }

                // In the middle of a chunk: a third of the groups kept, numbered again, and another slot's merged in.
                if (batch == 3)
                {
                    int[] left = [.. Enumerable.Range(0, groups).Where(group => group % 3 == 1)];
                    slot.Keep(left);
                    expected = [.. left.Select(group => expected[group])];
                    since = 0;
                    BytesExtremeSlot<string> other = new BytesExtremeSlot<string>(null!, max);
                    other.EnsureGroups(2);
                    other.Offer(1, Encoding.UTF8.GetBytes(max ? "text 9" : "text 0"));
                    slot.MergeFrom(other, [0, 1], [2, 3]);
                    expected[3] = Better(expected[3], max ? "text 9" : "text 0", max);
                    other.Release();
                }
            }

            Assert.Equal(chunk == 5 ? 0 : 60, slot.RankedValues);
            for (int group = 0; group < expected.Count; group++)
            {
                Assert.Equal(expected[group], slot.Result(group));
            }
        }

        slot.Release();
    }

    /// <summary>
    /// A dictionary's values are ranked once four rows for each, and one for each group, were read under it, whichever the
    /// batches they came in; another dictionary's start over, as do those of a dictionary the arena does not name at the
    /// batch that follows; more groups than their best ranks are held for are read as they were.
    /// </summary>
    [Fact]
    public void ADictionaryIsRankedOnceItsRowsHavePaidForIt()
    {
        Random random = new Random(5);
        RankedCodes ranked = default;
        (RetainingArena named, int node, _) = Chunk(random, 300, nulls: false, published: true);
        Assert.False(Ready(ref ranked, named, node, batch: 1, groups: 10));
        Assert.True(Ready(ref ranked, named, node, batch: 2, groups: 10));
        Assert.True(Ready(ref ranked, named, node, batch: 3, groups: 10));
        Assert.False(Ready(ref ranked, named, node, batch: 4, groups: (1 << 18) + 1));
        Assert.True(Ready(ref ranked, named, node, batch: 5, groups: 1 << 18));
        Assert.Equal(1 << 18, ranked.Bests.Length);
        Assert.Equal(300, ranked.Ranks.Length);

        ranked.Forget();
        Assert.False(Ready(ref ranked, named, node, batch: 6, groups: 10));
        Assert.False(Ready(ref ranked, named, node, batch: 7, groups: 5_000));
        Assert.True(Ready(ref ranked, named, node, batch: 8, groups: 10));

        (RetainingArena another, int other, _) = Chunk(random, 300, nulls: false, published: true);
        Assert.False(Ready(ref ranked, another, other, batch: 9, groups: 10));

        (RetainingArena unnamed, int own, _) = Chunk(random, 300, nulls: false, published: false);
        Assert.False(Ready(ref ranked, unnamed, own, batch: 10, groups: 10));
        Assert.True(Ready(ref ranked, unnamed, own, batch: 10, groups: 10));
        ranked.Forget();
        Assert.False(Ready(ref ranked, unnamed, own, batch: 10, groups: 10));
        Assert.True(Ready(ref ranked, unnamed, own, batch: 10, groups: 10));
        Assert.False(Ready(ref ranked, unnamed, own, batch: 11, groups: 10));
        ranked.Release();
    }

    /// <summary>
    /// The row that holds the least or the greatest text of a dictionary's rows is the first that does, of every row or of
    /// those listed, whatever the dictionary holds besides, as over the same rows decoded.
    /// </summary>
    [Fact]
    public void TheRowOfAnExtremeIsTheOneOfTheRowsDecoded()
    {
        Random random = new Random(17);
        for (int round = 0; round < 40; round++)
        {
            int entries = new[] { 1, 60, 64, 65, 5_000 }[round % 5];
            (RetainingArena arena, int node, string?[] texts) = Chunk(random, entries, nulls: round % 2 == 1, published: true);
            int[] some = [.. Enumerable.Range(0, texts.Length).Where(_ => random.Next(1 << (round % 11)) == 0)];
            foreach (bool listed in new[] { false, true })
            {
                int[] rows = listed ? some : [.. Enumerable.Range(0, texts.Length)];
                foreach (bool wantMin in new[] { true, false })
                {
                    int expected = -1;
                    foreach (int row in rows)
                    {
                        if (texts[row] is { } text && (expected < 0 || (Better(texts[expected], text, max: !wantMin) == text && text != texts[expected])))
                        {
                            expected = row;
                        }
                    }

                    Assert.Equal(expected >= 0, Extremes.TryFind(arena, node, listed ? some : default, listed, wantMin, out int found));
                    Assert.Equal(expected, found);
                }
            }

            // Not one row's text was written out.
            Assert.Equal(-1, arena.RecordRef(node).Materialized);
        }

        // Rows that are all null, and no row at all.
        (RetainingArena none, int nullRows, string?[] nothing) = Chunk(random, 60, nulls: true, published: true);
        int[] missing = [.. Enumerable.Range(0, nothing.Length).Where(row => nothing[row] is null)];
        Assert.False(Extremes.TryFind(none, nullRows, missing, listed: true, wantMin: true, out int bestRow));
        Assert.Equal(-1, bestRow);
        Assert.False(Extremes.TryFind(none, nullRows, default, listed: true, wantMin: true, out _));
    }

    private static bool Ready(ref RankedCodes ranked, CanonicalArena arena, int node, int batch, int groups)
    {
        int entries = EncodedForms.Dictionary(arena, node, out _);
        BytesBlock dictionary = BytesBlock.Canonical(arena, entries, out ReadOnlySpan<ulong> valid);
        return ranked.Ready(new BatchInput(batch, arena, node, Rows, default), entries, dictionary, valid, groups, max: true);
    }

    private static string? Better(string? held, string? text, bool max)
    {
        int order = held is null ? -1 : text is null ? 1 : string.CompareOrdinal(held, text);
        return text is null || (held is not null && (max ? order >= 0 : order <= 0)) ? held : text;
    }

    /// <summary>
    /// The rows of <see cref="Batches"/> batches over a dictionary of <paramref name="entries"/> values: one in five twice there,
    /// the least and the greatest of them named by no row, a value null and rows null when <paramref name="nulls"/>. The rows
    /// that name the null value are null themselves when <paramref name="said"/>, and by the value alone otherwise.
    /// </summary>
    private static (RetainingArena Arena, int Node, string?[] Texts) Chunk(Random random, int entries, bool nulls, bool published, bool said = true)
    {
        RetainingArena arena = new RetainingArena();
        string?[] values = new string?[entries];
        for (int i = 0; i < entries; i++)
        {
            int drawn = random.Next(10_000, 90_000);
            values[i] = i % 5 == 4 ? values[random.Next(i)] : drawn % 2 == 0 ? $"text {drawn}" : $"text {drawn} past what a view holds";
        }

        if (entries > 2)
        {
            values[0] = "a text before every other";
            values[^1] = "z";
        }

        int missing = nulls && entries > 2 ? 1 : -1;
        if (missing >= 0)
        {
            values[missing] = null;
        }

        uint[] codes = [.. Enumerable.Range(0, Rows * Batches).Select(_ => entries > 2 ? (uint)random.Next(1, entries - 1) : 0)];
        string?[] texts = [.. codes.Select(code => nulls && random.Next(9) == 0 ? null : values[code])];
        string?[] marked = said ? texts : [.. texts.Select((text, row) => text ?? (codes[row] == missing ? "" : null))];
        VortexBuffer buffer = arena.Allocate(codes.Length * sizeof(uint), sizeof(uint), out Span<byte> bytes);
        codes.AsSpan().CopyTo(MemoryMarshal.Cast<byte, uint>(bytes));
        int dictionary = Texts(arena, values, missing >= 0);
        int node = arena.AddDictionary(
            Types.Utf8(nulls ? Nullability.Nullable : Nullability.NonNullable), codes.Length, nulls ? Nulls(arena, marked) : Validity.NonNullable, buffer, dictionary);
        if (published)
        {
            arena.Seal();
        }

        return (arena, node, texts);
    }

    private static Validity Nulls(CanonicalArena arena, string?[] texts)
    {
        VortexBuffer bits = arena.Allocate((texts.Length + 7) / 8, 8, out Span<byte> bytes);
        bytes.Clear();
        for (int row = 0; row < texts.Length; row++)
        {
            bytes[row >> 3] |= (byte)(texts[row] is null ? 0 : 1 << (row & 7));
        }

        return Validity.Bitmap(arena.AddBool(Types.Bool(Nullability.NonNullable), texts.Length, Validity.NonNullable, bits, 0));
    }

    private static int Texts(CanonicalArena arena, string?[] texts, bool nulls)
    {
        byte[][] encoded = [.. texts.Select(text => Encoding.UTF8.GetBytes(text ?? ""))];
        VortexBuffer heap = arena.Allocate(Math.Max(1, encoded.Sum(value => value.Length)), 1, out Span<byte> heapBytes);
        VortexBuffer views = arena.Allocate(texts.Length * 16, 16, out Span<byte> viewBytes);
        viewBytes.Clear();
        int used = 0;
        for (int i = 0; i < encoded.Length; i++)
        {
            byte[] value = encoded[i];
            Span<byte> view = viewBytes.Slice(i * 16, 16);
            MemoryMarshal.Write(view, value.Length);
            if (value.Length <= 12)
            {
                value.CopyTo(view[4..]);
                continue;
            }

            value.CopyTo(heapBytes[used..]);
            value.AsSpan(0, 4).CopyTo(view.Slice(4, 4));
            MemoryMarshal.Write(view[12..], used);
            used += value.Length;
        }

        return arena.AddVarBinView(
            Types.Utf8(nulls ? Nullability.Nullable : Nullability.NonNullable), texts.Length, nulls ? Nulls(arena, texts) : Validity.NonNullable, views, [heap]);
    }
}
