// Shredded variants as the writer writes them: documents of every shape under a shredding drawn at
// random read back equal to what was written, integers equal in their class; and the format's rules on
// what the writer produces, a shredded key never in the residual, a key of another class kept in its
// field's values, a missing key missing.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Arrays;
using Vorticity.Compute;
using Vorticity.Types;
using Vorticity.Types.Variants;
using Vorticity.Writing;
using Xunit;

namespace Vorticity.Tests.Types.Variants;

public sealed partial class ShreddedVariantWriteTests
{
    private static readonly string[] Routes = ["/a", "/api/v1/orders", "/api/v1/orders/{id}/lines", "/health"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// Documents of every shape: objects of known keys of the right or another class, missing or null,
    /// a nested object, lists of text or mixed, long text, keys nobody shreds, and rows that are not
    /// objects or are null. Each seed draws a shredding for both columns, writes chunks of 512 rows
    /// on one lane or four, and every row reads back equal under the format's classes.
    /// </summary>
    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 4)]
    [InlineData(3, 1)]
    [InlineData(4, 4)]
    [InlineData(5, 1)]
    [InlineData(6, 4)]
    public async Task ARandomShreddingReadsBackEveryDocument(int seed, int degree)
    {
        Random random = new Random(seed);
        Doc[] rows = [.. Enumerable.Range(0, 3_000).Select(i => new Doc(i, Document(random), random.Next(10) == 0 ? default(Variant?) : Document(random)))];
        Dictionary<string, VariantShredding> shredding = new()
        {
            [nameof(Doc.Attributes)] = Shredding(random),
            [nameof(Doc.Extra)] = Shredding(random),
        };

        List<Doc> read = await RoundTripAsync(rows, shredding, degree);
        Assert.Equal(rows.Length, read.Count);
        for (int i = 0; i < rows.Length; i++)
        {
            Assert.Equal(rows[i].Id, read[i].Id);
            Assert.True(rows[i].Attributes.Equals(read[i].Attributes), $"row {i}: {rows[i].Attributes.ToJson()} read as {read[i].Attributes.ToJson()}");
            Assert.Equal(rows[i].Extra is null, read[i].Extra is null);
            if (rows[i].Extra is { } extra)
            {
                Assert.True(extra.Equals(read[i].Extra!.Value), $"row {i}: {extra.ToJson()} read as {read[i].Extra!.Value.ToJson()}");
            }
        }
    }

    /// <summary>
    /// Documents that repeat one after the other, as a metric's series holds its attributes, which the shredder takes again
    /// without reading them: every shape of <see cref="ARandomShreddingReadsBackEveryDocument"/>, null rows and objects of
    /// keys kept apart among them, in runs of one to forty, read back every document, over chunks of 512 rows on one lane or
    /// four.
    /// </summary>
    [Theory]
    [InlineData(11, 1)]
    [InlineData(12, 4)]
    [InlineData(13, 1)]
    public async Task DocumentsThatRepeatReadBackEveryDocument(int seed, int degree)
    {
        Random random = new Random(seed);
        List<Doc> drawn = [];
        while (drawn.Count < 3_000)
        {
            Variant attributes = Document(random);
            Variant? extra = random.Next(10) == 0 ? default(Variant?) : Document(random);
            for (int run = 1 + random.Next(random.Next(4) == 0 ? 1 : 40); run > 0; run--)
            {
                drawn.Add(new Doc(drawn.Count, attributes, random.Next(30) == 0 ? null : extra));
            }
        }

        Doc[] rows = [.. drawn];
        Dictionary<string, VariantShredding> shredding = new()
        {
            [nameof(Doc.Attributes)] = Shredding(random),
            [nameof(Doc.Extra)] = Shredding(random),
        };

        List<Doc> read = await RoundTripAsync(rows, shredding, degree);
        Assert.Equal(rows.Length, read.Count);
        for (int i = 0; i < rows.Length; i++)
        {
            Assert.Equal(rows[i].Id, read[i].Id);
            Assert.True(rows[i].Attributes.Equals(read[i].Attributes), $"row {i}: {rows[i].Attributes.ToJson()} read as {read[i].Attributes.ToJson()}");
            Assert.Equal(rows[i].Extra is null, read[i].Extra is null);
            if (rows[i].Extra is { } extra)
            {
                Assert.True(extra.Equals(read[i].Extra!.Value), $"row {i}: {extra.ToJson()} read as {read[i].Extra!.Value.ToJson()}");
            }
        }
    }

    /// <summary>
    /// Runs of thousands of rows of one document, its text a few bytes, a hundred or a thousand long: the rows that repeat it
    /// lay its text again row after row, a block's room at a time and doubled, across the blocks the column's bytes are kept
    /// in. Every row reads back its document, on one lane or four.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task LongRunsOfOneDocumentReadBackEveryRow(int degree)
    {
        string[] texts = [new string('a', 3), new string('b', 97), new string('c', 1_000)];
        List<Doc> drawn = [];
        for (int run = 0; run < 6; run++)
        {
            Variant document = Variant.Object(("route", Variant.From(texts[run % 3] + run)), ("n", Variant.From(run)));
            for (int i = 0; i < 2_500 + (run * 37); i++)
            {
                drawn.Add(new Doc(drawn.Count, document, null));
            }
        }

        Doc[] rows = [.. drawn];
        Dictionary<string, VariantShredding> shredding = new()
        {
            [nameof(Doc.Attributes)] = VariantShredding.Object(
                ("route", VariantShredding.Primitive(VariantClass.String)), ("n", VariantShredding.Primitive(VariantClass.Integer))),
        };

        List<Doc> read = await RoundTripAsync(rows, shredding, degree);
        Assert.Equal(rows.Length, read.Count);
        for (int i = 0; i < rows.Length; i++)
        {
            Assert.Equal(rows[i].Id, read[i].Id);
            Assert.True(rows[i].Attributes.Equals(read[i].Attributes), $"row {i}: {rows[i].Attributes.ToJson()[..Math.Min(60, rows[i].Attributes.ToJson().Length)]} read as {read[i].Attributes.ToJson()[..Math.Min(60, read[i].Attributes.ToJson().Length)]}");
        }
    }

    /// <summary>
    /// Two columns shredded alike, whose rows a scan puts back together by one plan kept from a batch to the next and
    /// from a column to the other, read back every document, over chunks of 512 rows on one lane or four.
    /// </summary>
    [Theory]
    [InlineData(7, 1)]
    [InlineData(8, 4)]
    public async Task TwoColumnsShreddedAlikeReadBackEveryDocument(int seed, int degree)
    {
        Random random = new Random(seed);
        Doc[] rows = [.. Enumerable.Range(0, 3_000).Select(i => new Doc(i, Document(random), random.Next(10) == 0 ? default(Variant?) : Document(random)))];
        VariantShredding alike = Shredding(random);
        List<Doc> read = await RoundTripAsync(rows, new() { [nameof(Doc.Attributes)] = alike, [nameof(Doc.Extra)] = alike }, degree);
        Assert.Equal(rows.Length, read.Count);
        for (int i = 0; i < rows.Length; i++)
        {
            Assert.True(rows[i].Attributes.Equals(read[i].Attributes), $"row {i}: {rows[i].Attributes.ToJson()} read as {read[i].Attributes.ToJson()}");
            Assert.Equal(rows[i].Extra is null, read[i].Extra is null);
            if (rows[i].Extra is { } extra)
            {
                Assert.True(extra.Equals(read[i].Extra!.Value), $"row {i}: {extra.ToJson()} read as {read[i].Extra!.Value.ToJson()}");
            }
        }
    }

    /// <summary>
    /// A shredding of 40 keys, one an object of 36 more, whose rows a scan puts back by the fields each row defines: rows
    /// of a few keys, of a residual or none, of values of another class, null, missing, not objects at all, read back
    /// every document over chunks of 512 rows on one lane or four.
    /// </summary>
    [Theory]
    [InlineData(9, 1)]
    [InlineData(10, 4)]
    public async Task AWideShreddingReadsBackEveryDocument(int seed, int degree)
    {
        Random random = new Random(seed);
        List<(string, VariantShredding)> inner = [.. Enumerable.Range(0, 36).Select(k => ($"i{k:D2}", VariantShredding.Primitive(k % 2 == 0 ? VariantClass.String : VariantClass.Integer)))];
        List<(string, VariantShredding)> keys = [.. Enumerable.Range(0, 39).Select(k => ($"k{k:D2}", VariantShredding.Primitive(k % 3 == 0 ? VariantClass.String : VariantClass.Integer)))];
        keys.Add(("nested", VariantShredding.Object([.. inner])));
        VariantShredding wide = VariantShredding.Object([.. keys]);

        Variant Value(int key) => random.Next(12) switch
        {
            0 => Variant.Null,
            1 => Variant.From(random.NextDouble()),
            _ => key % 2 == 0 ? Variant.From($"v{random.Next(50)}") : Variant.From(random.Next(1_000)),
        };

        Dictionary<string, Variant> Fields(string prefix, int count, int defined, bool residual)
        {
            Dictionary<string, Variant> fields = [];
            while (fields.Count < defined)
            {
                int key = random.Next(count);
                fields[$"{prefix}{key:D2}"] = Value(key);
            }

            if (residual)
            {
                fields[$"r{random.Next(9)}"] = Variant.From(random.Next(9));
                fields[$"a{random.Next(9)}"] = Variant.From("left");
            }

            return fields;
        }

        Variant Document()
        {
            switch (random.Next(25))
            {
                case 0:
                    return Variant.Null;
                case 1:
                    return Variant.From("not an object");
            }

            Dictionary<string, Variant> top = Fields("k", 39, random.Next(0, 9), residual: random.Next(3) == 0);
            if (random.Next(2) == 0)
            {
                top["nested"] = random.Next(8) == 0
                    ? Variant.From(3L)
                    : Variant.Object([.. Fields("i", 36, random.Next(0, 7), residual: random.Next(4) == 0).Select(f => (f.Key, f.Value))]);
            }

            return Variant.Object([.. top.Select(f => (f.Key, f.Value))]);
        }

        Doc[] rows = [.. Enumerable.Range(0, 3_000).Select(i => new Doc(i, Document(), random.Next(10) == 0 ? default(Variant?) : Document()))];
        List<Doc> read = await RoundTripAsync(rows, new() { [nameof(Doc.Attributes)] = wide, [nameof(Doc.Extra)] = wide }, degree);
        Assert.Equal(rows.Length, read.Count);
        for (int i = 0; i < rows.Length; i++)
        {
            Assert.True(rows[i].Attributes.Equals(read[i].Attributes), $"row {i}: {rows[i].Attributes.ToJson()} read as {read[i].Attributes.ToJson()}");
            Assert.Equal(rows[i].Extra is null, read[i].Extra is null);
            if (rows[i].Extra is { } extra)
            {
                Assert.True(extra.Equals(read[i].Extra!.Value), $"row {i}: {extra.ToJson()} read as {read[i].Extra!.Value.ToJson()}");
            }
        }
    }

    /// <summary>
    /// Integers of the four widths under one shredded key go to one 64-bit column, and come back at
    /// that width, equal in value; a key without a shredding keeps its width in the residual.
    /// </summary>
    [Fact]
    public async Task IntegersOfEveryWidthComeBackAs64Bits()
    {
        long[] values = [7, 300, 70_000, 5_000_000_000, -128, -40_000];
        Doc[] rows = [.. values.Select((value, i) => new Doc(i, Variant.Object(("n", value), ("kept", value)), null))];
        Assert.Equal([VariantKind.Int8, VariantKind.Int16, VariantKind.Int32, VariantKind.Int64, VariantKind.Int8, VariantKind.Int32], rows.Select(r => r.Attributes["n"]!.Value.Kind));

        List<Doc> read = await RoundTripAsync(rows, new() { [nameof(Doc.Attributes)] = VariantShredding.Object(("n", VariantShredding.Primitive(VariantClass.Integer))) }, 1);
        for (int i = 0; i < rows.Length; i++)
        {
            Assert.Equal(rows[i].Attributes, read[i].Attributes);
            Assert.Equal(VariantKind.Int64, read[i].Attributes["n"]!.Value.Kind);
            Assert.Equal(values[i], read[i].Attributes["n"]!.Value.AsInt64());
            Assert.Equal(rows[i].Attributes["kept"]!.Value.Kind, read[i].Attributes["kept"]!.Value.Kind);
        }
    }

    /// <summary>
    /// What the shredder makes of a chunk: the residual holds no shredded key; a key whose values all
    /// fit is its typed column alone; a key that also held another class, a null or a missing row is
    /// told apart, the others in a variant of its own values beside its typed column; a list whose
    /// elements do not all fit is kept whole.
    /// </summary>
    [Fact]
    public async Task TheShredderKeepsTheFormatsRules()
    {
        Doc[] rows =
        [
            new(0, Variant.FromJson("""{"route":"/a","status":200,"tags":["x","y"],"other":1}"""), null),
            new(1, Variant.FromJson("""{"route":"/b","status":"502","tags":["x",2]}"""), null),
            new(2, Variant.FromJson("""{"route":"/c","status":null}"""), null),
            new(3, Variant.FromJson("""{"route":"/d"}"""), null),
            new(4, Variant.FromJson("""[1,2,3]"""), null),
        ];

        VariantShredding plan = VariantShredding.Object(
            ("route", VariantShredding.Primitive(VariantClass.String)),
            ("status", VariantShredding.Primitive(VariantClass.Integer)),
            ("tags", VariantShredding.List(VariantClass.String)));
        string path = await WriteAsync(rows, null, 1);
        try
        {
            await using VortexFile file = await VortexFile.OpenAsync(path, Ct);
            await foreach (RecordBatch batch in file.Scan<Doc>().ToBatchesAsync(Ct))
            {
                CanonicalArena arena = batch.Arena;
                int column = arena.GetNode(batch.RootIndex).GetFieldIndex(file.DType.IndexOfField(nameof(Doc.Attributes)));
                DTypeArena types = new DTypeArena();
                int shredded = VariantShredder.Shred(arena, types, column, plan);
                CanonicalNode node = arena.GetNode(shredded);
                Assert.Equal(3, node.FieldCount);

                // The residual: the key nobody shreds, the whole array of the row that is not an object.
                CanonicalNode metadata = arena.GetNode(node.GetFieldIndex(0));
                CanonicalNode residual = arena.GetNode(node.GetFieldIndex(1));
                for (int row = 0; row < rows.Length; row++)
                {
                    if (!ArenaWords.IsValid(arena, node.GetFieldIndex(1), row))
                    {
                        Assert.Contains(row, new[] { 1, 2, 3 });
                        continue;
                    }

                    Variant left = Variant.FromBytes(LiteralReader.ViewAt(metadata, row), LiteralReader.ViewAt(residual, row));
                    Assert.Equal(row == 0 ? Variant.FromJson("""{"other":1}""") : rows[row].Attributes, left);
                    Assert.DoesNotContain("route", left.Kind == VariantKind.Object ? left.GetKeys() : []);
                }

                // The tree: route fits, a typed column; status and tags kept values of their own.
                CanonicalNode tree = arena.GetNode(node.GetFieldIndex(2));
                Assert.Equal(DTypeKind.Struct, tree.DType.Kind);
                Assert.Equal(DTypeKind.Utf8, tree.DType.GetField(tree.DType.IndexOfField("route")).Kind);
                Assert.Equal(DTypeKind.Variant, tree.DType.GetField(tree.DType.IndexOfField("status")).Kind);
                Assert.Equal(DTypeKind.Variant, tree.DType.GetField(tree.DType.IndexOfField("tags")).Kind);

                // The struct is valid where the row is an object; status is present in rows 0 to 2,
                // as 200, as a text and as a null, and missing from row 3.
                int structure = node.GetFieldIndex(2);
                Assert.Equal([true, true, true, true, false], Enumerable.Range(0, 5).Select(row => ArenaWords.IsValid(arena, structure, row)));
                int status = tree.GetFieldIndex(tree.DType.IndexOfField("status"));
                Assert.Equal([true, true, true, false, false], Enumerable.Range(0, 5).Select(row => ArenaWords.IsValid(arena, status, row)));
                batch.Dispose();
            }

            List<Doc> read = await RoundTripAsync(rows, new() { [nameof(Doc.Attributes)] = plan }, 1);
            Assert.Equal(rows.Select(r => r.Attributes), read.Select(r => r.Attributes));
            Assert.False(read[3].Attributes.Has("status"));
            Assert.True(read[2].Attributes["status"]!.Value.IsNull);
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    /// <summary>
    /// A file whose rows hold a shredded key in their residual too is refused as it is read: the row
    /// would hold two values of one key. Forged by writing the shredder's node with its residual
    /// swapped for the rows' whole values.
    /// </summary>
    [Fact]
    public async Task AKeyBothShreddedAndInTheResidualIsRefused()
    {
        Doc[] rows = [new(0, Variant.FromJson("""{"route":"/a","n":1}"""), null), new(1, Variant.FromJson("""{"route":"/b"}"""), null)];
        string plain = await WriteAsync(rows, null, 1);
        string forged = Path.Combine(Path.GetTempPath(), $"vorticity-forged-{Guid.NewGuid():N}.vortex");
        try
        {
            await using (VortexFile file = await VortexFile.OpenAsync(plain, Ct))
            {
                await foreach (RecordBatch batch in file.Scan<Doc>().ToBatchesAsync(Ct))
                {
                    CanonicalArena arena = batch.Arena;
                    CanonicalNode root = arena.GetNode(batch.RootIndex);
                    int attributes = file.DType.IndexOfField(nameof(Doc.Attributes));
                    int column = root.GetFieldIndex(attributes);
                    CanonicalNode variant = arena.GetNode(column);
                    int shredded = VariantShredder.Shred(arena, new DTypeArena(), column, VariantShredding.Object(("route", VariantShredding.Primitive(VariantClass.String))));
                    CanonicalNode node = arena.GetNode(shredded);
                    int both = arena.AddStruct(variant.DType, variant.Length, variant.Validity, [node.GetFieldIndex(0), variant.GetFieldIndex(1), node.GetFieldIndex(2)]);
                    int[] fields = new int[root.FieldCount];
                    for (int i = 0; i < fields.Length; i++)
                    {
                        fields[i] = i == attributes ? both : root.GetFieldIndex(i);
                    }

                    using RecordBatch rebuilt = new RecordBatch(arena, arena.AddStruct(root.DType, root.Length, root.Validity, fields), 0);
                    await using VortexFileWriter writer = VortexSession.Default.CreateWriter<Doc>(forged);
                    await writer.WriteBatchAsync(rebuilt, Ct);
                    await writer.CompleteAsync(Ct);
                    batch.Dispose();
                }
            }

            await using VortexFile read = await VortexFile.OpenAsync(forged, Ct);
            VortexFormatException refused = await Assert.ThrowsAsync<VortexFormatException>(async () => await read.Scan<Doc>().ToRecordsAsync(Ct).ToListAsync(Ct));
            Assert.Contains("both shredded and in its value", refused.Message, StringComparison.Ordinal);
        }
        finally
        {
            System.IO.File.Delete(plain);
            System.IO.File.Delete(forged);
        }
    }

    /// <summary>
    /// A path the first half of a chunk's rows holds, as rows sorted by shape hold it: its validity is
    /// two runs, written as such rather than a bit a row, and read back. Every row holding it, there
    /// is no validity to write and no run.
    /// </summary>
    [Fact]
    public async Task AValidityOfRunsIsWrittenAsRuns()
    {
        Doc[] half = [.. Enumerable.Range(0, 4_096).Select(i => new Doc(i, i < 2_048 ? Variant.Object(("n", i), ("kept", "x")) : Variant.Object(("kept", "x")), null))];
        Doc[] every = [.. Enumerable.Range(0, 4_096).Select(i => new Doc(i, Variant.Object(("n", i), ("kept", "x")), null))];
        Dictionary<string, VariantShredding> shredding = new() { [nameof(Doc.Attributes)] = VariantShredding.Object(("n", VariantShredding.Primitive(VariantClass.Integer))) };
        foreach ((Doc[] rows, bool runs) in new[] { (half, true), (every, false) })
        {
            string path = await WriteAsync(rows, shredding, 1, blockRows: rows.Length);
            try
            {
                await using VortexFile file = await VortexFile.OpenAsync(path, Ct);
                Assert.Equal(runs, RunsOfBooleans(file, await System.IO.File.ReadAllBytesAsync(path, Ct)));
                List<Doc> read = await file.Scan<Doc>().ToRecordsAsync(Ct).ToListAsync(Ct);
                Assert.Equal(rows.Select(r => r.Attributes), read.Select(r => r.Attributes));
            }
            finally
            {
                System.IO.File.Delete(path);
            }
        }
    }

    /// <summary>
    /// The .NET half of Rust reading the shredded variants we write: a column whose shredded path's
    /// validity is runs, and the fuzzer's documents under a random shredding, each beside its twin
    /// written whole, for `cargo run --example scan_files` and the cross-check of values. It skips
    /// rather than passes without its directory.
    /// </summary>
    [Fact]
    public async Task WritesShreddedVariantsOutForTheRustCrossCheck()
    {
        string? root = Environment.GetEnvironmentVariable("VORTICITY_WRITE_SHREDDED");
        Assert.SkipWhen(string.IsNullOrEmpty(root), "Set VORTICITY_WRITE_SHREDDED to a directory to produce shredded variants for the Rust cross-check.");
        Directory.CreateDirectory(root!);
        Doc[] half = [.. Enumerable.Range(0, 4_096).Select(i => new Doc(i, i < 2_048 ? Variant.Object(("n", i), ("kept", "x")) : Variant.Object(("kept", "x")), null))];
        await PairAsync("runs", half, new() { [nameof(Doc.Attributes)] = VariantShredding.Object(("n", VariantShredding.Primitive(VariantClass.Integer))) }, half.Length);
        for (int seed = 1; seed <= 3; seed++)
        {
            Random random = new Random(seed);
            Doc[] rows = [.. Enumerable.Range(0, 3_000).Select(i => new Doc(i, Document(random), random.Next(10) == 0 ? default(Variant?) : Document(random)))];
            await PairAsync($"fuzz-{seed}", rows, new() { [nameof(Doc.Attributes)] = Shredding(random), [nameof(Doc.Extra)] = Shredding(random) }, 512);
        }

        async Task PairAsync(string name, Doc[] rows, Dictionary<string, VariantShredding> shredding, int blockRows)
        {
            string shredded = await WriteAsync(rows, shredding, 1, blockRows);
            string whole = await WriteAsync(rows, null, 1, blockRows);
            System.IO.File.Move(shredded, Path.Combine(root!, $"{name}.shredded.vortex"), overwrite: true);
            System.IO.File.Move(whole, Path.Combine(root!, $"{name}.whole.vortex"), overwrite: true);
        }
    }

    /// <summary>
    /// A chunk written a typed column at a time, each laid out only while the blob writes it, is the blob of its
    /// shredding laid out whole: the same bytes, compressed or not, in frames of a block or one, for documents of every
    /// shape under shreddings drawn at random, a column of some null rows among them.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    public async Task AChunkWrittenAColumnAtATimeIsTheBlobOfItsShreddingLaidOutWhole(int seed)
    {
        Random random = new Random(seed);
        Doc[] rows = [.. Enumerable.Range(0, 3_000).Select(i => new Doc(i, Document(random), random.Next(10) == 0 ? default(Variant?) : Document(random)))];
        await AssertSameBlobsAsync(rows, Shredding(random), Shredding(random));
    }

    /// <summary>
    /// The same for the chunks whose tree holds nothing: rows all null, written as one null; objects that hold none of
    /// the keys, whose struct keeps every key, each a column of nulls; rows that are no objects.
    /// </summary>
    [Fact]
    public async Task AChunkOfNoKeyWrittenAColumnAtATimeIsTheBlobOfItsShreddingLaidOutWhole()
    {
        VariantShredding plan = VariantShredding.Object(
            ("route", VariantShredding.Primitive(VariantClass.String)),
            ("user", VariantShredding.Object(("id", VariantShredding.Primitive(VariantClass.Integer)))),
            ("tags", VariantShredding.List(VariantClass.String)));
        Doc[] none = [.. Enumerable.Range(0, 2_000).Select(i => new Doc(i, Variant.Object(("other", i)), null))];
        Doc[] scalars = [.. Enumerable.Range(0, 2_000).Select(i => new Doc(i, Variant.From((long)i), i % 3 == 0 ? default(Variant?) : Variant.From("x")))];
        await AssertSameBlobsAsync(none, plan, plan);
        await AssertSameBlobsAsync(scalars, plan, plan);
    }

    /// <summary>
    /// The same for a chunk where an object key holds no object, only text: the struct of its objects is nulls only, which
    /// the compressed blob writes whole, as one constant, without its fields, and whose leaves are not listed. The key comes
    /// first among the plan's keys, between two, or last, which the order of their names decides; the struct may be a key's
    /// of an object that holds some, a key after it. In the control, the key holds an object in the chunk's first row, its
    /// struct is written a field at a time, and a row in ten is null.
    /// </summary>
    [Theory]
    [InlineData("auth", false, false)]
    [InlineData("session", false, false)]
    [InlineData("user", false, false)]
    [InlineData("auth", true, false)]
    [InlineData("auth", false, true)]
    [InlineData("auth", true, true)]
    public async Task AChunkOfAnObjectKeyHoldingNoObjectWrittenAColumnAtATimeIsTheBlobOfItsShreddingLaidOutWhole(string key, bool nested, bool someObjects)
    {
        (VariantShredding plan, Doc[] rows) = ObjectKeyHoldingText(key, nested, someObjects, 2_000);
        await AssertSameBlobsAsync(rows, plan, plan);
    }

    /// <summary>
    /// Chunks where an object key holds no object, emitted apart on four lanes, each one's leaves written apart and grafted
    /// into its blob, write the file one thread writes, which reads back every row: a maintainer's compaction of attributes
    /// some sources write as an object and others as text.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChunksOfAnObjectKeyHoldingNoObjectGraftedOnFourLanesWriteTheFileOfOneThread(bool nested)
    {
        (VariantShredding plan, Doc[] rows) = ObjectKeyHoldingText("auth", nested, someObjects: false, 8_000);
        Dictionary<string, VariantShredding> shredding = new() { [nameof(Doc.Attributes)] = plan, [nameof(Doc.Extra)] = plan };
        string onePath = Path.Combine(Path.GetTempPath(), $"vorticity-text-key-{Guid.NewGuid():N}.vortex");
        string fourPath = Path.Combine(Path.GetTempPath(), $"vorticity-text-key-{Guid.NewGuid():N}.vortex");
        try
        {
            (_, int oneGrafted, _, _, _) = await WriteGatheredAsync(rows, shredding, onePath, degree: 1);
            (_, int fourGrafted, _, _, _) = await WriteGatheredAsync(rows, shredding, fourPath, degree: 4);
            Assert.Equal(0, oneGrafted);
            Assert.True(fourGrafted > 0, "no chunk grafted on four lanes");
            Assert.Equal(await System.IO.File.ReadAllBytesAsync(onePath, Ct), await System.IO.File.ReadAllBytesAsync(fourPath, Ct));
            await using VortexFile file = await VortexFile.OpenAsync(fourPath, Ct);
            List<Doc> read = await file.Scan<Doc>().ToRecordsAsync(Ct).ToListAsync(Ct);
            Assert.Equal(rows.Length, read.Count);
            for (int i = 0; i < rows.Length; i++)
            {
                Assert.Equal(rows[i].Id, read[i].Id);
                Assert.True(rows[i].Attributes.Equals(read[i].Attributes), $"row {i}: {rows[i].Attributes.ToJson()} read as {read[i].Attributes.ToJson()}");
                Assert.True(Equals(rows[i].Extra, read[i].Extra), $"row {i}'s extra");
            }
        }
        finally
        {
            System.IO.File.Delete(onePath);
            System.IO.File.Delete(fourPath);
        }
    }

    /// <summary>
    /// A plan of <c>route</c>, <c>tags</c> and an object key <paramref name="key"/>, and <paramref name="count"/> rows where the
    /// key holds text: at the root, or when <paramref name="nested"/> in an object <c>meta</c> every row holds, its key
    /// <c>zone</c> after it. When <paramref name="someObjects"/>, a row in ten is null and the first holds the key's object.
    /// The second column holds the same, null in a row in three, never the first.
    /// </summary>
    private static (VariantShredding Plan, Doc[] Rows) ObjectKeyHoldingText(string key, bool nested, bool someObjects, int count)
    {
        VariantShredding objects = VariantShredding.Object(
            ("id", VariantShredding.Primitive(VariantClass.Integer)),
            ("labels", VariantShredding.List(VariantClass.String)));
        VariantShredding plan = nested
            ? VariantShredding.Object(
                ("route", VariantShredding.Primitive(VariantClass.String)),
                ("meta", VariantShredding.Object((key, objects), ("zone", VariantShredding.Primitive(VariantClass.String)))),
                ("tags", VariantShredding.List(VariantClass.String)))
            : VariantShredding.Object(
                ("route", VariantShredding.Primitive(VariantClass.String)),
                (key, objects),
                ("tags", VariantShredding.List(VariantClass.String)));

        Doc[] rows = [.. Enumerable.Range(0, count).Select(i =>
        {
            Variant held = someObjects && i == 0 ? Variant.Object(("id", 7L)) : Variant.From($"bob-{i % 7}");
            Variant attributes = someObjects && i % 10 == 9
                ? Variant.Null
                : nested
                    ? Variant.Object(("route", "/r"), ("meta", Variant.Object((key, held), ("zone", "eu"))), ("tags", Variant.Array(Variant.From("a"))))
                    : Variant.Object(("route", "/r"), (key, held), ("tags", Variant.Array(Variant.From("a"))));
            return new Doc(i, attributes, i % 3 == 1 ? default(Variant?) : attributes);
        })];
        return (plan, rows);
    }

    /// <summary>
    /// Shredded variant columns that gather to a target of their own, each chunk emitted by a task of its own as it is due,
    /// write the same file on one thread and on four, which reads back every row: a chunk's blob goes out where the column's
    /// chunk after next is due, whatever lane compressed it and whenever it ended, its new encoding ids made the file's then.
    /// </summary>
    [Fact]
    public async Task ChunksEmittedApartWriteTheSameFileOnOneThreadAndOnFour()
    {
        Random random = new Random(23);
        Doc[] rows = [.. Enumerable.Range(0, 30_000).Select(i => new Doc(i, Document(random), random.Next(3) == 0 ? default(Variant?) : Document(random)))];
        Dictionary<string, VariantShredding> shredding = new() { [nameof(Doc.Attributes)] = Shredding(random), [nameof(Doc.Extra)] = Shredding(random) };
        string onePath = Path.Combine(Path.GetTempPath(), $"vorticity-ahead-{Guid.NewGuid():N}.vortex");
        string fourPath = Path.Combine(Path.GetTempPath(), $"vorticity-ahead-{Guid.NewGuid():N}.vortex");
        try
        {
            (int one, int oneGrafted, _, int oneThin, _) = await WriteGatheredAsync(rows, shredding, onePath, degree: 1);
            (int four, int fourGrafted, int fourOnLine, int fourThin, _) = await WriteGatheredAsync(rows, shredding, fourPath, degree: 4);

            // On four threads, the line took the rows of shredded chunks block by block, and gathered their rows thin. On one,
            // there is no line.
            Assert.True(fourOnLine > 0, $"no chunk of {four} emitted apart was taken on the line");
            Assert.True(fourThin > 0, $"no chunk of {fourOnLine} taken on the line gathered thin");
            Assert.Equal(0, oneThin);
            Assert.True(one > 2, $"{one} chunks emitted apart on one thread");
            Assert.Equal(one, four);

            // On four threads each shredded chunk's leaves were written apart, then grafted into its blob: the same bytes.
            Assert.Equal(0, oneGrafted);
            Assert.True(fourGrafted >= fourOnLine, $"{fourGrafted} chunks grafted of {fourOnLine} taken on the line");
            byte[] bytes = await System.IO.File.ReadAllBytesAsync(onePath, Ct);
            Assert.Equal(bytes, await System.IO.File.ReadAllBytesAsync(fourPath, Ct));
            await using VortexFile file = await VortexFile.OpenAsync(fourPath, Ct);
            List<Doc> read = await file.Scan<Doc>().ToRecordsAsync(Ct).ToListAsync(Ct);
            Assert.Equal(rows.Length, read.Count);
            for (int i = 0; i < rows.Length; i++)
            {
                Assert.Equal(rows[i].Id, read[i].Id);
                Assert.True(rows[i].Attributes.Equals(read[i].Attributes), $"row {i}'s attributes");
                Assert.True(Equals(rows[i].Extra, read[i].Extra), $"row {i}'s extra");
            }
        }
        finally
        {
            System.IO.File.Delete(onePath);
            System.IO.File.Delete(fourPath);
        }
    }

    /// <summary>
    /// Shredded columns gathering chunks of several blocks, written 700 rows at a time on four threads: the last rows, short
    /// of a block, go through alone after rows of the chunk gathered thin, and the chunk's rows past those its chain took are
    /// taken as it is compressed. The file is the one a thread writes, and reads back every row.
    /// </summary>
    [Fact]
    public async Task ChunksWhoseChainBreaksAfterRowsGatheredThinWriteTheFileOfOneThread()
    {
        Random random = new Random(29);
        Doc[] rows = [.. Enumerable.Range(0, 30_000).Select(i => new Doc(i, Document(random), random.Next(3) == 0 ? default(Variant?) : Document(random)))];
        Dictionary<string, VariantShredding> shredding = new() { [nameof(Doc.Attributes)] = Shredding(random), [nameof(Doc.Extra)] = Shredding(random) };
        string onePath = Path.Combine(Path.GetTempPath(), $"vorticity-part-{Guid.NewGuid():N}.vortex");
        string fourPath = Path.Combine(Path.GetTempPath(), $"vorticity-part-{Guid.NewGuid():N}.vortex");
        try
        {
            (int one, _, _, _, _) = await WriteGatheredAsync(rows, shredding, onePath, degree: 1, batch: 700, chunkBytes: 256 << 10);
            (int four, _, int fourOnLine, int fourThin, int fourInPart) = await WriteGatheredAsync(rows, shredding, fourPath, degree: 4, batch: 700, chunkBytes: 256 << 10);
            Assert.True(fourThin > 0, $"no chunk of {fourOnLine} taken on the line gathered thin");
            Assert.True(fourInPart > 0, $"no chunk of {fourOnLine} taken on the line was taken in part");
            Assert.Equal(one, four);
            Assert.Equal(await System.IO.File.ReadAllBytesAsync(onePath, Ct), await System.IO.File.ReadAllBytesAsync(fourPath, Ct));
            await using VortexFile file = await VortexFile.OpenAsync(fourPath, Ct);
            List<Doc> read = await file.Scan<Doc>().ToRecordsAsync(Ct).ToListAsync(Ct);
            Assert.Equal(rows.Length, read.Count);
            for (int i = 0; i < rows.Length; i++)
            {
                Assert.True(rows[i].Attributes.Equals(read[i].Attributes), $"row {i}'s attributes");
                Assert.True(Equals(rows[i].Extra, read[i].Extra), $"row {i}'s extra");
            }
        }
        finally
        {
            System.IO.File.Delete(onePath);
            System.IO.File.Delete(fourPath);
        }
    }

    /// <summary>
    /// A shredded column whose top-level keys are counted block by block, its chunks' rows taken on the line on four threads:
    /// the bounds the line counted a chunk's keys into go back to the column as the chunk lands, for its next chunk to count
    /// into, and the file is the one a thread writes. Made by the line rather than taken from the column's, they found no
    /// place to go back to, and a tier merge of log records failed at its first chunk landed (2026-11-17).
    /// </summary>
    [Fact]
    public async Task ChunksTakenOnTheLineGiveTheirKeysBoundsBackAsTheyLand()
    {
        VariantShredding plan = VariantShredding.Object(
            ("route", VariantShredding.Primitive(VariantClass.String)),
            ("code", VariantShredding.Primitive(VariantClass.Integer)));
        Doc[] rows = [.. Enumerable.Range(0, 30_000).Select(i => new Doc(i, Variant.Object(("route", $"/r/{i % 97}"), ("code", i % 13)), null))];
        Dictionary<string, VariantShredding> shredding = new() { [nameof(Doc.Attributes)] = plan };
        string onePath = Path.Combine(Path.GetTempPath(), $"vorticity-bounds-{Guid.NewGuid():N}.vortex");
        string fourPath = Path.Combine(Path.GetTempPath(), $"vorticity-bounds-{Guid.NewGuid():N}.vortex");
        try
        {
            (int one, _, _, _, _) = await WriteGatheredAsync(rows, shredding, onePath, degree: 1);
            (int four, _, int fourOnLine, _, _) = await WriteGatheredAsync(rows, shredding, fourPath, degree: 4);
            Assert.True(fourOnLine > 1, $"{fourOnLine} chunks of {four} taken on the line");
            Assert.Equal(one, four);
            Assert.Equal(await System.IO.File.ReadAllBytesAsync(onePath, Ct), await System.IO.File.ReadAllBytesAsync(fourPath, Ct));
        }
        finally
        {
            System.IO.File.Delete(onePath);
            System.IO.File.Delete(fourPath);
        }
    }

    /// <summary>
    /// Shredded variant columns whose keys a job's object indexes, each key's sheet, locates and statistics over the granules:
    /// on four and eight threads, the keys of each column written in groups apart, each group on its own thread, the file is
    /// the one written on one thread, byte for byte.
    /// </summary>
    [Theory]
    [InlineData(4)]
    [InlineData(8)]
    public async Task KeysWrittenInGroupsApartWriteTheFileOfOneThread(int degree)
    {
        Random random = new Random(31);
        Doc[] rows = [.. Enumerable.Range(0, 20_000).Select(i => new Doc(i, Document(random), random.Next(3) == 0 ? default(Variant?) : Document(random)))];
        Dictionary<string, VariantShredding> shredding = new() { [nameof(Doc.Attributes)] = Shredding(random), [nameof(Doc.Extra)] = Shredding(random) };
        string onePath = Path.Combine(Path.GetTempPath(), $"vorticity-keys-{Guid.NewGuid():N}.vortex");
        string manyPath = Path.Combine(Path.GetTempPath(), $"vorticity-keys-{Guid.NewGuid():N}.vortex");
        try
        {
            Assert.Equal(0, await WriteIndexedAsync(rows, shredding, onePath, degree: 1));
            Assert.True(await WriteIndexedAsync(rows, shredding, manyPath, degree) > 0, "no batch wrote its keys apart");
            Assert.Equal(await System.IO.File.ReadAllBytesAsync(onePath, Ct), await System.IO.File.ReadAllBytesAsync(manyPath, Ct));
        }
        finally
        {
            System.IO.File.Delete(onePath);
            System.IO.File.Delete(manyPath);
        }
    }

    /// <summary>
    /// Writes <paramref name="rows"/> in blocks of 1 024 rows with what a job's object keeps of its shredded keys, and returns
    /// the batches whose keys were written in groups apart.
    /// </summary>
    private static async Task<int> WriteIndexedAsync(Doc[] rows, Dictionary<string, VariantShredding> shredding, string path, int degree)
    {
        VortexWriteOptions options = new VortexWriteOptions
        {
            Identity = new Guid("5e5e5e5e-5e5e-4e5e-8e5e-5e5e5e5e5e5e"),
            BlockRows = 1_024,
            ShreddedVariants = shredding,
            DegreeOfParallelism = degree,
            CarriesContents = true,
            ColumnSheetBytes = 0,
            Counted = true,
            Granulated = true,
        };
        await using VortexSession session = VortexSession.Create(o => o.MaxDegreeOfParallelism = degree);
        await using VortexFileWriter writer = session.CreateWriter<Doc>(path, options);
        for (int start = 0; start < rows.Length; start += 2_048)
        {
            await writer.WriteAsync<Doc>(rows.AsSpan(start, Math.Min(2_048, rows.Length - start)), Ct);
        }

        await writer.CompleteAsync(Ct);
        return writer.BatchesKeysApart;
    }

    /// <summary>
    /// Writes <paramref name="rows"/>, every column gathering chunks of <paramref name="chunkBytes"/>, and returns the chunks
    /// emitted apart, the chunks grafted from their leaves, the shredded ones emitted apart whose rows the line took block by
    /// block, of those the ones some of whose rows were gathered thin, and the ones taken in part. Given
    /// <paramref name="batch"/>, written that many rows at a time; otherwise at once.
    /// </summary>
    private static async Task<(int Apart, int Grafted, int OnLine, int Thin, int InPart)> WriteGatheredAsync(
        Doc[] rows, Dictionary<string, VariantShredding> shredding, string path, int degree, int batch = 0, int chunkBytes = 16 << 10)
    {
        VortexWriteOptions options = new VortexWriteOptions
        {
            Identity = new Guid("4d4d4d4d-4d4d-4d4d-8d4d-4d4d4d4d4d4d"),
            BlockRows = 1_024,
            ShreddedVariants = shredding,
            DegreeOfParallelism = degree,
            GatheredChunkBytes = chunkBytes,
        };
        await using VortexFileWriter writer = VortexSession.Default.CreateWriter<Doc>(path, options);
        for (int start = 0; start < rows.Length; start += batch > 0 ? batch : rows.Length)
        {
            int count = batch > 0 ? Math.Min(batch, rows.Length - start) : rows.Length;
            await writer.WriteAsync<Doc>(rows.AsSpan(start, count), Ct);
        }

        await writer.CompleteAsync(Ct);
        return (writer.ChunksEmittedApart, writer.ChunksGrafted, writer.ChunksTakenOnLine, writer.ChunksGatheredThin, writer.ChunksTakenInPart);
    }

    /// <summary>
    /// Writes <paramref name="rows"/> whole in one chunk, then each variant column of the chunk under its shredding,
    /// compressed or not and in frames of a block or one, laid out whole and a column at a time: the two blobs are equal.
    /// </summary>
    private static async Task AssertSameBlobsAsync(Doc[] rows, VariantShredding attributes, VariantShredding extra)
    {
        string path = await WriteAsync(rows, null, 1, blockRows: rows.Length);
        try
        {
            await using VortexFile file = await VortexFile.OpenAsync(path, Ct);
            await foreach (RecordBatch batch in file.Scan<Doc>().ToBatchesAsync(Ct))
            {
                using (batch)
                {
                    foreach ((string name, VariantShredding plan) in new[] { (nameof(Doc.Attributes), attributes), (nameof(Doc.Extra), extra) })
                    {
                        int column = batch.Arena.GetNode(batch.RootIndex).GetFieldIndex(file.DType.IndexOfField(name));
                        foreach ((bool compress, int frameRows) in new[] { (true, 0), (true, 512), (false, 0) })
                        {
                            using ArrayBlobWriter.Workspace whole = new ArrayBlobWriter.Workspace { FrameRows = frameRows, Account = TestAccount.Shared };
                            using ArrayBlobWriter.Workspace streamed = new ArrayBlobWriter.Workspace { FrameRows = frameRows, Account = TestAccount.Shared };
                            int shredded = VariantShredder.Shred(batch.Arena, new DTypeArena(), column, plan);
                            using ArrayBlobWriter.BlobLease expected = ArrayBlobWriter.Write(
                                whole, batch.Arena, shredded, new EncodingDictionary(ComponentKind.Array, Vorticity.Editions.EditionRegistry.Newest), compress);
                            using ArrayBlobWriter.BlobLease actual = VariantShredder.Write(
                                streamed, batch.Arena, column, plan, null, new EncodingDictionary(ComponentKind.Array, Vorticity.Editions.EditionRegistry.Newest), compress);
                            Assert.True(
                                expected.Memory.Span.SequenceEqual(actual.Memory.Span),
                                $"{name}, compressed {compress}, frames of {frameRows} rows: {actual.Length} bytes a column at a time against {expected.Length} laid out whole");

                            // Each leaf written apart, the last first as lanes would finish them in any order, then grafted.
                            using ArrayBlobWriter.Workspace grafting = new ArrayBlobWriter.Workspace { FrameRows = frameRows, Account = TestAccount.Shared };
                            using ArrayBlobWriter.Workspace apart = new ArrayBlobWriter.Workspace { FrameRows = frameRows, Account = TestAccount.Shared };
                            VariantShredder.Shredding shredding = grafting.Shredding(plan);
                            shredding.Take(batch.Arena, column, null);
                            int leaves = shredding.PrepareLeaves(grafting.EncodesValidity, compress, Vorticity.Editions.EditionRegistry.Newest);

                            // What a writer reserves for the leaves it writes at once: the largest of them, each at what it
                            // lays out and the largest first, a shorter list being the head of a longer one.
                            long[] every = new long[leaves];
                            int listed = shredding.LargestLeaves(every);
                            for (int i = 0; i < listed; i++)
                            {
                                Assert.True(every[i] > 0 && (i == 0 || every[i - 1] >= every[i]), $"{name}: leaf {i} of {listed} lays out {every[i]} bytes");
                            }

                            long[] head = new long[Math.Min(2, leaves)];
                            int few = shredding.LargestLeaves(head);
                            Assert.Equal(Math.Min(head.Length, listed), few);
                            Assert.True(head.AsSpan(0, few).SequenceEqual(every.AsSpan(0, few)), $"{name}: the two largest of {listed} leaves");

                            EncodingDictionary leafIds = new EncodingDictionary(ComponentKind.Array, Vorticity.Editions.EditionRegistry.Newest);
                            for (int leaf = leaves - 1; leaf >= 0; leaf--)
                            {
                                shredding.WriteLeafApart(leaf, apart, leafIds, compress);
                            }

                            using ArrayBlobWriter.BlobLease grafted = shredding.WriteGrafted(
                                grafting, new EncodingDictionary(ComponentKind.Array, Vorticity.Editions.EditionRegistry.Newest), compress);
                            Assert.True(
                                actual.Memory.Span.SequenceEqual(grafted.Memory.Span),
                                $"{name}, compressed {compress}, frames of {frameRows} rows: {grafted.Length} bytes of {leaves} leaves grafted against {actual.Length} written in the blob");

                            // Taken in parts of 700 rows, each in an arena of its own emptied once taken, as blocks are.
                            using ArrayBlobWriter.Workspace parted = new ArrayBlobWriter.Workspace { FrameRows = frameRows, Account = TestAccount.Shared };
                            VariantShredder.Shredding inParts = parted.Shredding(plan);
                            CanonicalArena store = new CanonicalArena();
                            CanonicalArena part = new CanonicalArena();
                            int field = file.DType.IndexOfField(name);
                            inParts.Begin(store, null);
                            for (int start = 0; start < batch.RowCount; start += 700)
                            {
                                int count = Math.Min(700, batch.RowCount - start);
                                int slice = Vorticity.Layouts.CanonicalSlice.SliceAcross(batch.Arena, part, batch.RootIndex, start, count);
                                VariantShredder.Shredding.Rows taken = VariantShredder.Shredding.Prepare(part, part.GetNode(slice).GetFieldIndex(field));
                                inParts.TakeMore(in taken, start);
                                part.Reset();
                            }

                            inParts.Settle(batch.Arena, column);
                            using ArrayBlobWriter.BlobLease partedBlob = inParts.Write(
                                parted, new EncodingDictionary(ComponentKind.Array, Vorticity.Editions.EditionRegistry.Newest), compress);
                            Assert.True(
                                actual.Memory.Span.SequenceEqual(partedBlob.Memory.Span),
                                $"{name}, compressed {compress}, frames of {frameRows} rows: {partedBlob.Length} bytes taken in parts against {actual.Length} taken whole");

                            // Each part read alone into a shredding of its own, its rows numbered from its first, then added to the
                            // chunk's where the part falls, as the line takes a column's blocks: the same blob, and the same
                            // counts of the chunk's keys block by block as the parts taken in place count, blocks of 256 rows
                            // that the parts of 700 cross.
                            using ArrayBlobWriter.Workspace addedTo = new ArrayBlobWriter.Workspace { FrameRows = frameRows, Account = TestAccount.Shared };
                            VariantShredder.Shredding added = addedTo.Shredding(plan);
                            VariantShredder.Shredding alone = new VariantShredder.Shredding(plan);
                            VariantShredder.Shredding inPlace = new VariantShredder.Shredding(plan);
                            CanonicalArena addedStore = new CanonicalArena();
                            CanonicalArena aloneStore = new CanonicalArena();
                            CanonicalArena inPlaceStore = new CanonicalArena();
                            Vorticity.Indexes.ChunkBlockBounds addedBounds = new(Vorticity.Indexes.ChunkBlockBounds.Counted(plan), 256, 16);
                            Vorticity.Indexes.ChunkBlockBounds inPlaceBounds = new(Vorticity.Indexes.ChunkBlockBounds.Counted(plan), 256, 16);
                            added.Begin(addedStore, addedBounds);
                            inPlace.Begin(inPlaceStore, inPlaceBounds);
                            for (int start = 0; start < batch.RowCount; start += 700)
                            {
                                int count = Math.Min(700, batch.RowCount - start);
                                int slice = Vorticity.Layouts.CanonicalSlice.SliceAcross(batch.Arena, part, batch.RootIndex, start, count);
                                VariantShredder.Shredding.Rows taken = VariantShredder.Shredding.Prepare(part, part.GetNode(slice).GetFieldIndex(field));
                                aloneStore.Reset();
                                alone.Begin(aloneStore, null, counted: true);
                                alone.TakeMore(in taken, 0);
                                added.Append(alone, start);
                                inPlace.TakeMore(in taken, start);
                                part.Reset();
                            }

                            Assert.Equal(batch.RowCount, added.Taken);
                            added.Settle(batch.Arena, column);
                            using ArrayBlobWriter.BlobLease addedBlob = added.Write(
                                addedTo, new EncodingDictionary(ComponentKind.Array, Vorticity.Editions.EditionRegistry.Newest), compress);
                            Assert.True(
                                actual.Memory.Span.SequenceEqual(addedBlob.Memory.Span),
                                $"{name}, compressed {compress}, frames of {frameRows} rows: {addedBlob.Length} bytes of parts read alone and added against {actual.Length} taken whole");
                            Assert.Equal(inPlaceBounds.Keys.Count, addedBounds.Keys.Count);
                            for (int key = 0; key < addedBounds.Keys.Count; key++)
                            {
                                Assert.Equal(inPlaceBounds.Keys[key].Count, addedBounds.Keys[key].Count);
                                Assert.Equal(inPlaceBounds.Keys[key].First, addedBounds.Keys[key].First);
                                Assert.Equal(inPlaceBounds.Keys[key].Last, addedBounds.Keys[key].Last);
                                Assert.True(
                                    inPlaceBounds.Keys[key].Body.SequenceEqual(addedBounds.Keys[key].Body),
                                    $"{name}, key {key}: the blocks counted from parts added differ from those counted as the parts are taken");
                            }
                        }
                    }
                }
            }
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    /// <summary>A shredding names top-level variant columns only, before anything is written.</summary>
    [Fact]
    public async Task AShreddingOfAnotherColumnIsRefused()
    {
        VariantShredding plan = VariantShredding.Object(("n", VariantShredding.Primitive(VariantClass.Integer)));
        await Assert.ThrowsAsync<ArgumentException>(async () => await WriteAsync([new Doc(0, Variant.Null, null)], new() { [nameof(Doc.Id)] = plan }, 1));
        await Assert.ThrowsAsync<ArgumentException>(async () => await WriteAsync([new Doc(0, Variant.Null, null)], new() { ["Missing"] = plan }, 1));
        Assert.Throws<ArgumentException>(() => VariantShredding.Object(("n", plan), ("n", plan)));
    }

    /// <summary>
    /// Whether an encoding tree of the file holds runs of booleans: a <c>vortex.runend</c> whose values
    /// are a <c>vortex.bool</c>, which none of these rows' columns is, so a validity.
    /// </summary>
    private static bool RunsOfBooleans(VortexFile file, byte[] bytes)
    {
        Vorticity.Arrays.ArrayEncodingId[] encodings = file.ResolvedArrayEncodings.ToArray();
        foreach (VortexSegment segment in file.SegmentMap)
        {
            ReadOnlySpan<byte> blob = bytes.AsSpan((int)segment.Offset, (int)segment.Length);
            int length = blob.Length < 8 ? 0 : (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(blob[^4..]);
            if (length <= 0 || length > blob.Length - 4)
            {
                continue;
            }

            try
            {
                int budget = VortexLimits.MaxFlatBufferTables;
                if (Holds(Vorticity.Serialization.Schemas.ArrayView.Root(blob[(blob.Length - 4 - length)..^4], ref budget).Root_))
                {
                    return true;
                }
            }
            catch (VortexFormatException)
            {
                // A segment that is not an array's blob, a layout's or a statistic's: the next one.
                continue;
            }
        }

        return false;

        bool Holds(Vorticity.Serialization.Schemas.ArrayNodeView node)
        {
            bool runs = encodings[node.Encoding] == Vorticity.Arrays.ArrayEncodingId.RunEnd;
            for (int i = 0; i < node.ChildCount; i++)
            {
                Vorticity.Serialization.Schemas.ArrayNodeView child = node.GetChild(i);
                if ((runs && encodings[child.Encoding] == Vorticity.Arrays.ArrayEncodingId.Bool) || Holds(child))
                {
                    return true;
                }
            }

            return false;
        }
    }

    private static async Task<List<Doc>> RoundTripAsync(Doc[] rows, Dictionary<string, VariantShredding> shredding, int degree)
    {
        string path = await WriteAsync(rows, shredding, degree);
        try
        {
            await using VortexFile file = await VortexFile.OpenAsync(path, Ct);
            Assert.Contains(Vorticity.Arrays.ArrayEncodingId.Variant, file.ResolvedArrayEncodings.ToArray());
            return await file.Scan<Doc>().ToRecordsAsync(Ct).ToListAsync(Ct);
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    private static async Task<string> WriteAsync(Doc[] rows, Dictionary<string, VariantShredding>? shredding, int degree, int blockRows = 512)
    {
        string path = Path.Combine(Path.GetTempPath(), $"vorticity-shredded-{Guid.NewGuid():N}.vortex");
        VortexWriteOptions options = new VortexWriteOptions { BlockRows = blockRows, ShreddedVariants = shredding, DegreeOfParallelism = degree };
        await using VortexFileWriter writer = VortexSession.Default.CreateWriter<Doc>(path, options);
        await writer.WriteAsync<Doc>(rows, Ct);
        await writer.CompleteAsync(Ct);
        return path;
    }

    /// <summary>A document of any shape, most often an object of the keys a shredding may name.</summary>
    private static Variant Document(Random random)
    {
        switch (random.Next(20))
        {
            case 0:
                return Variant.Null;
            case 1:
                return Variant.From(random.NextInt64(-1_000, 1_000));
            case 2:
                return Variant.Array("a", 1L);
            case 3:
                return Variant.From("not an object at all, and long");
        }

        List<(string, Variant)> fields = [];
        void Maybe(string key, Func<Variant> value)
        {
            if (random.Next(10) < 7)
            {
                fields.Add((key, value()));
            }
        }

        Maybe("status", () => random.Next(8) switch
        {
            0 => Variant.From("502"),
            1 => Variant.Null,
            _ => Variant.From(random.Next(4) switch { 0 => random.Next(100), 1 => random.Next(30_000), 2 => random.Next(), _ => random.NextInt64() }),
        });
        Maybe("duration", () => random.Next(6) == 0 ? Variant.From(random.Next(100)) : Variant.From(random.NextDouble() * 1_000));
        Maybe("route", () => Routes[random.Next(Routes.Length)]);
        Maybe("ok", () => random.Next(9) == 0 ? Variant.From("yes") : Variant.From(random.Next(2) == 0));
        Maybe("user", () => random.Next(5) == 0
            ? Variant.From("anonymous")
            : Variant.Object(("id", random.NextInt64(1, 1_000_000)), ("name", $"user-{random.Next(50)}"), (random.Next(2) == 0 ? "role" : "team", "ops")));
        Maybe("tags", () => random.Next(4) == 0
            ? Variant.Array("x", random.Next(10))
            : Variant.Array([.. Enumerable.Range(0, random.Next(4)).Select(i => Variant.From($"tag-{random.Next(20)}"))]));
        Maybe("big", () => new string('x', random.Next(40)));
        Maybe("http.route", () => Routes[random.Next(Routes.Length)]);
        Maybe($"k{random.Next(30)}", () => random.NextDouble());
        return Variant.Object(fields.ToArray());
    }

    /// <summary>A shredding drawn at random: most often some keys of an object, each of a class that may not be its values'.</summary>
    private static VariantShredding Shredding(Random random)
    {
        if (random.Next(10) == 0)
        {
            return random.Next(2) == 0 ? VariantShredding.Primitive(VariantClass.Integer) : VariantShredding.List(VariantClass.String);
        }

        VariantClass AnyClass() => (VariantClass)random.Next(4);
        List<(string, VariantShredding)> keys = [];
        void Maybe(string key, Func<VariantShredding> field)
        {
            if (random.Next(10) < 6)
            {
                keys.Add((key, field()));
            }
        }

        Maybe("status", () => VariantShredding.Primitive(random.Next(3) == 0 ? AnyClass() : VariantClass.Integer));
        Maybe("duration", () => VariantShredding.Primitive(VariantClass.Double));
        Maybe("route", () => VariantShredding.Primitive(VariantClass.String));
        Maybe("ok", () => VariantShredding.Primitive(VariantClass.Boolean));
        Maybe("user", () => random.Next(3) == 0
            ? VariantShredding.Primitive(VariantClass.String)
            : VariantShredding.Object(("id", VariantShredding.Primitive(VariantClass.Integer)), ("name", VariantShredding.Primitive(VariantClass.String))));
        Maybe("tags", () => VariantShredding.List(VariantClass.String));
        Maybe("big", () => VariantShredding.Primitive(VariantClass.String));
        Maybe("http.route", () => VariantShredding.Primitive(VariantClass.String));
        Maybe("missing", () => VariantShredding.Primitive(AnyClass()));
        if (keys.Count == 0)
        {
            keys.Add(("route", VariantShredding.Primitive(VariantClass.String)));
        }

        return VariantShredding.Object(keys.ToArray());
    }

    [VortexRecord]
    public partial record struct Doc(long Id, Variant Attributes, Variant? Extra);
}
