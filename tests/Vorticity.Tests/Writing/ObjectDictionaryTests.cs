// An object's dictionary against the values worked out from the rows: its values are the column's distinct ones, sorted, and
// each row's code names the row's value, whether its view was met lately, evicted since or never.
using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Types;
using Vorticity.Writing;
using Xunit;

namespace Vorticity.Tests.Writing;

public sealed class ObjectDictionaryTests
{
    /// <summary>
    /// Texts drawn at random among a few and among more than the slots hold, short enough to lie in their views, long
    /// enough not to, of lengths on both sides of twelve bytes, the empty one among them, some rows null, their views left
    /// as they are: the values are the distinct ones in the order of their bytes and each valid row's code is its value's.
    /// </summary>
    [Theory]
    [InlineData(1, 6, 0)]
    [InlineData(5, 12, 0)]
    [InlineData(5, 40, 10)]
    [InlineData(300, 13, 50)]
    [InlineData(3_000, 12, 10)]
    [InlineData(3_000, 20, 0)]
    public void EachRowOfATextIsCodedAsItsValue(int values, int longest, int nullPercent)
    {
        const int Rows = 20_000;
        Random random = new Random(values + longest);
        string[] texts = [.. Enumerable.Range(0, values).Select(i => i == 0 ? string.Empty : (i * 7).ToString(System.Globalization.CultureInfo.InvariantCulture).PadLeft(1 + (i % longest), 'x'))];
        string?[] column = [.. Enumerable.Range(0, Rows).Select(_ => random.Next(100) < nullPercent ? null : texts[random.Next(values)])];
        CanonicalArena arena = new CanonicalArena();
        DTypeArena types = new DTypeArena();
        VortexBuffer views = arena.Allocate(Rows * 16, 16, out Span<byte> viewBytes);
        VortexBuffer heap = arena.Allocate(Rows * (longest + 6), 8, out Span<byte> heapBytes);
        int used = 0;
        for (int row = 0; row < Rows; row++)
        {
            Span<byte> view = viewBytes.Slice(row * 16, 16);
            view.Clear();
            byte[] value = Encoding.ASCII.GetBytes(column[row] ?? "a null");
            MemoryMarshal.Write(view, value.Length);
            if (value.Length <= 12)
            {
                value.CopyTo(view[4..]);
                continue;
            }

            value.CopyTo(heapBytes[used..]);
            value.AsSpan(0, 4).CopyTo(view[4..]);
            MemoryMarshal.Write(view[12..], used);
            used += value.Length;
        }

        Validity validity = Valid(arena, types, [.. column.Select(value => value is not null)]);
        int node = arena.AddVarBinView(types.Utf8(Nullability.Nullable), Rows, validity, views, [heap]);
        ObjectDictionary dictionary = ObjectDictionary.Of(arena, node)!;

        string[] expected = [.. column.OfType<string>().Distinct().Order(StringComparer.Ordinal)];
        Assert.Equal(expected, Enumerable.Range(0, dictionary.Count).Select(code => Encoding.ASCII.GetString(dictionary.Value(code))));
        Codes(arena, types, dictionary, node, row => column[row] is null ? null : Array.IndexOf(expected, column[row]));
    }

    /// <summary>
    /// Signed integers in runs and at random, the extremes among them, some rows null: the values are the distinct ones in
    /// their order and each valid row's code is its value's.
    /// </summary>
    [Theory]
    [InlineData(1, 1, 0)]
    [InlineData(50, 1, 10)]
    [InlineData(50, 30, 10)]
    [InlineData(2_000, 3, 0)]
    public void EachRowOfANumberIsCodedAsItsValue(int values, int run, int nullPercent)
    {
        const int Rows = 20_000;
        Random random = new Random(values + run);
        long[] numbers = [.. Enumerable.Range(0, values).Select(i => i switch { 0 => 0, 1 => long.MinValue, 2 => long.MaxValue, _ => random.NextInt64(-1_000_000, 1_000_000) })];
        long?[] column = new long?[Rows];
        VortexBuffer Written(CanonicalArena into)
        {
            VortexBuffer buffer = into.Allocate(Rows * 8, 8, out Span<byte> bytes);
            for (int row = 0; row < Rows; row++)
            {
                MemoryMarshal.Write(bytes[(row * 8)..], column[row] ?? 77);
            }

            return buffer;
        }

        for (int row = 0; row < Rows; row++)
        {
            long value = row % run == 0 || column[row - 1] is null ? numbers[random.Next(values)] : column[row - 1]!.Value;
            column[row] = random.Next(100) < nullPercent ? null : value;
        }

        CanonicalArena arena = new CanonicalArena();
        DTypeArena types = new DTypeArena();
        Validity validity = Valid(arena, types, [.. column.Select(value => value is not null)]);
        int node = arena.AddPrimitive(types.Primitive(PType.I64, Nullability.Nullable), Rows, validity, PType.I64, Written(arena));
        ObjectDictionary dictionary = ObjectDictionary.Of(arena, node)!;

        long[] expected = [.. column.OfType<long>().Distinct().Order()];
        Assert.Equal(expected, Enumerable.Range(0, dictionary.Count).Select(code => MemoryMarshal.Read<long>(dictionary.Value(code))));
        Codes(arena, types, dictionary, node, row => column[row] is { } value ? Array.BinarySearch(expected, value) : null);
    }

    /// <summary>The codes of the column, in its own arena and in another, against <paramref name="expected"/>, a null's 0.</summary>
    private static void Codes(CanonicalArena arena, DTypeArena types, ObjectDictionary dictionary, int node, Func<int, int?> expected)
    {
        DType codesType = types.Primitive(dictionary.CodesPType, Nullability.Nullable);
        CanonicalArena other = new CanonicalArena();
        foreach ((CanonicalArena held, int codes) in new[] { (arena, dictionary.Code(arena, node, codesType)), (other, dictionary.CodeInto(arena, node, other, codesType)) })
        {
            CanonicalNode column = held.GetNode(codes);
            ReadOnlySpan<byte> bytes = column.Values.Span;
            for (int row = 0; row < column.Length; row++)
            {
                int code = dictionary.CodesPType == PType.U8 ? bytes[row] : MemoryMarshal.Read<ushort>(bytes[(row * 2)..]);
                Assert.True(code == (expected(row) ?? 0), $"row {row} is coded {code}, not {expected(row)}");
            }
        }
    }

    private static Validity Valid(CanonicalArena arena, DTypeArena types, bool[] valid)
    {
        VortexBuffer bits = arena.Allocate((valid.Length + 7) / 8, 8, out Span<byte> bytes);
        bytes.Clear();
        for (int row = 0; row < valid.Length; row++)
        {
            bytes[row >> 3] |= (byte)((valid[row] ? 1 : 0) << (row & 7));
        }

        return Validity.Bitmap(arena.AddBool(types.Bool(Nullability.NonNullable), valid.Length, Validity.NonNullable, bits, 0));
    }
}
