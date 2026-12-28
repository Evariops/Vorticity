// A tuple key's text column kept in a dictionary groups as its values written out would: each entry's word made once,
// a row whose code is null and a row whose entry is null both a null text, long and short texts each their own value; the
// words of a dictionary are those of its own entries, whatever dictionary came before it at the same node.
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

using Vorticity.Aggregating;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Expressions;
using Vorticity.Layouts;
using Vorticity.Types;
using Xunit;

namespace Vorticity.Tests.Aggregation;

public sealed class TupleTextDictionaryTests
{
    private static readonly DTypeArena Types = new DTypeArena();

    // Entry 2 null; code validity clears row 5.
    private static readonly string?[] Entries = ["red", "a text longer than a word of a tuple holds", null, "another text longer than a word holds"];
    private static readonly uint[] Codes = [0, 1, 2, 3, 1, 0, 2, 3, 3, 2, 1, 0, 1, 3, 2, 0];
    private const int NullRow = 5;

    [Fact]
    public void ADictionaryTextGroupsAsItsValues()
    {
        ColumnShape[] shapes = [Shape("t", VortexType.Utf8.Nullable), Shape("n", VortexType.Int64)];
        TupleLayout layout = TupleLayout.Of(shapes, memory: null)!;
        TupleKeys keys = new TupleKeys(layout, probeAhead: 0, account: null);
        CanonicalArena arena = new CanonicalArena();
        int text = Texts(arena, Entries, Codes, row => row != NullRow);
        int number = Numbers(arena, Codes.Length);
        int rows = Codes.Length;
        Block<int> rowGroups = Blocks.Allocate<int>(rows);

        keys.Assign(arena, [text, number], rows, [(1UL << rows) - 1], rowGroups, new GroupRanges());

        Func<int, string?> textOf = keys.Reader<string?>(0);
        Func<int, long> numberOf = keys.Reader<long>(1);
        for (int row = 0; row < rows; row++)
        {
            string? expected = row == NullRow ? null : Entries[Codes[row]];
            Assert.Equal(expected, textOf(rowGroups[row]));
            Assert.Equal(row % 2, numberOf(rowGroups[row]));
            for (int other = 0; other < rows; other++)
            {
                string? theirs = other == NullRow ? null : Entries[Codes[other]];
                Assert.Equal(expected == theirs && row % 2 == other % 2, rowGroups[row] == rowGroups[other]);
            }
        }
    }

    /// <summary>
    /// Two text columns over dictionaries of their own, chunk after chunk refilled at the same nodes, each read in two blocks
    /// of several slices of rows: a dictionary the arena names is the same in both blocks, one it does not name is met again.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EachDictionaryGroupsAsItsOwnEntries(bool named)
    {
        const int Rows = 3_000;
        Random random = new Random(20_261_228);
        ColumnShape[] shapes = [Shape("t", VortexType.Utf8.Nullable), Shape("n", VortexType.Int64), Shape("u", VortexType.Utf8.Nullable)];
        TupleKeys keys = new TupleKeys(TupleLayout.Of(shapes, memory: null)!, probeAhead: 0, account: null);
        Dictionary<(string?, long, string?), int> expected = [];
        CanonicalArena chunk = named ? new RetainingArena() : new CanonicalArena();
        Block<int> rowGroups = Blocks.Allocate<int>(Rows);
        for (int refill = 0; refill < 12; refill++)
        {
            chunk.Reset();
            string?[] entries = Draw(random);
            string?[] others = Draw(random);
            uint[] codes = [.. Enumerable.Range(0, 2 * Rows).Select(_ => (uint)random.Next(entries.Length))];
            uint[] otherCodes = [.. codes.Select(_ => (uint)random.Next(others.Length))];
            int[] nodes = [Texts(chunk, entries, codes, _ => true), Numbers(chunk, codes.Length), Texts(chunk, others, otherCodes, row => row % 11 != 0)];
            (chunk as RetainingArena)?.Seal();
            for (int half = 0; half < 2; half++)
            {
                CanonicalArena lent = named ? new RetainingArena() : new CanonicalArena();
                int[] slices = [.. nodes.Select(node => CanonicalSlice.SliceAcross(chunk, lent, node, half * Rows, Rows))];
                keys.Assign(lent, slices, Rows, default, rowGroups, new GroupRanges());
                for (int i = 0; i < Rows; i++)
                {
                    int row = (half * Rows) + i;
                    (string?, long, string?) key = (entries[codes[row]], row % 2, row % 11 != 0 ? others[otherCodes[row]] : null);
                    if (!expected.TryGetValue(key, out int group))
                    {
                        // The groups are numbered as their first rows come.
                        expected.Add(key, group = expected.Count);
                    }

                    Assert.Equal(group, rowGroups[i]);
                }
            }
        }

        Assert.Equal(expected.Count, keys.Count);
        Func<int, string?> textOf = keys.Reader<string?>(0);
        Func<int, string?> otherOf = keys.Reader<string?>(2);
        foreach (((string? text, long _, string? other), int group) in expected)
        {
            Assert.Equal(text, textOf(group));
            Assert.Equal(other, otherOf(group));
        }

        keys.Release();
    }

    /// <summary>Entries short, long and null, some of them twice, no two draws the same.</summary>
    private static string?[] Draw(Random random) =>
    [
        .. Enumerable.Range(0, random.Next(1, 150)).Select(_ => random.Next(40) switch
        {
            0 => null,
            < 20 => $"t{random.Next(60)}",
            _ => $"a text longer than a word holds {random.Next(60)}",
        }),
    ];

    private static ColumnShape Shape(string name, VortexType type) =>
        new ColumnShape(new ColumnSym(Expr.Field(name), type, null, null, -1, []));

    private static int Numbers(CanonicalArena arena, int rows)
    {
        DType dtype = Types.Primitive(PType.I64, Nullability.NonNullable);
        VortexBuffer buffer = arena.Allocate(rows * sizeof(long), sizeof(long), out Span<byte> bytes);
        Span<long> values = MemoryMarshal.Cast<byte, long>(bytes);
        for (int row = 0; row < values.Length; row++)
        {
            values[row] = row % 2;
        }

        return arena.AddPrimitive(dtype, rows, Validity.NonNullable, PType.I64, buffer);
    }

    private static int Texts(CanonicalArena arena, string?[] entries, uint[] rowCodes, Func<int, bool> validRow)
    {
        DType dtype = Types.Utf8(Nullability.Nullable);
        VortexBuffer heap = arena.Allocate(entries.Length * 64, 1, out Span<byte> heapBytes);
        VortexBuffer views = arena.Allocate(entries.Length * 16, 16, out Span<byte> viewBytes);
        int used = 0;
        bool[] present = new bool[entries.Length];
        for (int i = 0; i < entries.Length; i++)
        {
            Span<byte> view = viewBytes.Slice(i * 16, 16);
            view.Clear();
            present[i] = entries[i] is not null;
            byte[] value = Encoding.UTF8.GetBytes(entries[i] ?? string.Empty);
            BinaryPrimitives.WriteInt32LittleEndian(view, value.Length);
            if (value.Length <= 12)
            {
                value.CopyTo(view[4..]);
                continue;
            }

            value.CopyTo(heapBytes[used..]);
            value.AsSpan(0, 4).CopyTo(view.Slice(4, 4));
            BinaryPrimitives.WriteInt32LittleEndian(view[12..], used);
            used += value.Length;
        }

        int values = arena.AddVarBinView(dtype, entries.Length, Bitmap(arena, present), views, [heap]);
        VortexBuffer codes = arena.Allocate(rowCodes.Length * sizeof(uint), sizeof(uint), out Span<byte> bytes);
        rowCodes.AsSpan().CopyTo(MemoryMarshal.Cast<byte, uint>(bytes));
        bool[] valid = [.. Enumerable.Range(0, rowCodes.Length).Select(validRow)];
        return arena.AddDictionary(dtype, rowCodes.Length, Bitmap(arena, valid), codes, values);
    }

    private static Validity Bitmap(CanonicalArena arena, bool[] valid)
    {
        VortexBuffer bits = arena.Allocate((valid.Length + 7) / 8, 8, out Span<byte> bytes);
        bytes.Clear();
        for (int i = 0; i < valid.Length; i++)
        {
            if (valid[i])
            {
                bytes[i >> 3] |= (byte)(1 << (i & 7));
            }
        }

        return Validity.Bitmap(arena.AddBool(Types.Bool(Nullability.NonNullable), valid.Length, Validity.NonNullable, bits, 0));
    }
}
