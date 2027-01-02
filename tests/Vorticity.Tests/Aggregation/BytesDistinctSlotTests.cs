using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Vorticity.Aggregating;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Paging;
using Vorticity.Types;
using Xunit;

namespace Vorticity.Tests.Aggregation;

/// <summary>
/// The distinct texts of each group against sets of strings, a slot at a time: rows in full form and behind a dictionary, by
/// rows and by ranges, under a selection, with nulls among the rows and the dictionary's values, through merges, keeps and a
/// spill.
/// </summary>
public sealed class BytesDistinctSlotTests
{
    private static readonly DTypeArena Types = new DTypeArena();

    private const int Rows = 3_000;

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void RowsAndRangesCountEachTextOnceAGroup(bool coded, bool selected)
    {
        Random random = new Random(11);
        BytesDistinctSlot slot = new BytesDistinctSlot();
        BytesDistinctSlot one = new BytesDistinctSlot();
        one.Ungrouped();
        one.EnsureGroups(1);
        BytesDistinctSlot rows = new BytesDistinctSlot();
        rows.Ungrouped();
        rows.EnsureGroups(1);
        Dictionary<int, HashSet<string>> expected = [];
        HashSet<string> all = [];
        for (int batch = 1; batch <= 4; batch++)
        {
            CanonicalArena arena = new CanonicalArena();
            (int node, string?[] texts) = coded ? Coded(arena, random) : Plain(arena, random);
            int[] groups = [.. Enumerable.Range(0, Rows).Select(_ => random.Next(40))];
            ulong[] kept = selected ? [.. Enumerable.Range(0, (Rows + 63) / 64).Select(_ => (ulong)random.NextInt64())] : [];
            BatchInput input = new BatchInput(batch, arena, node, Rows, kept);
            slot.EnsureGroups(41);
            slot.StepRows(input, groups);
            slot.StepRange(input, 100, 130, 40);
            slot.StepRange(input, 200, 2_900, 40);
            one.StepRange(input, 0, Rows, 0);
            rows.StepRows(input, new int[Rows]);
            for (int row = 0; row < Rows; row++)
            {
                if (texts[row] is not { } text || (selected && ((kept[row >> 6] >> (row & 63)) & 1) == 0))
                {
                    continue;
                }

                Of(expected, groups[row]).Add(text);
                all.Add(text);
                if (row is (>= 100 and < 130) or (>= 200 and < 2_900))
                {
                    Of(expected, 40).Add(text);
                }
            }
        }

        for (int group = 0; group <= 40; group++)
        {
            Assert.Equal(Of(expected, group).Count, slot.Result(group));
        }

        Assert.Equal(all.Count, rows.Result(0));
        Assert.Equal(all.Count, one.Result(0));
    }

    // A stream lets go of its groups batch after batch, and with them the values no group kept holds: the slot holds at most
    // twice the values of the groups it keeps, past the few it does not go over the table for, and counts a value that
    // comes back.
    [Fact]
    public void AKeepForgetsTheValuesOfTheGroupsLetGo()
    {
        BytesDistinctSlot slot = new BytesDistinctSlot();
        HashSet<string> open = [];
        long most = 0;
        for (int batch = 1; batch <= 60; batch++)
        {
            // Group 0 is the one kept from the batch before, group 1 the batch's own, which the next keeps.
            string[] texts = [.. Enumerable.Range(0, Rows).Select(row => $"value {(batch * 1_500) + (row % 2_000)} of a stream")];
            CanonicalArena arena = new CanonicalArena();
            int node = Texts(arena, texts, Validity.NonNullable, Nullability.NonNullable);
            slot.EnsureGroups(2);
            slot.StepRange(new BatchInput(batch, arena, node, Rows, default), 0, 1_000, 0);
            slot.StepRange(new BatchInput(batch, arena, node, Rows, default), 1_000, Rows, 1);
            open.UnionWith(texts[..1_000]);
            Assert.Equal(batch == 1 ? 1_000 : open.Count, slot.Result(0));
            Assert.Equal(2_000, slot.Result(1));
            slot.Keep([1]);
            Assert.Equal(2_000, slot.Result(0));
            open = [.. texts[1_000..]];
            most = Math.Max(most, slot.Footprint);
        }

        Assert.InRange(most, 1, 1_500_000);
        slot.Keep([]);
        slot.EnsureGroups(1);
        Assert.Equal(0, slot.Result(0));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MergesAndASpillKeepEachGroupsTexts(bool some)
    {
        Random random = new Random(5);
        (BytesDistinctSlot left, Dictionary<int, HashSet<string>> expected) = Filled(random, groups: 30);
        (BytesDistinctSlot right, Dictionary<int, HashSet<string>> others) = Filled(random, groups: 20);

        // Every group of the right one, or half of them, onto the left's in another order.
        int[] from = [.. Enumerable.Range(0, 20).Where(group => !some || group % 2 == 0)];
        int[] into = [.. from.Select(group => (group * 7) % 30)];
        left.MergeFrom(right, from, into);
        for (int i = 0; i < from.Length; i++)
        {
            Of(expected, into[i]).UnionWith(Of(others, from[i]));
        }

        for (int group = 0; group < 30; group++)
        {
            Assert.Equal(Of(expected, group).Count, left.Result(group));
        }

        // Written and read back whole, then a share of the values after the other, each pass counting its own.
        int[] written = [3, 29, 0];
        SpillBuffer run = new SpillBuffer();
        left.WriteStates(written, run);
        BytesDistinctSlot read = new BytesDistinctSlot();
        SpillReader reader = new SpillReader(run.Chunk);
        read.ReadStates(ref reader, 3);
        BytesDistinctSlot passes = new BytesDistinctSlot();
        for (int pass = 0; pass < 4; pass++)
        {
            SpillBuffer share = new SpillBuffer();
            foreach (int group in written)
            {
                long cursor = 0;
                left.WriteSome(group, share, new HashShare(pass, Bits: 2), int.MaxValue, ref cursor);
                Assert.True(cursor < 0, "values are left of a chunk of any length");
            }

            SpillReader again = new SpillReader(share.Chunk);
            passes.ReadStates(ref again, 3);
            passes.PassDone(last: pass == 3);
            share.Release();
        }

        for (int i = 0; i < written.Length; i++)
        {
            Assert.Equal(Of(expected, written[i]).Count, read.Result(i));
            Assert.Equal(Of(expected, written[i]).Count, passes.Result(i));
        }

        run.Release();
    }

    private static (BytesDistinctSlot Slot, Dictionary<int, HashSet<string>> Texts) Filled(Random random, int groups)
    {
        BytesDistinctSlot slot = new BytesDistinctSlot();
        Dictionary<int, HashSet<string>> expected = [];
        CanonicalArena arena = new CanonicalArena();
        (int node, string?[] texts) = Plain(arena, random);
        int[] of = [.. Enumerable.Range(0, Rows).Select(_ => random.Next(groups))];
        slot.EnsureGroups(groups);
        slot.StepRows(new BatchInput(1, arena, node, Rows, default), of);
        for (int row = 0; row < Rows; row++)
        {
            if (texts[row] is { } text)
            {
                Of(expected, of[row]).Add(text);
            }
        }

        return (slot, expected);
    }

    private static HashSet<string> Of(Dictionary<int, HashSet<string>> sets, int group) =>
        CollectionsMarshal.GetValueRefOrAddDefault(sets, group, out _) ??= [];

    /// <summary>Rows of texts short and long, one in twelve null.</summary>
    private static (int Node, string?[] Texts) Plain(CanonicalArena arena, Random random)
    {
        string?[] texts = [.. Enumerable.Range(0, Rows).Select(_ => random.Next(12) == 0 ? null : Text(random.Next(700)))];
        return (Texts(arena, texts, Nulls(arena, texts), Nullability.Nullable), texts);
    }

    /// <summary>Rows that name the values of a dictionary, one of them null, and rows that are null themselves.</summary>
    private static (int Node, string?[] Texts) Coded(CanonicalArena arena, Random random)
    {
        string?[] values = [.. Enumerable.Range(0, 90).Select(i => i == 17 ? null : Text(random.Next(100_000)))];
        int entries = Texts(arena, values, Nulls(arena, values), Nullability.Nullable);
        uint[] codes = [.. Enumerable.Range(0, Rows).Select(_ => (uint)random.Next(values.Length))];
        string?[] texts = [.. codes.Select(code => random.Next(12) == 0 ? null : values[code])];
        string?[] rows = [.. texts.Select((text, row) => text ?? (codes[row] == 17 ? "" : null))];
        VortexBuffer buffer = arena.Allocate(codes.Length * sizeof(uint), sizeof(uint), out Span<byte> bytes);
        codes.AsSpan().CopyTo(MemoryMarshal.Cast<byte, uint>(bytes));
        return (arena.AddDictionary(Types.Utf8(Nullability.Nullable), codes.Length, Nulls(arena, rows), buffer, entries), texts);
    }

    private static string Text(int number) => number % 3 == 0 ? $"v{number}" : $"a value of more than twelve bytes, {number}";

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

    private static int Texts(CanonicalArena arena, string?[] texts, Validity validity, Nullability nullability)
    {
        VortexBuffer heap = arena.Allocate(texts.Length * 64, 1, out Span<byte> heapBytes);
        VortexBuffer views = arena.Allocate(texts.Length * 16, 16, out Span<byte> viewBytes);
        viewBytes.Clear();
        int used = 0;
        for (int i = 0; i < texts.Length; i++)
        {
            byte[] value = Encoding.UTF8.GetBytes(texts[i] ?? "");
            Span<byte> view = viewBytes.Slice(i * 16, 16);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(view, value.Length);
            if (value.Length <= 12)
            {
                value.CopyTo(view[4..]);
                continue;
            }

            value.CopyTo(heapBytes[used..]);
            value.AsSpan(0, 4).CopyTo(view.Slice(4, 4));
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(view[12..], used);
            used += value.Length;
        }

        return arena.AddVarBinView(Types.Utf8(nullability), texts.Length, validity, views, [heap]);
    }
}
