// The rows of an object of leaves put back together a block of them at a time, a key after the other
// (ShreddedVariant.WriteBlock): every row's value is, to the byte, the object the standard's construct_variant builds of it.
//
// THE ORACLE IS THE ENCODER WRITTEN HERE, over the rows the columns were made from and never over the columns: a header, the
// keys' ids in the order of their names, their offsets, their values. The groups are built by hand, since a writer shreds
// four classes of values and a reader meets every type the standard names, any presence at any bit, and metadata no writer
// here makes. What a block refuses is judged against the same rows rebuilt one at a time, which no block is written for.
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Layouts;
using Vorticity.Tests.Columns;
using Vorticity.Types;
using Vorticity.Types.Numerics;
using Vorticity.Types.Variants;
using Vorticity.Writing;
using Xunit;

namespace Vorticity.Tests.Types.Variants;

public sealed class ShreddedVariantBlockTests
{
    private const int ViewSize = 16;

    /// <summary>The bytes a view holds in itself.</summary>
    private const int InlineBytes = 12;

    /// <summary>The type of a key's typed column; <see cref="Whole"/> when it has none and holds its values as written.</summary>
    public enum Leaf
    {
        Whole,
        Bool,
        Int8,
        Int16,
        Int32,
        Int64,
        Float,
        Double,
        Date,
        Time,
        Timestamp,
        TimestampUtc,
        Nanoseconds,
        NanosecondsUtc,
        Uuid,
        DecimalOfOneByte,
        DecimalOfFourBytes,
        DecimalOfEightBytes,
        DecimalOfSixteenBytes,
        DecimalStoredWide,
        String,
        Binary,
    }

    /// <summary>How the rows' metadata is written.</summary>
    public enum Names
    {
        /// <summary>One for every row, which names every key.</summary>
        Shared,

        /// <summary>Each row's own, which names the keys it holds.</summary>
        Own,

        /// <summary>Each row's own, its strings in no order and not said to be sorted.</summary>
        Unsorted,

        /// <summary>Each row's own, with names the row does not hold among those it holds, its offsets of two bytes.</summary>
        OwnAndOthers,
    }

    /// <summary>
    /// Rows of some keys of every type a typed column may have, under each way to write their metadata: rows of no key and
    /// of all, keys held as a value beside their typed column, null values, texts empty, short and long, rows whose value
    /// holds other keys, before, between and after those shredded, rows that repeat the one before, rows that are no
    /// object, missing or null. Read whole and in slices that start at any row, fewer rows than a block is written for among
    /// them.
    /// </summary>
    [Theory]
    [InlineData(Names.Shared, 1)]
    [InlineData(Names.Shared, 2)]
    [InlineData(Names.Own, 3)]
    [InlineData(Names.Own, 4)]
    [InlineData(Names.Unsorted, 5)]
    [InlineData(Names.OwnAndOthers, 6)]
    public void EveryKeyOfARowIsPutBackWhereItsNameComes(Names names, int seed)
    {
        const int Rows = 1_100;
        Random random = new Random(seed);
        Leaf[] leaves = Enum.GetValues<Leaf>();
        Key[] keys = [.. leaves.Select(leaf => new Key($"{(char)('a' + random.Next(26))}-{leaf}", leaf, leaf == Leaf.Whole || random.Next(3) > 0))];
        string[] others = ["", "a", "m-between", "zz", "zzz"];
        List<Row> rows = [];
        while (rows.Count < Rows)
        {
            int roll = random.Next(20);
            if (roll < 3 && rows.Count > 0)
            {
                rows.Add(rows[^1]);
                continue;
            }

            Row row = new Row();
            rows.Add(row);
            row.Held = roll switch { 3 => Held.Null, 4 => Held.Missing, 5 => Held.Whole, _ => Held.Object };
            row.Value = row.Held == Held.Whole ? Short("a row that is no object") : null;
            if (row.Held != Held.Object)
            {
                continue;
            }

            int share = random.Next(6) switch { 0 => 0, 1 => 100, _ => random.Next(10, 60) };
            for (int k = 0; k < keys.Length; k++)
            {
                if (random.Next(100) < share)
                {
                    row.Cells[k] = keys[k].Value && (keys[k].Leaf == Leaf.Whole || random.Next(4) == 0)
                        ? Cell.Of(random.Next(3) switch { 0 => [0x00], 1 => Short(new string('v', random.Next(64))), _ => Nested(random) })
                        : Typed(keys[k].Leaf, random);
                }
            }

            if (random.Next(3) == 0)
            {
                row.Left = [.. others.Where(_ => random.Next(2) == 0).Select(name => (name, Short(new string('l', random.Next(20)))))];
            }
        }

        Name(rows, keys, names, others, random);
        int repeats = Same(keys, rows, [[Rows], [1, 63, 64, 65, 300, Rows - 493], [3, 7, 8, 9, 257, Rows - 284], [.. Enumerable.Repeat(5, Rows / 5)]]);
        Assert.True(repeats > 200, $"{repeats} rows view the value of the row before");
    }

    /// <summary>
    /// Rows whose values take up to 255 bytes and one more, 65 535 and one more, 16 777 215 and one more, beside rows of a
    /// few bytes: each row writes its offsets in the bytes its own values need. The largest are each in a block of their own:
    /// the test holds several copies of a block, for which a 32-bit process has little room.
    /// </summary>
    [Theory]
    [InlineData(40, 254, 255, 256, 257, 65_534, 65_535, 65_536, 65_537, 60, 300, 20)]
    [InlineData(40, 65_536, 16_777_214, 300, 20)]
    [InlineData(40, 65_536, 16_777_215, 300, 20)]
    [InlineData(40, 65_536, 16_777_216, 300, 20)]
    [InlineData(40, 65_536, 16_777_217, 300, 20)]
    public void OffsetsTakeTheBytesTheirRowNeeds(params int[] totals)
    {
        Key[] keys = [new Key("a", Leaf.Int8, false), new Key("b", Leaf.Binary, false), new Key("c", Leaf.String, true), new Key("d", Leaf.Bool, false)];
        byte[] bytes = new byte[(1 << 24) + 64];
        new Random(9).NextBytes(bytes);
        List<Row> rows = [];
        foreach (int total in totals)
        {
            // Two bytes of the first key, five and the length of the second, three of the third, one of the fourth.
            Row row = new Row();
            row.Cells[0] = Typed(Leaf.Int8, new Random(total));
            row.Cells[1] = Cell.Text(bytes.AsSpan(0, total - 11).ToArray(), text: false);
            row.Cells[2] = Cell.Text("ab"u8.ToArray(), text: true);
            row.Cells[3] = Typed(Leaf.Bool, new Random(total));
            Assert.Equal(total, row.Cells.Values.Sum(static cell => cell.Written.Length));
            rows.Add(row);
        }

        Name(rows, keys, Names.Own, [], new Random(1));
        Same(keys, rows, [[rows.Count], [2, rows.Count - 2]]);
    }

    /// <summary>
    /// Rows of 255 keys, 256 and 300 beside rows of a few, each naming the keys it holds alone: a row of more than 255 keys
    /// counts them in four bytes, and one of more than 256 writes each id in two, whether it is one row of the block or all.
    /// </summary>
    [Theory]
    [InlineData(256, Names.Own)]
    [InlineData(256, Names.Shared)]
    [InlineData(300, Names.Own)]
    [InlineData(300, Names.Shared)]
    public void ARowOfHundredsOfKeysIsPutBack(int shredded, Names names)
    {
        Random random = new Random(shredded);
        Key[] keys = [.. Enumerable.Range(0, shredded).Select(static k => new Key($"k{k:D3}", k % 3 == 0 ? Leaf.Bool : Leaf.Int16, false))];
        List<Row> rows = [];
        for (int i = 0; i < 300; i++)
        {
            Row row = new Row();
            int held = i switch { 5 => 255, 6 => 256, 70 => shredded, _ => random.Next(12) };
            foreach (int k in Enumerable.Range(0, shredded).OrderBy(_ => random.Next()).Take(held))
            {
                row.Cells[k] = Typed(keys[k].Leaf, random);
            }

            rows.Add(row);
        }

        Name(rows, keys, names, [], random);
        Same(keys, rows, [[300], [64, 236]]);
    }

    /// <summary>What a row may hold that the standard refuses, or metadata that does not name what the row holds.</summary>
    public enum Fault
    {
        Unnamed,
        TypedAndValued,
        EmptyValue,
        DecimalPastItsWidth,
        LeftIsNoObject,
        LeftIsShredded,
        LeftIsUnordered,
        LeftIsCut,
        MetadataVersion,
        MetadataCut,
        NameBackwards,
        NameCut,
    }

    /// <summary>
    /// A block with one row the standard refuses, or two, is refused as its rows are one at a time: with what is wrong of the
    /// first, whichever of the two a pass over the keys meets first.
    /// </summary>
    [Fact]
    public void WhatIsWrongIsToldOfTheFirstRowThatIs()
    {
        Key[] keys =
        [
            new Key("b", Leaf.Int32, true), new Key("d", Leaf.DecimalStoredWide, false), new Key("f", Leaf.String, true), new Key("h", Leaf.Whole, true),
        ];
        Fault[] faults = Enum.GetValues<Fault>();
        HashSet<string> told = [];
        foreach (Fault first in faults)
        {
            foreach (Fault second in faults)
            {
                Random random = new Random(5);
                List<Row> rows = [];
                for (int i = 0; i < 90; i++)
                {
                    Row row = new Row();
                    row.Cells[0] = Typed(Leaf.Int32, random);
                    row.Cells[1] = Typed(Leaf.DecimalStoredWide, random);
                    row.Cells[2] = Typed(Leaf.String, random);
                    row.Cells[3] = Cell.Of(Short("whole"));
                    row.Left = [("e", Short("left")), ("i", Short($"{i}"))];
                    rows.Add(row);
                }

                Name(rows, keys, Names.Own, [], random);
                Break(rows[40], first);
                Break(rows[70], second);

                using ColumnFixture f = new ColumnFixture();
                int group = Build(f, keys, rows);
                Exception whole = Assert.ThrowsAny<VortexException>(() => Views(f.Arena, group, [90], out _));
                Exception alone = Assert.ThrowsAny<VortexException>(() => Views(f.Arena, group, [.. Enumerable.Repeat(1, 90)], out _));
                Assert.Equal(alone.GetType(), whole.GetType());
                Assert.True(alone.Message == whole.Message, $"{first} then {second}: told '{whole.Message}', a row at a time '{alone.Message}'");
                if (first == second)
                {
                    told.Add(whole.Message);
                }
            }
        }

        // Each fault is told by words of its own: the first row's was not taken for the second's.
        Assert.Equal(faults.Length, told.Count);
    }

    private enum Held
    {
        /// <summary>A typed object.</summary>
        Object,

        /// <summary>A value of its own in the value column.</summary>
        Whole,

        /// <summary>Neither, which reads as the variant null.</summary>
        Missing,

        /// <summary>A null group.</summary>
        Null,
    }

    private static void Break(Row row, Fault fault)
    {
        switch (fault)
        {
            case Fault.Unnamed:
                row.Metadata = Metadata(["b", "d", "e", "h", "i"], sorted: true, 1);
                break;
            case Fault.TypedAndValued:
                row.Cells[0] = row.Cells[0] with { Value = [0x00] };
                break;
            case Fault.EmptyValue:
                row.Cells[3] = Cell.Of([]);
                break;
            case Fault.DecimalPastItsWidth:
                byte[] stored = new byte[16];
                BinaryPrimitives.WriteInt128LittleEndian(stored, (Int128)int.MaxValue + 1);
                row.Cells[1] = row.Cells[1] with { Typed = stored };
                break;
            case Fault.LeftIsNoObject:
                row.Value = Short("no object");
                break;
            case Fault.LeftIsShredded:
                row.Value = Object([(3, Short("f, which is shredded"))]);
                break;
            case Fault.LeftIsUnordered:
                row.Value = Object([(5, Short("i")), (2, Short("e"))]);
                break;
            case Fault.LeftIsCut:
                row.Value = Object([(2, Short("e")), (5, Short("cut"))])[..^2];
                break;
            case Fault.MetadataVersion:
                row.Metadata[0] = (byte)((row.Metadata[0] & 0xF0) | 2);
                break;
            case Fault.MetadataCut:
                row.Metadata = row.Metadata[..4];
                break;
            case Fault.NameBackwards:
                // The first name starts 2^32 - 1 bytes in and ends at 0: one byte, as "b" takes, by a difference that wraps.
                row.Metadata = Metadata(row.Names, sorted: true, 4);
                BinaryPrimitives.WriteUInt32LittleEndian(row.Metadata.AsSpan(5), uint.MaxValue);
                BinaryPrimitives.WriteUInt32LittleEndian(row.Metadata.AsSpan(9), 0);
                break;
            default:
                // The strings' last offset past the strings, of the name of "i", which only the row's value holds.
                row.Metadata = row.Metadata[..^1];
                break;
        }
    }

    /// <summary>
    /// The rows of <paramref name="keys"/> built and put back in slices of each of <paramref name="cuts"/>: every row's value
    /// is its object, and the objects lie one after the other, one a row that does not view the row before's. How many do.
    /// </summary>
    private static int Same(Key[] keys, List<Row> rows, int[][] cuts)
    {
        using ColumnFixture f = new ColumnFixture();
        int group = Build(f, keys, rows);
        byte[][] expected = [.. rows.Select(row => Expected(row, keys))];
        int viewed = 0;
        foreach (int[] cut in cuts)
        {
            Assert.Equal(rows.Count, cut.Sum());
            byte[] views = Views(f.Arena, group, cut, out byte[] data);
            int at = 0;

            // The bytes of the objects their views hold since the last that lies in the data: each is written there too, but
            // for one that repeats the row before.
            int held = 0;
            for (int row = 0; row < rows.Count; row++)
            {
                ReadOnlySpan<byte> view = views.AsSpan(row * ViewSize, ViewSize);
                int length = BinaryPrimitives.ReadInt32LittleEndian(view);
                Assert.True(expected[row].Length == length, $"row {row} of slices of {cut[0]}: {length} bytes for {expected[row].Length}");
                if (length > InlineBytes && rows[row].Held == Held.Object)
                {
                    int buffer = BinaryPrimitives.ReadInt32LittleEndian(view[8..]);
                    int offset = BinaryPrimitives.ReadInt32LittleEndian(view[12..]);
                    Assert.Equal(1, buffer);
                    Assert.True(view[4..8].SequenceEqual(expected[row].AsSpan(0, 4)), $"row {row}: the prefix of its view");
                    bool repeats = row > 0 && view.SequenceEqual(views.AsSpan((row - 1) * ViewSize, ViewSize));
                    viewed += repeats ? 1 : 0;
                    Assert.True(repeats || (offset >= at && offset <= at + held), $"row {row} lies at {offset}, not at {at} where the row before ends");
                    Assert.True(
                        data.AsSpan(offset, length).SequenceEqual(expected[row]),
                        $"row {row} of slices of {cut[0]}: {Hex(data.AsSpan(offset, length))} for {Hex(expected[row])}");
                    at = offset + length;
                    held = 0;
                }
                else
                {
                    if (length <= InlineBytes)
                    {
                        Assert.True(view[4..(4 + length)].SequenceEqual(expected[row]), $"row {row}: {Hex(view)} for {Hex(expected[row])}");
                        Assert.False(view[(4 + length)..].ContainsAnyExcept((byte)0), $"row {row}: a view padded with zeros");
                    }

                    held += rows[row].Held == Held.Object ? length : 0;
                }
            }

            Assert.InRange(data.Length, at, at + held);
        }

        return viewed;
    }

    private static string Hex(ReadOnlySpan<byte> bytes) => bytes.Length > 200 ? $"{Convert.ToHexString(bytes[..200])}... ({bytes.Length} bytes)" : Convert.ToHexString(bytes);

    /// <summary>The views of the group's rows put back in slices of <paramref name="cut"/> rows, over the bytes of <paramref name="data"/>.</summary>
    private static byte[] Views(CanonicalArena arena, int group, int[] cut, out byte[] data)
    {
        ShreddedVariant plan = ShreddedVariant.Compile(VortexTypes.FromDType(arena.GetNode(group).DType), new DTypeArena());
        byte[] views = new byte[cut.Sum() * ViewSize];
        plan.BeginSlices();
        try
        {
            for (int s = 0, at = 0; s < cut.Length; at += cut[s], s++)
            {
                plan.WriteSlice(arena, CanonicalSlice.SliceAcross(arena, arena, group, at, cut[s]), views.AsSpan(at * ViewSize, cut[s] * ViewSize));
            }

            CanonicalArena into = new CanonicalArena();
            VortexBuffer copied = into.AllocateUninitialized(views.Length, 64, out Span<byte> target);
            views.CopyTo(target);
            ReadOnlySpan<VortexBuffer> buffers = into.GetNode(plan.CompleteSlices(into, views.Length / ViewSize, copied, [])).DataBuffers;
            data = buffers.Length == 0 ? [] : buffers[0].Span.ToArray();
            into.Reset();
            return views;
        }
        finally
        {
            plan.EndSlices();
        }
    }

    /// <summary>The value of <paramref name="row"/>: its object's keys in the order of their names, those of its value among them.</summary>
    private static byte[] Expected(Row row, Key[] keys)
    {
        if (row.Held != Held.Object)
        {
            return row.Held switch { Held.Null => [], Held.Missing => [0x00], _ => row.Value! };
        }

        List<(string Name, byte[] Value)> fields = [.. row.Cells.Select(cell => (keys[cell.Key].Name, cell.Value.Written)), .. row.Left];
        fields.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));
        return Object([.. fields.Select(field => (Array.IndexOf(row.Names, field.Name), field.Value))]);
    }

    /// <summary>An object of the fields <paramref name="fields"/>, as they come.</summary>
    private static byte[] Object((int Id, byte[] Value)[] fields)
    {
        int idWidth = Width(fields.Select(static field => field.Id).DefaultIfEmpty().Max());
        int size = fields.Sum(static field => field.Value.Length);
        int offsetWidth = Width(size);
        bool large = fields.Length > 255;
        List<byte> bytes = new List<byte>(size + (fields.Length * 8) + 16)
        {
            (byte)(2 | ((offsetWidth - 1) << 2) | ((idWidth - 1) << 4) | (large ? 0x40 : 0)),
        };
        Put(bytes, fields.Length, large ? 4 : 1);
        foreach ((int id, _) in fields)
        {
            Assert.True(id >= 0, "a row's metadata names its keys");
            Put(bytes, id, idWidth);
        }

        int offset = 0;
        foreach ((_, byte[] value) in fields)
        {
            Put(bytes, offset, offsetWidth);
            offset += value.Length;
        }

        Put(bytes, offset, offsetWidth);
        foreach ((_, byte[] value) in fields)
        {
            bytes.AddRange(value);
        }

        return [.. bytes];
    }

    private static int Width(int value) => value < 1 << 8 ? 1 : value < 1 << 16 ? 2 : value < 1 << 24 ? 3 : 4;

    private static void Put(List<byte> bytes, int value, int width)
    {
        for (int i = 0; i < width; i++)
        {
            bytes.Add((byte)(value >> (8 * i)));
        }
    }

    private static byte[] Short(string text)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        Assert.True(bytes.Length < 64);
        return [(byte)((bytes.Length << 2) | 1), .. bytes];
    }

    /// <summary>An array of a few booleans, as a key's value may be.</summary>
    private static byte[] Nested(Random random)
    {
        byte count = (byte)random.Next(5);
        return [0x03, count, .. Enumerable.Range(0, count + 1).Select(static i => (byte)i), .. Enumerable.Range(0, count).Select(_ => (byte)(4 + (4 * random.Next(2))))];
    }

    /// <summary>A value of the typed column <paramref name="leaf"/>: as the column stores it, and as an object holds it.</summary>
    private static Cell Typed(Leaf leaf, Random random)
    {
        byte[] number = new byte[16];
        random.NextBytes(number);
        long small = random.Next(-99, 100);
        switch (leaf)
        {
            case Leaf.Bool:
                bool set = random.Next(2) == 0;
                return new Cell([set ? (byte)1 : (byte)0], null, [(byte)(set ? 1 << 2 : 2 << 2)]);
            case Leaf.Int8:
                return Cell.Number(3, number[..1]);
            case Leaf.Int16:
                return Cell.Number(4, number[..2]);
            case Leaf.Int32:
                return Cell.Number(5, number[..4]);
            case Leaf.Int64:
                return Cell.Number(6, number[..8]);
            case Leaf.Float:
                return Cell.Number(14, number[..4]);
            case Leaf.Double:
                return Cell.Number(7, number[..8]);
            case Leaf.Date:
                return Cell.Number(11, number[..4]);
            case Leaf.Time:
                return Cell.Number(17, number[..8]);
            case Leaf.TimestampUtc:
                return Cell.Number(12, number[..8]);
            case Leaf.Timestamp:
                return Cell.Number(13, number[..8]);
            case Leaf.NanosecondsUtc:
                return Cell.Number(18, number[..8]);
            case Leaf.Nanoseconds:
                return Cell.Number(19, number[..8]);
            case Leaf.Uuid:
                return Cell.Number(20, number);
            case Leaf.DecimalOfOneByte:
                return new Cell([(byte)(sbyte)small], null, [8 << 2, 1, .. Little(small, 4)]);
            case Leaf.DecimalOfFourBytes:
                return new Cell(Little(small * 1_000_003, 4), null, [8 << 2, 2, .. Little(small * 1_000_003, 4)]);
            case Leaf.DecimalOfEightBytes:
                return new Cell(Little(small * 1_000_000_007, 8), null, [9 << 2, 3, .. Little(small * 1_000_000_007, 8)]);
            case Leaf.DecimalOfSixteenBytes:
                return new Cell(number, null, [10 << 2, 4, .. number]);
            case Leaf.DecimalStoredWide:
                return new Cell(Little(small * 77_777, 16), null, [8 << 2, 2, .. Little(small * 77_777, 4)]);
            case Leaf.String:
                int[] lengths = [0, 1, 2, 3, 4, 7, 8, 9, 11, 12, 13, 40, 62, 63, 64, 65, 300];
                return Cell.Text(Encoding.ASCII.GetBytes(string.Concat(Enumerable.Range(0, lengths[random.Next(lengths.Length)]).Select(_ => (char)('a' + random.Next(26))))), text: true);
            default:
                return Cell.Text(number[..random.Next(17)], text: false);
        }
    }

    private static byte[] Little(Int128 value, int width)
    {
        byte[] bytes = new byte[16];
        BinaryPrimitives.WriteInt128LittleEndian(bytes, value);
        return bytes[..width];
    }

    /// <summary>Gives each row its metadata, and the names in the order it holds them.</summary>
    private static void Name(List<Row> rows, Key[] keys, Names names, string[] others, Random random)
    {
        string[] every = [.. keys.Select(static key => key.Name).Concat(others).Order(StringComparer.Ordinal)];
        byte[] shared = Metadata(every, sorted: true, every.Sum(static name => name.Length) > 255 || every.Length > 255 ? 2 : 1);
        foreach (Row row in rows.Distinct())
        {
            if (names == Names.Shared)
            {
                (row.Names, row.Metadata) = (every, shared);
                continue;
            }

            IEnumerable<string> held = row.Cells.Keys.Select(k => keys[k].Name).Concat(row.Left.Select(static left => left.Name));
            if (names == Names.OwnAndOthers)
            {
                held = held.Concat(every.Where(_ => random.Next(4) == 0)).Concat(["c-of no column", "y-of no column"]).Distinct();
            }

            row.Names = names == Names.Unsorted ? [.. held.OrderBy(_ => random.Next())] : [.. held.Order(StringComparer.Ordinal)];
            int width = names == Names.OwnAndOthers || row.Names.Sum(static name => name.Length) > 255 || row.Names.Length > 255 ? 2 : 1;
            row.Metadata = Metadata(row.Names, names != Names.Unsorted, width);
        }
    }

    private static byte[] Metadata(string[] names, bool sorted, int width)
    {
        List<byte> bytes = [(byte)(1 | (sorted ? 0x10 : 0) | ((width - 1) << 6))];
        Put(bytes, names.Length, width);
        int offset = 0;
        foreach (string name in names)
        {
            Put(bytes, offset, width);
            offset += name.Length;
        }

        Put(bytes, offset, width);
        foreach (string name in names)
        {
            bytes.AddRange(Encoding.ASCII.GetBytes(name));
        }

        return [.. bytes];
    }

    /// <summary>The group of <paramref name="rows"/>: their metadata, their values, and a typed object of a group a key, in no order.</summary>
    private static int Build(ColumnFixture f, Key[] keys, List<Row> rows)
    {
        int count = rows.Count;
        int metadata = BytesNode(f, [.. rows.Select(static row => row.Metadata)], Nullability.NonNullable, DTypeKind.Binary);
        byte[]?[] whole = [.. rows.Select(static row => row.Held == Held.Null ? null : row.Value ?? (row.Left.Length > 0 ? Left(row) : null))];
        int value = BytesNode(f, whole, Nullability.Nullable, DTypeKind.Binary);
        int[] order = [.. Enumerable.Range(0, keys.Length).Reverse()];
        int[] columns = new int[keys.Length];
        for (int c = 0; c < keys.Length; c++)
        {
            int k = order[c];
            Key key = keys[k];
            Cell?[] cells = [.. rows.Select(row => row.Held == Held.Object ? row.Cells.GetValueOrDefault(k) : null)];
            List<string> names = [];
            List<int> parts = [];
            if (key.Value)
            {
                names.Add("value");
                parts.Add(BytesNode(f, [.. cells.Select(static cell => cell?.Value)], Nullability.Nullable, DTypeKind.Binary));
            }

            if (key.Leaf != Leaf.Whole)
            {
                names.Add("typed_value");
                parts.Add(Column(f, key.Leaf, [.. cells.Select(static cell => cell?.Typed)], c % 8));
            }

            // A key a row lacks: its group null in some columns, valid over two nulls in the others.
            bool grouped = c % 2 == 0;
            Validity validity = grouped ? f.BitmapValidity([.. cells.Select(static cell => cell is not null)], (c + 3) % 8) : Validity.NonNullable;
            columns[c] = f.Arena.AddStruct(
                f.Types.Struct([.. names], [.. parts.Select(part => f.Arena.GetNode(part).DType)], grouped ? Nullability.Nullable : Nullability.NonNullable),
                count, validity, [.. parts]);
        }

        int typed = f.Arena.AddStruct(
            f.Types.Struct([.. order.Select(k => keys[k].Name)], [.. columns.Select(column => f.Arena.GetNode(column).DType)], Nullability.Nullable),
            count, f.BitmapValidity([.. rows.Select(static row => row.Held == Held.Object)], 5), columns);
        return f.Arena.AddStruct(
            f.Types.Struct(["metadata", "value", "typed_value"], [f.Arena.GetNode(metadata).DType, f.Arena.GetNode(value).DType, f.Arena.GetNode(typed).DType], Nullability.Nullable),
            count, f.BitmapValidity([.. rows.Select(static row => row.Held != Held.Null)], 2), [metadata, value, typed]);
    }

    private static byte[] Left(Row row) =>
        Object([.. row.Left.OrderBy(static left => left.Name, StringComparer.Ordinal).Select(left => (Array.IndexOf(row.Names, left.Name), left.Value))]);

    /// <summary>A column of texts or bytes, one value's bytes laid once however many rows hold it: two rows that repeat have equal views.</summary>
    private static int BytesNode(ColumnFixture f, byte[]?[] values, Nullability nullability, DTypeKind kind)
    {
        byte[] views = new byte[values.Length * ViewSize];
        Dictionary<byte[], int> laid = new(ReferenceEqualityComparer.Instance);
        int end = 0;
        for (int row = 0; row < values.Length; row++)
        {
            if (values[row] is not { } value)
            {
                continue;
            }

            Span<byte> view = views.AsSpan(row * ViewSize, ViewSize);
            BinaryPrimitives.WriteInt32LittleEndian(view, value.Length);
            value.AsSpan(0, Math.Min(value.Length, value.Length <= InlineBytes ? InlineBytes : 4)).CopyTo(view[4..]);
            if (value.Length > InlineBytes)
            {
                if (!laid.TryGetValue(value, out int offset))
                {
                    laid.Add(value, offset = end);
                    end += value.Length;
                }

                BinaryPrimitives.WriteInt32LittleEndian(view[12..], offset);
            }
        }

        byte[] heap = new byte[end];
        foreach ((byte[] value, int offset) in laid)
        {
            value.CopyTo(heap, offset);
        }

        DType dtype = kind == DTypeKind.Utf8 ? f.Types.Utf8(nullability) : f.Types.Binary(nullability);
        Validity validity = nullability == Nullability.NonNullable ? Validity.NonNullable : f.BitmapValidity([.. values.Select(static value => value is not null)], values.Length % 8);
        return f.Arena.AddVarBinView(dtype, values.Length, validity, f.Bytes(views), [f.Bytes(heap)]);
    }

    /// <summary>The typed column <paramref name="leaf"/> of the values <paramref name="stored"/>, a null one's bytes not zero.</summary>
    private static int Column(ColumnFixture f, Leaf leaf, byte[]?[] stored, int bitOffset)
    {
        int count = stored.Length;
        if (leaf is Leaf.String or Leaf.Binary)
        {
            return BytesNode(f, stored, Nullability.Nullable, leaf == Leaf.String ? DTypeKind.Utf8 : DTypeKind.Binary);
        }

        Validity validity = f.BitmapValidity([.. stored.Select(static value => value is not null)], bitOffset);
        if (leaf == Leaf.Bool)
        {
            return f.Arena.AddBool(f.Types.Bool(Nullability.Nullable), count, validity, f.Bitmap([.. stored.Select(static value => value is null || value[0] != 0)], 7 - bitOffset), 7 - bitOffset);
        }

        int width = stored.FirstOrDefault(static value => value is not null)?.Length ?? 1;
        PType ptype = leaf switch
        {
            Leaf.Int8 => PType.I8,
            Leaf.Int16 => PType.I16,
            Leaf.Int32 or Leaf.Date => PType.I32,
            Leaf.Float => PType.F32,
            Leaf.Double => PType.F64,
            _ => PType.I64,
        };
        (byte precision, sbyte scale, DecimalStorageType storage) = leaf switch
        {
            Leaf.DecimalOfOneByte => ((byte)2, (sbyte)1, DecimalStorageType.I8),
            Leaf.DecimalOfFourBytes => ((byte)9, (sbyte)2, DecimalStorageType.I32),
            Leaf.DecimalOfEightBytes => ((byte)18, (sbyte)3, DecimalStorageType.I64),
            Leaf.DecimalOfSixteenBytes => ((byte)38, (sbyte)4, DecimalStorageType.I128),
            Leaf.DecimalStoredWide => ((byte)9, (sbyte)2, DecimalStorageType.I128),
            _ => default,
        };
        width = precision > 0 ? DecimalStorage.ByteWidth(storage) : leaf == Leaf.Uuid ? 16 : ptype.ByteWidth();
        byte[] bytes = new byte[count * width];
        bytes.AsSpan().Fill(0xA5);
        for (int row = 0; row < count; row++)
        {
            stored[row]?.CopyTo(bytes, row * width);
        }

        VortexBuffer values = f.Bytes(bytes);
        if (precision > 0)
        {
            return f.Arena.AddDecimal(f.Types.Decimal(precision, scale, Nullability.Nullable), count, validity, storage, precision, scale, values);
        }

        if (leaf == Leaf.Uuid)
        {
            DType u8 = f.Types.Primitive(PType.U8, Nullability.NonNullable);
            DType list = f.Types.FixedSizeList(u8, 16, Nullability.Nullable);
            int elements = f.Arena.AddPrimitive(u8, bytes.Length, Validity.NonNullable, PType.U8, values);
            return f.Arena.AddExtension(f.Types.Extension("vortex.uuid", list, default), count, f.Arena.AddFixedSizeList(list, count, validity, elements, 16));
        }

        DType primitive = f.Types.Primitive(ptype, Nullability.Nullable);
        int node = f.Arena.AddPrimitive(primitive, count, validity, ptype, values);
        byte[] zone = [3, 0, .. "UTC"u8];
        return leaf switch
        {
            Leaf.Date => f.Arena.AddExtension(f.Types.Extension("vortex.date", primitive, [(byte)VortexTimeUnit.Days]), count, node),
            Leaf.Time => f.Arena.AddExtension(f.Types.Extension("vortex.time", primitive, [(byte)VortexTimeUnit.Microseconds]), count, node),
            Leaf.Timestamp => f.Arena.AddExtension(f.Types.Extension("vortex.timestamp", primitive, [(byte)VortexTimeUnit.Microseconds, 0, 0]), count, node),
            Leaf.TimestampUtc => f.Arena.AddExtension(f.Types.Extension("vortex.timestamp", primitive, [(byte)VortexTimeUnit.Microseconds, .. zone]), count, node),
            Leaf.Nanoseconds => f.Arena.AddExtension(f.Types.Extension("vortex.timestamp", primitive, [(byte)VortexTimeUnit.Nanoseconds, 0, 0]), count, node),
            Leaf.NanosecondsUtc => f.Arena.AddExtension(f.Types.Extension("vortex.timestamp", primitive, [(byte)VortexTimeUnit.Nanoseconds, .. zone]), count, node),
            _ => node,
        };
    }

    /// <summary>A shredded key: its typed column and whether its group has a value column.</summary>
    private sealed record Key(string Name, Leaf Leaf, bool Value);

    /// <summary>What a row holds of a key: its typed value as its column stores it, or its value, and the bytes an object holds of it.</summary>
    private sealed record Cell(byte[]? Typed, byte[]? Value, byte[] Written)
    {
        internal static Cell Of(byte[] value) => new Cell(null, value, value);

        internal static Cell Number(int type, byte[] stored) => new Cell(stored, null, [(byte)(type << 2), .. stored]);

        internal static Cell Text(byte[] stored, bool text) => new Cell(
            stored, null, text && stored.Length < 64 ? [(byte)((stored.Length << 2) | 1), .. stored] : [(byte)((text ? 16 : 15) << 2), .. Little(stored.Length, 4), .. stored]);
    }

    private sealed class Row
    {
        internal Held Held;

        /// <summary>The keys held, by their index.</summary>
        internal readonly Dictionary<int, Cell> Cells = [];

        /// <summary>The keys its value holds beside them.</summary>
        internal (string Name, byte[] Value)[] Left = [];

        /// <summary>The value column's bytes, those of <see cref="Left"/> when null.</summary>
        internal byte[]? Value;

        internal string[] Names = [];
        internal byte[] Metadata = [];
    }
}
