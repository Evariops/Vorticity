// Rows of one metadata and of the same fields, which a shredding takes a key after the other (ObjectGroup.TakeRun), over
// encodings the writer of this repository does not lay out: a field's value at the very end of its object, offsets and ids
// of any width, values out of their fields' order, a key held twice.
//
// THE ORACLE IS THE SAME ROWS TAKEN ONE BY ONE: a part of one row has no row beside it to be taken with. The two write the
// same blob and count the same keys block by block, and the file reads back the rows.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Vorticity.Arrays;
using Vorticity.Scanning;
using Vorticity.Serialization.FlatBuffers;
using Vorticity.Types.Variants;
using Vorticity.Writing;
using Xunit;

namespace Vorticity.Tests.Types.Variants;

public sealed partial class ShreddedVariantWriteTests
{
    private static readonly VariantClass[] Classes = [VariantClass.Integer, VariantClass.Double, VariantClass.String, VariantClass.Boolean];

    /// <summary>
    /// Runs as long as the rows taken together, one less, one more, and shorter than those worth it: every key of every row,
    /// a last value of one byte at the end of its object among them.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(64)]
    [InlineData(65)]
    [InlineData(255)]
    [InlineData(256)]
    [InlineData(257)]
    [InlineData(600)]
    public async Task ARunOfRowsAlikeIsTakenAsItsRowsOneByOne(int rows)
    {
        byte[] metadata = Names("a", "b", "c", "d", "e");
        Variant[] values = [.. Enumerable.Range(0, rows).Select(i => new Variant(metadata, Fields(
            [0, 1, 2, 3, 4], [Whole(i * 1_000_003L, 8), Text($"t{i}"), Real(i / 7.0), Truth(i % 3 == 0), Whole((i % 200) - 100, 1)])))];
        await AssertTogetherAsync(values, VariantShredding.Object(
            ("a", VariantShredding.Primitive(VariantClass.Integer)),
            ("b", VariantShredding.Primitive(VariantClass.String)),
            ("c", VariantShredding.Primitive(VariantClass.Double)),
            ("d", VariantShredding.Primitive(VariantClass.Boolean)),
            ("e", VariantShredding.Primitive(VariantClass.Integer))));
    }

    /// <summary>
    /// Every scalar the encoding defines, alone in its object and so with no byte after it, then between two others, under a
    /// key of each class: integers of the four widths at their bounds, decimals of the three, dates, times, texts of each
    /// length about the short form's most and about what is copied at once, some in the long form the short would hold.
    /// </summary>
    [Fact]
    public async Task EveryScalarIsTakenUnderAKeyOfEveryClass()
    {
        List<byte[]> scalars = [[0x00], Truth(true), Truth(false), Real(0.0), Real(-0.0), Real(double.NaN), Real(double.MaxValue)];
        foreach (int width in new[] { 1, 2, 4, 8 })
        {
            long most = width == 8 ? long.MaxValue : (1L << ((8 * width) - 1)) - 1;
            scalars.AddRange([Whole(0, width), Whole(-1, width), Whole(most, width), Whole(-most - 1, width)]);
        }

        scalars.Add(Primitive(8, [2, .. BitConverter.GetBytes(12345)]));
        scalars.Add(Primitive(9, [3, .. BitConverter.GetBytes(-9_876_543_210L)]));
        scalars.Add(Primitive(10, [0, .. BitConverter.GetBytes(Int128.MaxValue / 1_000)]));
        scalars.Add(Primitive(11, BitConverter.GetBytes(20_000)));
        scalars.AddRange(new[] { 12, 13, 17, 18, 19 }.Select(static type => Primitive(type, BitConverter.GetBytes(1_700_000_000_000L))));
        scalars.Add(Primitive(14, BitConverter.GetBytes(1.5f)));
        scalars.Add(Primitive(15, [3, 0, 0, 0, 7, 8, 9]));
        scalars.Add(Primitive(20, Guid.NewGuid().ToByteArray()));
        foreach (int length in new[] { 0, 1, 11, 12, 13, 15, 16, 17, 31, 32, 33, 62, 63, 64, 65, 300 })
        {
            string text = new string((char)('a' + (length % 26)), length);
            scalars.Add(LongText(text));
            if (length < 64)
            {
                scalars.Add(Text(text));
            }
        }

        // Texts the short form would hold in the long one, once a run is under way: a shredding that takes them says it cannot
        // put them back so.
        byte[] metadata = Names("a", "b", "c");
        await AssertTogetherAsync(
            [.. Enumerable.Range(0, 40).Select(i => new Variant(metadata, Fields([1], [i < 20 ? Text($"text {i}") : LongText($"text {i}")])))],
            VariantShredding.Object(("b", VariantShredding.Primitive(VariantClass.String))));
        foreach (VariantClass @class in Classes)
        {
            VariantShredding plan = VariantShredding.Object(("b", VariantShredding.Primitive(@class)));
            VariantShredding all = VariantShredding.Object(
                ("a", VariantShredding.Primitive(@class)), ("b", VariantShredding.Primitive(@class)), ("c", VariantShredding.Primitive(@class)));

            // A scalar a run, so that one of the class is typed whole and any other met at a run's first row; then one a row.
            await AssertTogetherAsync([.. scalars.SelectMany(value => Enumerable.Range(0, 5).Select(_ => new Variant(metadata, Fields([1], [value]))))], plan);
            await AssertTogetherAsync([.. Enumerable.Range(0, 3 * scalars.Count).Select(i => new Variant(metadata, Fields([1], [scalars[i * 7 % scalars.Count]])))], plan);
            await AssertTogetherAsync(
                [.. Enumerable.Range(0, 3 * scalars.Count).Select(i => new Variant(metadata, Fields(
                    [0, 1, 2], [scalars[i % scalars.Count], scalars[i * 5 % scalars.Count], scalars[i * 11 % scalars.Count]])))],
                all);
        }
    }

    /// <summary>
    /// Values wherever their offsets say: ids and offsets of one to four bytes, a count of one or four, the values in their
    /// fields' order or against it, bytes nobody names between them, an object nested in the first field.
    /// </summary>
    [Fact]
    public async Task OffsetsAndIdsOfEveryWidthAreReadWhereTheyLie()
    {
        byte[] metadata = Names("a", "b", "c", "id");
        VariantShredding plan = VariantShredding.Object(
            ("a", VariantShredding.Object(("id", VariantShredding.Primitive(VariantClass.Integer)))),
            ("b", VariantShredding.Primitive(VariantClass.String)),
            ("c", VariantShredding.Primitive(VariantClass.Integer)));
        List<Variant> rows = [];
        for (int idWidth = 1; idWidth <= 4; idWidth++)
        {
            for (int offsetWidth = 1; offsetWidth <= 4; offsetWidth++)
            {
                foreach ((bool large, bool backwards, int apart) in new[] { (false, false, 0), (true, false, 0), (false, true, 0), (true, true, 2) })
                {
                    for (int i = 0; i < 6; i++)
                    {
                        byte[] nested = Fields([3], [Whole(i, 2)], idWidth, offsetWidth, large, backwards, apart);
                        rows.Add(new Variant(metadata, Fields([0, 1, 2], [nested, Text($"b{rows.Count}"), Whole(i, 1)], idWidth, offsetWidth, large, backwards, apart)));
                    }
                }
            }
        }

        // One field, its count in four bytes.
        rows.AddRange(Enumerable.Range(0, 6).Select(i => new Variant(metadata, Fields([2], [Whole(i, 2)], large: true))));

        // Offsets that need their width: a text of seventy thousand bytes before the values.
        rows.AddRange(Enumerable.Range(0, 6).Select(i => new Variant(metadata, Fields([1, 2], [LongText(new string('x', 70_000 + i)), Whole(i, 4)], offsetWidth: 3))));
        await AssertTogetherAsync([.. rows], plan);
    }

    /// <summary>
    /// What ends a run of rows alike, wherever it falls: a field missing, a field more, fields in another order, a key held
    /// twice, an object of no field, a value that is no object, a null row, another metadata of the same keys and one of
    /// others, a row that repeats the one before it, once or many times.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(30)]
    [InlineData(255)]
    [InlineData(256)]
    [InlineData(259)]
    public async Task WhateverEndsARunIsTakenInItsPlace(int before)
    {
        byte[] metadata = Names("a", "b", "c", "kept");
        byte[] other = Names("c", "b", "a", "kept");
        byte[] stranger = Names("x", "b");
        VariantShredding plan = VariantShredding.Object(
            ("a", VariantShredding.Primitive(VariantClass.Integer)),
            ("b", VariantShredding.Object(("a", VariantShredding.Primitive(VariantClass.String)), ("c", VariantShredding.Primitive(VariantClass.Integer)))),
            ("c", VariantShredding.Primitive(VariantClass.String)));
        Variant Alike(int i) => new Variant(metadata, Fields([0, 1, 2, 3], [Whole(i, 4), Fields([0, 2], [Text($"n{i}"), Whole(-i, 2)]), Text($"c{i}"), Whole(i % 7, 1)]));
        (string Name, Variant[] Rows)[] ends =
        [
            ("missing", [new Variant(metadata, Fields([0, 2, 3], [Whole(1, 1), Text("m"), Whole(1, 1)]))]),
            ("missing in the nested", [new Variant(metadata, Fields([0, 1, 2, 3], [Whole(1, 1), Fields([2], [Whole(5, 1)]), Text("m"), Whole(1, 1)]))]),
            ("another order", [new Variant(metadata, Fields([3, 2, 1, 0], [Whole(1, 1), Text("o"), Fields([2, 0], [Whole(5, 1), Text("r")]), Whole(9, 8)]))]),
            ("no field", [new Variant(metadata, Fields([], []))]),
            ("no field in the nested", [new Variant(metadata, Fields([1], [Fields([], [])]))]),
            ("no object", [new Variant(metadata, Whole(7, 4)), new Variant(metadata, Text("text"))]),
            ("no object in the nested", [new Variant(metadata, Fields([0, 1, 2, 3], [Whole(1, 1), Text("b"), Text("m"), Whole(1, 1)]))]),
            ("variant null", [new Variant(metadata, [0x00]), Variant.Null]),
            ("another metadata", [new Variant(other, Fields([0, 1, 2], [Text("c"), Fields([0], [Whole(3, 1)]), Whole(1, 1)]))]),
            ("stranger", [new Variant(stranger, Fields([0, 1], [Whole(1, 1), Whole(2, 1)]))]),
            ("repeated once", [Alike(before - 1)]),
            ("repeated", [.. Enumerable.Repeat(Alike(before - 1), 9)]),
        ];
        foreach ((_, Variant[] end) in ends)
        {
            await AssertTogetherAsync([.. Enumerable.Range(0, before).Select(Alike), .. end, .. Enumerable.Range(before, 20).Select(Alike)], plan);
        }

        // All of them in turn; and a key held twice, which keeps its first and does not read back as it was written.
        await AssertTogetherAsync([.. ends.SelectMany(end => Enumerable.Range(0, before).Select(Alike).Concat(end.Rows))], plan);
        Variant twice = new Variant(metadata, Fields([0, 0, 2], [Whole(1, 1), Whole(2, 1), Text("t")]));
        await AssertTogetherAsync([.. Enumerable.Range(0, before).Select(Alike), .. Enumerable.Repeat(twice, 3), .. Enumerable.Range(0, 9).Select(Alike)], plan, readsBack: false);
        await AssertTogetherAsync(
            [.. Enumerable.Range(0, before + 5).Select(i => new Variant(metadata, Fields([0, 2, 0], [Whole(i, 1), Text($"{i}"), Whole(2, 2)])))], plan, readsBack: false);
    }

    /// <summary>
    /// A malformed row in the middle of a run of rows of the same fields is refused as it is alone, in the same words: an
    /// offset past the values, a value of each class cut short at the end of its object, a text longer than what is left, ids
    /// the dictionary does not hold, an object cut short.
    /// </summary>
    [Fact]
    public async Task AMalformedRowOfARunIsRefusedAsItIsAlone()
    {
        byte[] metadata = Names("a", "b", "c");
        VariantShredding plan = VariantShredding.Object(
            ("a", VariantShredding.Primitive(VariantClass.Integer)),
            ("b", VariantShredding.Primitive(VariantClass.String)),
            ("c", VariantShredding.Primitive(VariantClass.Double)));
        byte[] past = Fields([0, 1], [Whole(1, 4), Text("good")]);
        past[5] = 0x7F;
        (string Name, int Field, Func<int, byte[]> Value, int Rows)[] cases =
        [
            ("an offset past the values", 1, _ => past, 1),
            ("an integer cut short", 0, _ => Fields([0], [Whole(1, 8)[..4]]), 1),
            ("a short integer cut short", 0, _ => Fields([0], [Whole(1, 1)[..1]]), 1),
            ("a text cut short", 1, _ => Fields([0, 1], [Whole(1, 4), Text("short")[..2]]), 1),
            ("a long text cut short", 1, _ => Fields([0, 1], [Whole(1, 4), LongText(new string('l', 70))[..^1]]), 1),
            ("a long text without its length", 1, _ => Fields([0, 1], [Whole(1, 4), LongText(string.Empty)[..4]]), 1),
            ("a double cut short", 2, _ => Fields([2], [Real(1)[..8]]), 1),
            ("a value of no byte", 1, _ => Fields([0, 1], [Whole(1, 4), []]), 1),
            ("a type of none", 0, _ => Fields([0], [Primitive(30, [])]), 1),
            ("ids of no key", 1, i => Fields([0, 9], [Whole(i, 4), Text("good")]), 8),
            ("an object cut short", 1, _ => Fields([0, 1], [Whole(1, 4), Text("good")])[..^1], 1),
        ];
        foreach ((string name, int field, Func<int, byte[]> value, int malformed) in cases)
        {
            byte[] Good(int i) => field switch
            {
                0 => Fields([0], [Whole(i, 8)]),
                1 => Fields([0, 1], [Whole(i, 4), Text($"row{i}")]),
                _ => Fields([2], [Real(i)]),
            };
            Variant[] run = [.. Enumerable.Range(0, 40).Select(i => new Variant(metadata, i >= 12 && i < 12 + malformed ? value(i) : Good(i)))];
            string path = await WriteAsync([.. run.Select(static (row, i) => new Doc(i, row, null))], null, 1, blockRows: run.Length);
            try
            {
                await using VortexFile file = await VortexFile.OpenAsync(path, Ct);
                await foreach (RecordBatch batch in file.Scan<Doc>().ToBatchesAsync(Ct))
                {
                    using (batch)
                    {
                        int column = file.DType.IndexOfField(nameof(Doc.Attributes));
                        Exception? alone = Record.Exception(() => TakeInParts(batch, column, plan, new CanonicalArena(), null, part: 1));
                        Exception? together = Record.Exception(() => TakeInParts(batch, column, plan, new CanonicalArena(), null, batch.RowCount));
                        Assert.NotNull(alone);
                        Assert.True(alone.GetType() == together?.GetType() && alone.Message == together.Message, $"{name}: {together} for {alone}");
                    }
                }
            }
            finally
            {
                System.IO.File.Delete(path);
            }
        }
    }

    /// <summary>
    /// Takes <paramref name="rows"/> under <paramref name="plan"/>, whole and one row a part, counting blocks of 256 rows or
    /// none: the same blob, the same counts. Then writes them so and, but for <paramref name="readsBack"/>, reads them back.
    /// </summary>
    private static async Task AssertTogetherAsync(Variant[] rows, VariantShredding plan, bool readsBack = true)
    {
        Doc[] docs = [.. rows.Select(static (row, i) => new Doc(i, row, i % 5 == 0 ? default(Variant?) : row))];
        string path = await WriteAsync(docs, null, 1, blockRows: docs.Length);
        try
        {
            await using VortexFile file = await VortexFile.OpenAsync(path, Ct);
            await foreach (RecordBatch batch in file.Scan<Doc>().ToBatchesAsync(Ct))
            {
                using (batch)
                {
                    foreach (string name in new[] { nameof(Doc.Attributes), nameof(Doc.Extra) })
                    {
                        int field = file.DType.IndexOfField(name);
                        foreach (bool counts in new[] { false, true })
                        {
                            Vorticity.Indexes.ChunkBlockBounds? alone = counts ? new(Vorticity.Indexes.ChunkBlockBounds.Counted(plan), 256, 16) : null;
                            Vorticity.Indexes.ChunkBlockBounds? together = counts ? new(Vorticity.Indexes.ChunkBlockBounds.Counted(plan), 256, 16) : null;
                            byte[] expected = BlobInParts(batch, field, plan, alone, part: 1);
                            byte[] actual = BlobInParts(batch, field, plan, together, batch.RowCount);
                            Assert.True(expected.AsSpan().SequenceEqual(actual), $"{name}: {actual.Length} bytes of {rows.Length} rows taken together against {expected.Length} one by one");
                            for (int key = 0; key < (alone?.Keys.Count ?? 0); key++)
                            {
                                Assert.Equal(alone!.Keys[key].Count, together!.Keys[key].Count);
                                Assert.True(alone.Keys[key].Body.SequenceEqual(together.Keys[key].Body), $"{name}, key {key}: other counts for rows taken together");
                            }
                        }

                        // Taken for another shredding to take ranges of, which keeps more of each value: the same said of its
                        // bytes, and the same blob of two of its ranges.
                        VariantShredder.Shredding ones = TakeInParts(batch, field, plan, new CanonicalArena(), null, part: 1, ranged: true);
                        VariantShredder.Shredding run = TakeInParts(batch, field, plan, new CanonicalArena(), null, batch.RowCount, ranged: true);
                        Assert.Equal(ones.Exact, run.Exact);
                        if (ones.Index() && run.Index())
                        {
                            Assert.True(BlobOfRanges(batch, field, ones).AsSpan().SequenceEqual(BlobOfRanges(batch, field, run)), $"{name}: other ranges of rows taken together");
                        }
                    }
                }
            }
        }
        finally
        {
            System.IO.File.Delete(path);
        }

        List<Doc> read = readsBack ? await RoundTripAsync(docs, new() { [nameof(Doc.Attributes)] = plan, [nameof(Doc.Extra)] = plan }, 1) : [];
        for (int i = 0; i < read.Count; i++)
        {
            Assert.True(rows[i].Equals(read[i].Attributes), $"row {i}: {rows[i].ToJson()} read as {read[i].Attributes.ToJson()}");
        }

        Assert.Equal(readsBack ? rows.Length : 0, read.Count);
    }

    /// <summary>The blob of column <paramref name="field"/> of <paramref name="batch"/> shredded under <paramref name="plan"/>, taken <paramref name="part"/> rows at a time.</summary>
    private static byte[] BlobInParts(RecordBatch batch, int field, VariantShredding plan, Vorticity.Indexes.ChunkBlockBounds? bounds, int part) =>
        Blob(batch, field, TakeInParts(batch, field, plan, new CanonicalArena(), bounds, part));

    /// <summary>The same of the rows <paramref name="source"/> took, taken from it in two ranges.</summary>
    private static byte[] BlobOfRanges(RecordBatch batch, int field, VariantShredder.Shredding source)
    {
        VariantShredder.Shredding taken = new VariantShredder.Shredding(source.Plan);
        taken.Begin(new CanonicalArena(), null);
        int half = batch.RowCount / 2;
        taken.AppendRange(source, 0, half, 0);
        taken.AppendRange(source, half, batch.RowCount - half, half);
        return Blob(batch, field, taken);
    }

    private static byte[] Blob(RecordBatch batch, int field, VariantShredder.Shredding taken)
    {
        taken.Settle(batch.Arena, batch.Arena.GetNode(batch.RootIndex).GetFieldIndex(field));
        using ArrayBlobWriter.Workspace workspace = new ArrayBlobWriter.Workspace { Account = TestAccount.Shared };
        using ArrayBlobWriter.BlobLease blob = taken.Write(
            workspace, new EncodingDictionary(ComponentKind.Array, Vorticity.Editions.EditionRegistry.Newest), compress: true);
        return blob.Memory.ToArray();
    }

    private static VariantShredder.Shredding TakeInParts(
        RecordBatch batch, int field, VariantShredding plan, CanonicalArena store, Vorticity.Indexes.ChunkBlockBounds? bounds, int part, bool ranged = false)
    {
        VariantShredder.Shredding shredding = new VariantShredder.Shredding(plan, ranged);
        CanonicalArena slices = new CanonicalArena();
        shredding.Begin(store, bounds);
        for (int start = 0; start < batch.RowCount; start += part)
        {
            int slice = Vorticity.Layouts.CanonicalSlice.SliceAcross(batch.Arena, slices, batch.RootIndex, start, Math.Min(part, batch.RowCount - start));
            VariantShredder.Shredding.Rows rows = VariantShredder.Shredding.Prepare(slices, slices.GetNode(slice).GetFieldIndex(field));
            shredding.TakeMore(in rows, start);
            slices.Reset();
        }

        return shredding;
    }

    /// <summary>A metadata of <paramref name="names"/> in their order, not said to be sorted.</summary>
    private static byte[] Names(params string[] names)
    {
        List<byte> bytes = [0x01, (byte)names.Length, 0];
        int end = 0;
        bytes.AddRange(names.Select(name => (byte)(end += name.Length)));
        bytes.AddRange(names.SelectMany(static name => Encoding.UTF8.GetBytes(name)));
        return [.. bytes];
    }

    /// <summary>
    /// An object of the fields <paramref name="ids"/> and their <paramref name="values"/>, laid out in the fields' order or
    /// <paramref name="backwards"/>, <paramref name="apart"/> bytes nobody names after each.
    /// </summary>
    private static byte[] Fields(int[] ids, byte[][] values, int idWidth = 1, int offsetWidth = 2, bool large = false, bool backwards = false, int apart = 0)
    {
        List<byte> bytes = [(byte)(0x02 | ((offsetWidth - 1) << 2) | ((idWidth - 1) << 4) | (large ? 0x40 : 0))];
        void Put(int value, int width) => bytes.AddRange(BitConverter.GetBytes(value).AsSpan(0, width));
        Put(ids.Length, large ? 4 : 1);
        foreach (int id in ids)
        {
            Put(id, idWidth);
        }

        int[] offsets = new int[ids.Length];
        List<byte> laid = [];
        foreach (int field in backwards ? Enumerable.Range(0, ids.Length).Reverse() : Enumerable.Range(0, ids.Length))
        {
            offsets[field] = laid.Count;
            laid.AddRange(values[field]);
            laid.AddRange(Enumerable.Repeat((byte)0xFF, apart));
        }

        foreach (int offset in offsets)
        {
            Put(offset, offsetWidth);
        }

        Put(laid.Count, offsetWidth);
        bytes.AddRange(laid);
        return [.. bytes];
    }

    private static byte[] Primitive(int type, byte[] payload) => [(byte)(type << 2), .. payload];

    private static byte[] Whole(long value, int width) => Primitive(3 + int.Log2(width), BitConverter.GetBytes(value)[..width]);

    private static byte[] Real(double value) => Primitive(7, BitConverter.GetBytes(value));

    private static byte[] Truth(bool value) => Primitive(value ? 1 : 2, []);

    private static byte[] Text(string text) => [(byte)((text.Length << 2) | 0x01), .. Encoding.UTF8.GetBytes(text)];

    private static byte[] LongText(string text) => Primitive(16, [.. BitConverter.GetBytes(text.Length), .. Encoding.UTF8.GetBytes(text)]);
}
