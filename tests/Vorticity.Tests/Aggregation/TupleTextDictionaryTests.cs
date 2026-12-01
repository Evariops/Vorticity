// A tuple key's text column kept in a dictionary groups as its values written out would: each entry's word made once,
// a row whose code is null and a row whose entry is null both a null text, long and short texts each their own value.
using System;
using System.Buffers.Binary;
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
        int text = Texts(arena);
        int number = Numbers(arena);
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

    private static ColumnShape Shape(string name, VortexType type) =>
        new ColumnShape(new ColumnSym(Expr.Field(name), type, null, null, -1, []));

    private static int Numbers(CanonicalArena arena)
    {
        DType dtype = Types.Primitive(PType.I64, Nullability.NonNullable);
        VortexBuffer buffer = arena.Allocate(Codes.Length * sizeof(long), sizeof(long), out Span<byte> bytes);
        Span<long> values = MemoryMarshal.Cast<byte, long>(bytes);
        for (int row = 0; row < values.Length; row++)
        {
            values[row] = row % 2;
        }

        return arena.AddPrimitive(dtype, Codes.Length, Validity.NonNullable, PType.I64, buffer);
    }

    private static int Texts(CanonicalArena arena)
    {
        DType dtype = Types.Utf8(Nullability.Nullable);
        VortexBuffer heap = arena.Allocate(Entries.Length * 64, 1, out Span<byte> heapBytes);
        VortexBuffer views = arena.Allocate(Entries.Length * 16, 16, out Span<byte> viewBytes);
        int used = 0;
        bool[] present = new bool[Entries.Length];
        for (int i = 0; i < Entries.Length; i++)
        {
            Span<byte> view = viewBytes.Slice(i * 16, 16);
            view.Clear();
            present[i] = Entries[i] is not null;
            byte[] value = Encoding.UTF8.GetBytes(Entries[i] ?? string.Empty);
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

        int values = arena.AddVarBinView(dtype, Entries.Length, Bitmap(arena, present), views, [heap]);
        VortexBuffer codes = arena.Allocate(Codes.Length * sizeof(uint), sizeof(uint), out Span<byte> bytes);
        Codes.AsSpan().CopyTo(MemoryMarshal.Cast<byte, uint>(bytes));
        bool[] valid = new bool[Codes.Length];
        Array.Fill(valid, true);
        valid[NullRow] = false;
        return arena.AddDictionary(dtype, Codes.Length, Bitmap(arena, valid), codes, values);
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
