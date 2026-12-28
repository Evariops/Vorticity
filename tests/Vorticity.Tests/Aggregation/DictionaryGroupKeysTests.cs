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

public sealed class DictionaryGroupKeysTests
{
    private static readonly DTypeArena Types = new DTypeArena();

    private static readonly uint[] Codes = [0, 1, 2, 2, 1, 0, 0, 1, 3, 3, 2, 0, 1, 3, 2, 1];

    // The later batches of a chunk meet codes the first did not, and find the groups of the others.
    [Fact]
    public void TheBatchesOfOnePublishedDictionaryGroupByItsValues()
    {
        long[] values = [10, 20, 30, 40];
        GroupKeys keys = new FixedKeys<long>(Shape(VortexType.Int64), sorted: false);
        RetainingArena chunk = new RetainingArena();
        int dictionary = Integers(chunk, values);
        chunk.Seal();

        AssertGroupedAs(keys, chunk, dictionary, 0, 8, row => values[Codes[row]]);
        AssertGroupedAs(keys, chunk, dictionary, 8, 8, row => values[Codes[row]]);
        Assert.Equal(4, keys.Count);
    }

    // The arena of a chunk is refilled for the next chunk, which puts other values under the same
    // codes at the same node: only the publication tells the two apart.
    [Fact]
    public void ADictionaryPublishedAgainGroupsByItsNewValues()
    {
        long[] first = [10, 20, 30, 40];
        long[] second = [40, 30, 10, 20];
        GroupKeys keys = new FixedKeys<long>(Shape(VortexType.Int64), sorted: false);
        RetainingArena chunk = new RetainingArena();
        int dictionary = Integers(chunk, first);
        chunk.Seal();
        AssertGroupedAs(keys, chunk, dictionary, 0, 16, row => first[Codes[row]]);

        chunk.Reset();
        Assert.Equal(dictionary, Integers(chunk, second));
        chunk.Seal();

        AssertGroupedAs(keys, chunk, dictionary, 0, 16, row => second[Codes[row]]);
    }

    [Fact]
    public void ADictionaryNotPublishedGroupsEachBatchByItsOwnValues()
    {
        long[] first = [10, 20, 30, 40];
        long[] second = [40, 30, 10, 20];
        GroupKeys keys = new FixedKeys<long>(Shape(VortexType.Int64), sorted: false);
        CanonicalArena chunk = new CanonicalArena();
        int dictionary = Integers(chunk, first);
        AssertGroupedAs(keys, chunk, dictionary, 0, 16, row => first[Codes[row]]);

        chunk.Reset();
        Assert.Equal(dictionary, Integers(chunk, second));

        AssertGroupedAs(keys, chunk, dictionary, 0, 16, row => second[Codes[row]]);
    }

    [Fact]
    public void ATextDictionaryPublishedAgainGroupsByItsNewValues()
    {
        string[] first = ["red", "green", "blue", "a value longer than a view holds"];
        string[] second = ["blue", "a value longer than a view holds", "red", "green"];
        GroupKeys keys = new BytesKeys(Shape(VortexType.Utf8), sorted: false);
        RetainingArena chunk = new RetainingArena();
        int dictionary = Strings(chunk, first);
        chunk.Seal();
        AssertGroupedAs(keys, chunk, dictionary, 0, 16, row => first[Codes[row]]);

        chunk.Reset();
        Assert.Equal(dictionary, Strings(chunk, second));
        chunk.Seal();

        AssertGroupedAs(keys, chunk, dictionary, 0, 16, row => second[Codes[row]]);
    }

    /// <summary>
    /// Blocks of codes met for their keys alone make the groups <see cref="GroupKeys.Assign"/> makes of them, in its order:
    /// rows and values null, a value under two codes, codes no row selected holds, the same dictionary again and another.
    /// </summary>
    [Theory]
    [InlineData("numbers")]
    [InlineData("words")]
    [InlineData("texts")]
    [InlineData("words then texts")]
    public void ADictionaryMetMakesTheGroupsOfItsRows(string kind)
    {
        Random random = new Random(20_261_224);
        for (int round = 0; round < 60; round++)
        {
            GroupKeys met = Keys(kind);
            GroupKeys assigned = Keys(kind);
            bool nullRows = round % 3 == 0;
            int taken = 0;
            for (int block = 0; block < 5; block++)
            {
                int entries = random.Next(1, 90);
                bool longs = kind == "texts" || (kind == "words then texts" && block >= 2);
                RetainingArena chunk = new RetainingArena();
                bool[] present = new bool[entries];
                long[] values = new long[entries];
                for (int i = 0; i < entries; i++)
                {
                    present[i] = random.Next(12) != 0;
                    values[i] = random.Next(60 + (block * 20));
                }

                int[] sizes = [1, 63, 64, 65, 300];
                int rows = sizes[random.Next(sizes.Length)] * 2;
                uint[] codes = new uint[rows];
                bool[] valid = new bool[rows];
                for (int row = 0; row < rows; row++)
                {
                    codes[row] = (uint)random.Next(entries);
                    valid[row] = !nullRows || random.Next(9) != 0;
                }

                int node = kind == "numbers"
                    ? Integers(chunk, values, present, codes, nullRows ? valid : null)
                    : Strings(chunk, Array.ConvertAll(values, v => longs ? $"a value past a word {v}" : $"v{v}"), present, codes, nullRows ? valid : null);
                chunk.Seal();

                // Two batches of the chunk, the second meeting the codes the first did not, of every row or of some.
                for (int half = 0; half < 2; half++)
                {
                    int count = rows / 2;
                    RetainingArena batch = new RetainingArena();
                    int slice = CanonicalSlice.SliceAcross(chunk, batch, node, half * count, count);
                    ulong[] selection = [];
                    if (random.Next(2) == 0)
                    {
                        selection = new ulong[(count + 63) >> 6];
                        for (int row = 0; row < count; row++)
                        {
                            selection[row >> 6] |= random.Next(3) == 0 ? 1UL << (row & 63) : 0;
                        }
                    }

                    if (met.TryMeet(batch, [slice], count, selection))
                    {
                        taken++;
                    }
                    else
                    {
                        met.Assign(batch, [slice], count, selection, Blocks.Allocate<int>(count), new GroupRanges());
                    }

                    assigned.Assign(batch, [slice], count, selection, Blocks.Allocate<int>(count), new GroupRanges());
                    Assert.Equal(assigned.Count, met.Count);
                    Assert.Equal(assigned.NullNumber, met.NullNumber);

                    // The groups are read from the arenas' blocks by address: an arena no one holds gives its blocks back
                    // when it is finalized, and another test's values take their place.
                    GC.KeepAlive(batch);
                }

                GC.KeepAlive(chunk);
            }

            // Texts past a word turn the words into bytes in the first block they come in, which is assigned.
            Assert.InRange(taken, 8, 10);
            if (kind == "numbers")
            {
                Same<long>(assigned, met);
            }
            else
            {
                Same<string>(assigned, met);
            }
        }

        static GroupKeys Keys(string kind) => kind switch
        {
            "numbers" => new FixedKeys<long>(Shape(VortexType.Int64.Nullable), sorted: false),
            "texts" => new BytesKeys(Shape(VortexType.Utf8.Nullable), sorted: false),
            _ => new ShortTextKeys(Shape(VortexType.Utf8.Nullable), sorted: false),
        };

        static void Same<T>(GroupKeys assigned, GroupKeys met)
        {
            Func<int, T> expected = assigned.Reader<T>(0);
            Func<int, T> read = met.Reader<T>(0);
            for (int group = 0; group < assigned.Count; group++)
            {
                if (group != assigned.NullNumber)
                {
                    Assert.Equal(expected(group), read(group));
                }
            }
        }
    }

    // A block that is no dictionary makes no group: its rows are assigned.
    [Fact]
    public void ABlockOfAnotherFormIsNotMet()
    {
        GroupKeys keys = new FixedKeys<long>(Shape(VortexType.Int64), sorted: false);
        CanonicalArena arena = new CanonicalArena();
        VortexBuffer buffer = arena.Allocate(4 * sizeof(long), sizeof(long), out Span<byte> bytes);
        bytes.Clear();
        int node = arena.AddPrimitive(Types.Primitive(PType.I64, Nullability.NonNullable), 4, Validity.NonNullable, PType.I64, buffer);
        Assert.False(keys.TryMeet(arena, [node], 4, []));
        Assert.Equal(0, keys.Count);
    }

    private static void AssertGroupedAs<T>(GroupKeys keys, CanonicalArena chunk, int dictionary, int start, int rows, Func<int, T> expected)
    {
        RetainingArena batch = new RetainingArena();
        int node = CanonicalSlice.SliceAcross(chunk, batch, dictionary, start, rows);
        Block<int> rowGroups = Blocks.Allocate<int>(rows);

        bool ranged = keys.Assign(batch, [node], rows, [(1UL << rows) - 1], rowGroups, new GroupRanges());

        Assert.False(ranged);
        Func<int, T> key = keys.Reader<T>(0);
        for (int row = 0; row < rows; row++)
        {
            Assert.Equal(expected(start + row), key(rowGroups[row]));
        }
    }

    private static ColumnShape Shape(VortexType type) =>
        new ColumnShape(new ColumnSym(Expr.Field("k"), type, null, null, -1, []));

    private static int Integers(CanonicalArena arena, long[] values, bool[]? present = null, uint[]? codes = null, bool[]? valid = null)
    {
        DType dtype = Types.Primitive(PType.I64, present is null ? Nullability.NonNullable : Nullability.Nullable);
        VortexBuffer buffer = arena.Allocate(values.Length * sizeof(long), sizeof(long), out Span<byte> bytes);
        values.AsSpan().CopyTo(MemoryMarshal.Cast<byte, long>(bytes));
        int node = arena.AddPrimitive(dtype, values.Length, Bitmap(arena, present), PType.I64, buffer);
        return Dictionary(arena, dtype, node, codes, valid);
    }

    private static int Strings(CanonicalArena arena, string[] values, bool[]? present = null, uint[]? codes = null, bool[]? valid = null)
    {
        DType dtype = Types.Utf8(present is null ? Nullability.NonNullable : Nullability.Nullable);
        VortexBuffer heap = arena.Allocate(values.Length * 64, 1, out Span<byte> heapBytes);
        VortexBuffer views = arena.Allocate(values.Length * 16, 16, out Span<byte> viewBytes);
        int used = 0;
        for (int i = 0; i < values.Length; i++)
        {
            byte[] value = Encoding.UTF8.GetBytes(values[i]);
            Span<byte> view = viewBytes.Slice(i * 16, 16);
            view.Clear();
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

        int node = arena.AddVarBinView(dtype, values.Length, Bitmap(arena, present), views, [heap]);
        return Dictionary(arena, dtype, node, codes, valid);
    }

    private static int Dictionary(CanonicalArena arena, DType dtype, int values, uint[]? codes, bool[]? valid)
    {
        codes ??= Codes;
        VortexBuffer buffer = arena.Allocate(codes.Length * sizeof(uint), sizeof(uint), out Span<byte> bytes);
        codes.AsSpan().CopyTo(MemoryMarshal.Cast<byte, uint>(bytes));
        return arena.AddDictionary(dtype, codes.Length, valid is null && dtype.IsNullable ? Validity.AllValid : Bitmap(arena, valid), buffer, values);
    }

    private static Validity Bitmap(CanonicalArena arena, bool[]? valid)
    {
        if (valid is null)
        {
            return Validity.NonNullable;
        }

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
