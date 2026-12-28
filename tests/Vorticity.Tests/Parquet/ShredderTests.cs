using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Arrays;
using Vorticity.Arrays.Decoders.Canonical;
using Vorticity.Buffers;
using Vorticity.Parquet;
using Vorticity.Parquet.Writing;
using Vorticity.Types;
using Xunit;

namespace Vorticity.Tests.Parquet;

/// <summary>
/// The shredding of nested columns held to a walk of every row down to its leaves, on random trees of
/// structs, lists, fixed-size lists and maps: lists back to back or anywhere, nulls anywhere or none,
/// nulls that hold elements of their own.
/// </summary>
public sealed class ShredderTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void MakesTheEntriesAWalkOfEveryRowMakes()
    {
        using Shredder shredder = new(MemoryAccount.Kept);
        int ranges = 0;
        int gathered = 0;
        for (int seed = 0; seed < 400; seed++)
        {
            Random random = new(seed);
            VortexSchema schema = [("nested", Nested(random, 1 + random.Next(3))), ("flat", VortexType.Int32)];
            int rows = random.Next(8) switch { 0 => 0, 1 => 1, _ => random.Next(2, 300) };
            Tree tree = new(random, schema, rows);
            foreach (WriteColumn column in WriteSchema.Map(schema).Columns)
            {
                if (!column.Nested)
                {
                    continue;
                }

                int node = tree.Arena.GetNode(tree.Root).GetFieldIndex(column.Field);
                Shredder.LayOut(tree.Arena, node, column);
                int nodes = tree.Arena.NodeCount;
                int start = rows == 0 ? 0 : random.Next(rows);
                foreach ((int from, int count) in ((int, int)[])[(0, rows), (start, rows - start), (start, Math.Min(rows - start, 1))])
                {
                    Walk walk = new(tree.Arena, column);
                    for (int row = from; row < from + count; row++)
                    {
                        walk.Down(node, 0, row, 0, 0);
                    }

                    shredder.Shred(tree.Arena, node, from, count, column);
                    Assert.Equal(walk.Repetition, shredder.Repetition.ToArray());
                    Assert.Equal(walk.Definition, shredder.Definition.ToArray());
                    Assert.Equal(walk.Rows.Count, shredder.Values);
                    int[] found = shredder.Contiguous
                        ? Enumerable.Range(shredder.Values == 0 ? 0 : shredder.ValueRows[0], shredder.Values).ToArray()
                        : shredder.ValueRows.ToArray();
                    Assert.Equal(walk.Rows, found);
                    ranges += shredder.Contiguous ? 1 : 0;
                    gathered += shredder.Contiguous ? 0 : 1;
                }

                // The columns of a block shred side by side: what they read is laid out before, and none adds to it.
                Assert.Equal(nodes, tree.Arena.NodeCount);
            }

            tree.Arena.Reset();
        }

        Assert.True(ranges > 100 && gathered > 100, $"{ranges} ranges, {gathered} gathered.");
    }

    /// <summary>A file of nested columns is the same bytes however many cores stage it, and reads back as the rows it was given.</summary>
    [Theory]
    [InlineData(DataPageVersion.V1)]
    [InlineData(DataPageVersion.V2)]
    public async Task WritesTheSameBytesAtEveryDegree(DataPageVersion pages)
    {
        for (int seed = 0; seed < 12; seed++)
        {
            Random types = new(seed);
            VortexSchema schema =
            [
                ("a", Nested(types, 2)), ("flat", VortexType.Int32.Nullable), ("b", Nested(types, 3)), ("c", Nested(types, 1)), ("d", Nested(types, 2)),
            ];
            List<string> given = [];
            byte[]? serial = null;
            foreach (int degree in (int[])[1, 4])
            {
                string path = Path.Combine(Path.GetTempPath(), $"vorticity-shred-{Guid.NewGuid():N}.parquet");
                try
                {
                    ParquetWriteOptions options = new() { BlockRows = 512, RowGroupRows = 1024, DegreeOfParallelism = degree, DataPageVersion = pages };
                    await using (ParquetFileWriter writer = VortexSession.Default.CreateParquetWriter(path, schema, options))
                    {
                        Random values = new(seed);
                        foreach (int rows in (int[])[700, 1, 1500, 0, 90])
                        {
                            Tree tree = new(values, schema, rows);
                            using RecordBatch batch = new(tree.Arena, tree.Root, 0);
                            if (degree == 1)
                            {
                                AddRows(batch, given);
                            }

                            await writer.WriteAsync(batch, Ct);
                        }

                        await writer.CompleteAsync(Ct);
                    }

                    byte[] bytes = await System.IO.File.ReadAllBytesAsync(path, Ct);
                    serial ??= bytes;
                    Assert.True(serial.AsSpan().SequenceEqual(bytes), $"The bytes of seed {seed} differ at degree {degree}.");
                    List<string> read = [];
                    await using ParquetFile file = await ParquetFile.OpenAsync(path, Ct);
                    await foreach (RecordBatch batch in file.Scan().ToBatchesAsync(Ct))
                    {
                        using (batch)
                        {
                            AddRows(batch, read);
                        }
                    }

                    Assert.Equal(given, read);
                }
                finally
                {
                    System.IO.File.Delete(path);
                }
            }
        }
    }

    private static void AddRows(RecordBatch batch, List<string> rows)
    {
        for (int r = 0; r < batch.RowCount; r++)
        {
            rows.Add(string.Join(" | ", Enumerable.Range(0, batch.Schema.Count).Select(c => Render.Row(batch, c, r))));
        }
    }

    /// <summary>A type of <paramref name="depth"/> levels over integers, each nullable or not.</summary>
    private static VortexType Nested(Random random, int depth)
    {
        VortexType type = depth == 0
            ? VortexType.Int32
            : random.Next(5) switch
            {
                0 => VortexType.Struct([("x", Nested(random, depth - 1)), ("y", VortexType.Int32.Nullable)]),
                1 => VortexType.FixedSizeList(Nested(random, depth - 1), random.Next(1, 4)),
                2 => VortexType.Map(VortexType.Int32, Nested(random, depth - 1)),
                _ => VortexType.List(Nested(random, depth - 1)),
            };
        return random.Next(2) == 0 ? type : type.Nullable;
    }

    /// <summary>The entries of a column, a row at a time, down from the top-level field: the standard's definition of them.</summary>
    private sealed class Walk(CanonicalArena arena, WriteColumn column)
    {
        internal List<byte> Repetition { get; } = [];

        internal List<byte> Definition { get; } = [];

        internal List<int> Rows { get; } = [];

        internal void Down(int index, int step, int row, int repetition, int definition)
        {
            CanonicalNode node = arena.GetNode(EncodedForms.Canonical(arena, index));
            ValidityMask mask = ValidityMask.From(arena, node.Validity);
            int bit = mask.BitOffset + row;
            bool valid = mask.AllValid || (!mask.AllInvalid && ((mask.Bits[bit >> 3] >> (bit & 7)) & 1) != 0);
            if (!valid)
            {
                Stop(repetition, definition);
                return;
            }

            if (step == column.Steps.Length)
            {
                Stop(repetition, column.MaxDefinitionLevel);
                Rows.Add(row);
                return;
            }

            ShredStep down = column.Steps[step];
            if (down.Kind == ShredKind.Struct)
            {
                Down(node.GetFieldIndex(down.Child), step + 1, row, repetition, down.DefinedAt);
                return;
            }

            (int first, int length) = node.Kind == CanonicalKind.FixedSizeList
                ? (row * (int)node.FixedSize, (int)node.FixedSize)
                : (At(node.Offsets.Span, node.OffsetPType, row), At(node.Sizes.Span, node.SizePType, row));
            if (length == 0)
            {
                Stop(repetition, down.DefinedAt);
                return;
            }

            int elements = down.Kind == ShredKind.Map
                ? arena.GetNode(node.ElementsIndex).GetFieldIndex(down.Child)
                : node.ElementsIndex;
            for (int k = 0; k < length; k++)
            {
                Down(elements, step + 1, first + k, k == 0 ? repetition : down.RepeatedAt, down.ElementsAt);
            }
        }

        private void Stop(int repetition, int definition)
        {
            Repetition.Add((byte)repetition);
            Definition.Add((byte)definition);
        }

        private static int At(ReadOnlySpan<byte> values, PType type, int row) => type switch
        {
            PType.U8 => values[row],
            PType.U16 => MemoryMarshal.Cast<byte, ushort>(values)[row],
            PType.I64 => (int)MemoryMarshal.Cast<byte, long>(values)[row],
            _ => MemoryMarshal.Cast<byte, int>(values)[row],
        };
    }

    /// <summary>A batch of random rows of a schema.</summary>
    private sealed class Tree
    {
        private readonly Random _random;
        private readonly DTypeArena _types = new();

        internal Tree(Random random, VortexSchema schema, int rows)
        {
            _random = random;
            DType row = VortexTypes.ToDType(schema, _types);
            int[] fields = new int[schema.Count];
            for (int i = 0; i < fields.Length; i++)
            {
                fields[i] = Build(schema[i].Type, row.GetField(i), rows);
            }

            Root = Arena.AddStruct(row, rows, Validity.NonNullable, fields);
        }

        internal CanonicalArena Arena { get; } = new();

        internal int Root { get; }

        private int Build(VortexType type, DType dtype, int rows)
        {
            bool[]? nulls = null;
            Validity validity = type.IsNullable ? Nulls(rows, out nulls) : Validity.NonNullable;
            switch (type.Kind)
            {
                case VortexTypeKind.Struct:
                {
                    int[] fields = new int[type.Fields.Length];
                    for (int i = 0; i < fields.Length; i++)
                    {
                        fields[i] = Build(type.Fields[i].Type, dtype.GetField(i), rows);
                    }

                    return Arena.AddStruct(dtype, rows, validity, fields);
                }

                case VortexTypeKind.FixedSizeList:
                    return Arena.AddFixedSizeList(dtype, rows, validity, Build(type.ElementType!, dtype.ElementType, rows * type.FixedSize), (uint)type.FixedSize);
                case VortexTypeKind.List:
                case VortexTypeKind.Map:
                {
                    (long[] offsets, long[] sizes, int total) = Lists(rows, nulls);
                    int elements;
                    if (type.Kind == VortexTypeKind.List)
                    {
                        elements = Build(type.ElementType!, dtype.ElementType, total);
                    }
                    else
                    {
                        VortexSchema entry = [type.Fields[0], type.Fields[1]];
                        DType entries = VortexTypes.ToDType(entry, _types);
                        elements = Arena.AddStruct(
                            entries, total, Validity.NonNullable,
                            [Build(entry[0].Type, entries.GetField(0), total), Build(entry[1].Type, entries.GetField(1), total)]);
                    }

                    (PType offset, PType size) = _random.Next(4) switch
                    {
                        0 => (PType.I64, PType.I64),
                        1 when total <= ushort.MaxValue => (PType.U16, PType.U8),
                        2 => (PType.U32, PType.U32),
                        _ => (PType.I32, PType.I32),
                    };
                    return Arena.AddListView(dtype, rows, validity, elements, Integers(offsets, offset), offset, Integers(sizes, size), size);
                }

                default:
                {
                    if (rows > 0 && _random.Next(6) == 0)
                    {
                        int one = _random.Next();
                        return Arena.AddConstant(dtype, rows, validity, MemoryMarshal.AsBytes(new ReadOnlySpan<int>(in one)));
                    }

                    long[] values = new long[rows];
                    for (int i = 0; i < rows; i++)
                    {
                        values[i] = _random.Next(50);
                    }

                    return Arena.AddPrimitive(dtype, rows, validity, PType.I32, Integers(values, PType.I32));
                }
            }
        }

        /// <summary>Lists back to back from anywhere, their nulls empty, or not; or lists that lie anywhere, one over another.</summary>
        private (long[] Offsets, long[] Sizes, int Total) Lists(int rows, bool[]? nulls)
        {
            int most = _random.Next(5);
            int shape = _random.Next(4);
            long[] offsets = new long[rows];
            long[] sizes = new long[rows];
            long next = _random.Next(3);
            for (int i = 0; i < rows; i++)
            {
                sizes[i] = shape != 0 && nulls is not null && nulls[i] ? 0 : _random.Next(most + 1);
                offsets[i] = sizes[i] == 0 && shape == 1 ? 0 : next;
                next += sizes[i];
            }

            int total = (int)next + _random.Next(3);
            for (int i = 0; shape == 2 && i < rows; i++)
            {
                offsets[i] = _random.Next(total - (int)sizes[i] + 1);
            }

            return (offsets, sizes, total);
        }

        private Validity Nulls(int rows, out bool[] nulls)
        {
            nulls = new bool[rows];
            int shape = _random.Next(5);
            if (shape == 0)
            {
                return Validity.AllValid;
            }

            if (shape == 1 && _random.Next(3) == 0)
            {
                Array.Fill(nulls, true);
                return Validity.AllInvalid;
            }

            // Bits that may all be set, from anywhere in their first byte, what lies before and after them cleared.
            int from = _random.Next(8);
            VortexBuffer bits = Arena.Allocate(((from + rows + 7) >> 3) + 1, 16, out Span<byte> into);
            into.Clear();
            for (int i = 0; i < rows; i++)
            {
                nulls[i] = shape != 2 && _random.Next(shape == 3 ? 40 : 3) == 0;
                into[(from + i) >> 3] |= (byte)(nulls[i] ? 0 : 1 << ((from + i) & 7));
            }

            VortexSchema flag = [("flag", VortexType.Bool)];
            return Validity.Bitmap(Arena.AddBool(VortexTypes.ToDType(flag, _types).GetField(0), rows, Validity.NonNullable, bits, from));
        }

        private VortexBuffer Integers(long[] values, PType type)
        {
            int width = type.ByteWidth();
            VortexBuffer buffer = Arena.Allocate(values.Length * width, 16, out Span<byte> into);
            for (int i = 0; i < values.Length; i++)
            {
                MemoryMarshal.AsBytes(new ReadOnlySpan<long>(in values[i]))[..width].CopyTo(into[(i * width)..]);
            }

            return buffer;
        }
    }
}
