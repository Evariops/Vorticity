using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Aggregating;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Scanning;
using Vorticity.Types;
using Vorticity.Writing;
using Xunit;

namespace Vorticity.Tests.Writing;

/// <summary>
/// The rows of a canonical node appended whole to a store of its type: a struct that holds null rows, a variant among
/// them, keeps its fields and its nulls, as the rows a read delivers and as the rows of a gather.
/// </summary>
public sealed partial class StoreRowsTests
{
    [Fact]
    public async Task ANullableVariantKeepsItsNullRowsAndItsValues()
    {
        Row[] rows = new Row[3_000];
        for (int i = 0; i < rows.Length; i++)
        {
            rows[i] = new Row(i, (i % 3) switch
            {
                0 => (Variant?)null,
                1 when i % 7 == 0 => Variant.Null,
                _ => Variant.Object(("n", Variant.From(i)), ("list", Variant.Array(Variant.From("a"), Variant.From(i % 5)))),
            });
        }

        string path = Path.Combine(AppContext.BaseDirectory, $"store-rows-{Environment.ProcessId}-{Guid.NewGuid():N}.vortex");
        await using (VortexFileWriter writer = VortexSession.Default.CreateWriter<Row>(path, new VortexWriteOptions { RowBlockSize = 512 }))
        {
            await writer.WriteAsync<Row>(rows, Ct);
            await writer.CompleteAsync(Ct);
        }

        try
        {
            VortexSessionOptions options = VortexSession.Default.Options;
            DType dtype = VortexTypes.ToDType(VortexType.Variant.Nullable, new DTypeArena());
            ColumnStore whole = ColumnStores.Create(dtype, TestAccount.Shared, options.Extensions);
            ColumnStore odd = ColumnStores.Create(dtype, TestAccount.Shared, options.Extensions);
            List<int> oddRows = [];
            int seen = 0;
            await using VortexFile file = await VortexFile.OpenAsync(path, Ct);
            await foreach (RecordBatch batch in file.ScanBuilder().Project("Extra").ExecuteAsync().WithCancellation(Ct))
            {
                using (batch)
                {
                    int node = batch.Arena.GetNode(batch.RootIndex).GetFieldIndex(0);
                    StoreRows.Append(whole, batch.Arena, node);

                    // A gather of the odd rows, which keeps nulls where they fall.
                    List<int> picked = [];
                    for (int row = 1; row < batch.RowCount; row += 2)
                    {
                        picked.Add(row);
                        oddRows.Add(seen + row);
                    }

                    StoreRows.Append(odd, batch.Arena, Vorticity.Compute.CanonicalFilter.Apply(batch.Arena, node, [.. picked]));
                    seen += batch.RowCount;
                }
            }

            Assert.Equal(rows.Length, seen);
            Assert.Equal(Texts(rows, null), Read(whole));
            Assert.Equal(Texts(rows, oddRows), Read(odd));
            whole.Release();
            odd.Release();
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    /// <summary>
    /// Lists whose views overlap, a row of more elements than a gathering window and 99 rows over the same thousand, are
    /// appended whole, every element in its row's order, a window of indices at a time, and a null row holds none.
    /// </summary>
    [Fact]
    public void ListsWhoseViewsOverlapAreGatheredAWindowAtATime()
    {
        DTypeArena types = new DTypeArena();
        DType i64 = types.Primitive(PType.I64, Nullability.NonNullable);
        DType list = types.List(i64, Nullability.Nullable);
        const int Elements = 70_000;
        const int Rows = 101;
        CanonicalArena arena = new CanonicalArena();
        VortexBuffer values = arena.Allocate(Elements * sizeof(long), sizeof(long), out Span<byte> valueBytes);
        Span<long> elements = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, long>(valueBytes);
        for (int e = 0; e < Elements; e++)
        {
            elements[e] = e * 3L;
        }

        int elementsNode = arena.AddPrimitive(i64, Elements, Validity.NonNullable, PType.I64, values);
        VortexBuffer offsets = arena.Allocate(Rows * sizeof(int), sizeof(int), out Span<byte> offsetBytes);
        VortexBuffer sizes = arena.Allocate(Rows * sizeof(int), sizeof(int), out Span<byte> sizeBytes);
        VortexBuffer bits = arena.Allocate(16, 8, out Span<byte> bitBytes);
        bitBytes.Clear();
        Span<int> starts = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, int>(offsetBytes);
        Span<int> lengths = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, int>(sizeBytes);
        List<long[]> expected = [];
        for (int row = 0; row < Rows; row++)
        {
            (starts[row], lengths[row]) = row == 0 ? (0, Elements) : row == Rows - 1 ? (0, 0) : (5, 1_000);
            bool present = row != Rows - 1;
            bitBytes[row >> 3] |= present ? (byte)(1 << (row & 7)) : (byte)0;
            expected.Add(present ? elements.Slice(starts[row], lengths[row]).ToArray() : []);
        }

        int valid = arena.AddBool(types.Bool(Nullability.NonNullable), Rows, Validity.NonNullable, bits, 0);
        int node = arena.AddListView(list, Rows, Validity.Bitmap(valid), elementsNode, offsets, PType.I32, sizes, PType.I32);
        ColumnStore store = ColumnStores.Create(list, TestAccount.Shared, VortexSession.Default.Options.Extensions);
        CanonicalArena built = new CanonicalArena(16, TestAccount.Shared);
        try
        {
            StoreRows.Append(store, arena, node);
            Assert.Equal(Rows, store.Rows);
            CanonicalNode read = built.GetNode(store.Build(built, Rows));
            long[] at = new long[Rows];
            long[] counts = new long[Rows];
            Vorticity.Arrays.Decoders.Canonical.CanonicalSupport.ReadIntegers(read.Offsets.Span, read.OffsetPType, 0, at);
            Vorticity.Arrays.Decoders.Canonical.CanonicalSupport.ReadIntegers(read.Sizes.Span, read.SizePType, 0, counts);
            ReadOnlySpan<long> stored = built.GetNode(read.ElementsIndex).Values.Cast<long>();
            for (int row = 0; row < Rows; row++)
            {
                Assert.Equal(expected[row], stored.Slice((int)at[row], (int)counts[row]).ToArray());
            }
        }
        finally
        {
            store.Release();
            built.Reset();
            arena.Reset();
        }
    }

    /// <summary>
    /// Lists back to back in row order, as a decoded list view holds them, are appended as one window of their elements: from
    /// element 10 on, empty lists among them, and null rows whose views point elsewhere, which hold none.
    /// </summary>
    [Fact]
    public void ListsBackToBackAreAppendedAsOneWindow()
    {
        DTypeArena types = new DTypeArena();
        DType i64 = types.Primitive(PType.I64, Nullability.NonNullable);
        DType list = types.List(i64, Nullability.Nullable);
        const int Elements = 1_000;
        const int Rows = 200;
        CanonicalArena arena = new CanonicalArena();
        VortexBuffer values = arena.Allocate(Elements * sizeof(long), sizeof(long), out Span<byte> valueBytes);
        Span<long> elements = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, long>(valueBytes);
        for (int e = 0; e < Elements; e++)
        {
            elements[e] = (e * 5L) - 7;
        }

        int elementsNode = arena.AddPrimitive(i64, Elements, Validity.NonNullable, PType.I64, values);
        VortexBuffer offsets = arena.Allocate(Rows * sizeof(int), sizeof(int), out Span<byte> offsetBytes);
        VortexBuffer sizes = arena.Allocate(Rows * sizeof(int), sizeof(int), out Span<byte> sizeBytes);
        VortexBuffer bits = arena.Allocate((Rows + 7) / 8, 8, out Span<byte> bitBytes);
        bitBytes.Clear();
        Span<int> starts = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, int>(offsetBytes);
        Span<int> lengths = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, int>(sizeBytes);
        List<long[]> expected = [];
        int next = 10;
        for (int row = 0; row < Rows; row++)
        {
            bool present = row % 9 != 4;
            int length = row % 3;
            (starts[row], lengths[row]) = present ? (next, length) : (0, 5);
            next += present ? length : 0;
            bitBytes[row >> 3] |= present ? (byte)(1 << (row & 7)) : (byte)0;
            expected.Add(present ? elements.Slice(starts[row], lengths[row]).ToArray() : []);
        }

        int valid = arena.AddBool(types.Bool(Nullability.NonNullable), Rows, Validity.NonNullable, bits, 0);
        int node = arena.AddListView(list, Rows, Validity.Bitmap(valid), elementsNode, offsets, PType.I32, sizes, PType.I32);
        ColumnStore store = ColumnStores.Create(list, TestAccount.Shared, VortexSession.Default.Options.Extensions);
        CanonicalArena built = new CanonicalArena(16, TestAccount.Shared);
        try
        {
            StoreRows.Append(store, arena, node);
            Assert.Equal(Rows, store.Rows);
            CanonicalNode read = built.GetNode(store.Build(built, Rows));
            long[] at = new long[Rows];
            long[] counts = new long[Rows];
            Vorticity.Arrays.Decoders.Canonical.CanonicalSupport.ReadIntegers(read.Offsets.Span, read.OffsetPType, 0, at);
            Vorticity.Arrays.Decoders.Canonical.CanonicalSupport.ReadIntegers(read.Sizes.Span, read.SizePType, 0, counts);
            ReadOnlySpan<long> stored = built.GetNode(read.ElementsIndex).Values.Cast<long>();
            for (int row = 0; row < Rows; row++)
            {
                Assert.Equal(expected[row], stored.Slice((int)at[row], (int)counts[row]).ToArray());
            }
        }
        finally
        {
            store.Release();
            built.Reset();
            arena.Reset();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ALengthFixedListsNullsAreItsElementsAndItsRows(bool nullRows)
    {
        const int Rows = 100;
        const int Size = 3;
        DTypeArena types = new DTypeArena();
        DType element = types.Primitive(PType.I32, Nullability.Nullable);
        DType dtype = types.FixedSizeList(element, Size, Nullability.Nullable);
        CanonicalArena arena = new CanonicalArena();
        VortexBuffer values = arena.Allocate(Rows * Size * sizeof(int), sizeof(int), out Span<byte> valueBytes);
        Span<int> elements = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, int>(valueBytes);
        for (int e = 0; e < elements.Length; e++)
        {
            elements[e] = e + 1;
        }

        int inner = arena.AddPrimitive(element, Rows * Size, Valid(arena, types, Rows * Size, static e => e % 4 != 1), PType.I32, values);
        Validity valid = nullRows ? Valid(arena, types, Rows, static row => row % 5 != 2) : Validity.AllValid;
        int node = arena.AddFixedSizeList(dtype, Rows, valid, inner, Size);

        // Appended twice, the second time past the rows and the elements of the first.
        ColumnStore store = ColumnStores.Create(dtype, TestAccount.Shared, VortexSession.Default.Options.Extensions);
        StoreRows.Append(store, arena, node);
        StoreRows.Append(store, arena, node);
        CanonicalArena built = new CanonicalArena(16, TestAccount.Shared);
        int index = store.Build(built, 2 * Rows);
        CanonicalNode list = built.GetNode(index);
        ReadOnlySpan<ulong> rowsHeld = ArenaWords.Validity(built, index);
        ReadOnlySpan<ulong> elementsHeld = ArenaWords.Validity(built, list.ElementsIndex);
        ReadOnlySpan<int> read = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, int>(built.GetNode(list.ElementsIndex).Values.Span);
        for (int row = 0; row < 2 * Rows; row++)
        {
            bool held = !nullRows || row % Rows % 5 != 2;
            Assert.Equal(held, StorageValues.IsValid(rowsHeld, row));
            for (int k = 0; held && k < Size; k++)
            {
                int e = (row * Size) + k;
                int from = e % (Rows * Size);
                Assert.Equal(from % 4 != 1, StorageValues.IsValid(elementsHeld, e));
                Assert.True(from % 4 == 1 || read[e] == from + 1);
            }
        }

        // The spans above read the store's blocks, which go back to the pool once nothing holds the store.
        store.Release();
        GC.KeepAlive(built);
    }

    private static Validity Valid(CanonicalArena arena, DTypeArena types, int count, Func<int, bool> valid)
    {
        VortexBuffer bits = arena.Allocate((count + 63) / 64 * 8, 8, out Span<byte> bytes);
        bytes.Clear();
        for (int i = 0; i < count; i++)
        {
            bytes[i >> 3] |= (byte)(valid(i) ? 1 << (i & 7) : 0);
        }

        return Validity.Bitmap(arena.AddBool(types.Bool(Nullability.NonNullable), count, Validity.NonNullable, bits, 0));
    }

    [Fact]
    public void ATextThatIsNotUtf8LeavesTheRowsBeforeItWithTheirNulls()
    {
        // "a", null, "b", null, then bytes that are not UTF-8, then "c": the append refuses the fifth row and keeps the four
        // before it, their nulls marked as an append of each row would have left them, not empty texts.
        DTypeArena types = new DTypeArena();
        DType utf8 = types.Utf8(Nullability.Nullable);
        byte[][] texts = [[(byte)'a'], [], [(byte)'b'], [], [0xFF, 0xFE], [(byte)'c']];
        bool[] present = [true, false, true, false, true, true];
        CanonicalArena arena = new CanonicalArena();
        VortexBuffer views = arena.Allocate(texts.Length * 16, 16, out Span<byte> viewBytes);
        VortexBuffer bits = arena.Allocate(8, 8, out Span<byte> bitBytes);
        bitBytes.Clear();
        viewBytes.Clear();
        for (int row = 0; row < texts.Length; row++)
        {
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(viewBytes[(row * 16)..], texts[row].Length);
            texts[row].CopyTo(viewBytes[((row * 16) + 4)..]);
            bitBytes[row >> 3] |= present[row] ? (byte)(1 << (row & 7)) : (byte)0;
        }

        int valid = arena.AddBool(types.Bool(Nullability.NonNullable), texts.Length, Validity.NonNullable, bits, 0);
        int node = arena.AddVarBinView(utf8, texts.Length, Validity.Bitmap(valid), views, []);
        VortexSessionOptions options = VortexSession.Default.Options;
        ColumnStore store = ColumnStores.Create(utf8, TestAccount.Shared, options.Extensions);
        try
        {
            Assert.Throws<VortexSchemaException>(() => StoreRows.Append(store, arena, node));
            Assert.Equal(4, store.Rows);
            CanonicalArena built = new CanonicalArena(16, TestAccount.Shared);
            try
            {
                // No words, every row valid.
                ReadOnlySpan<ulong> kept = ArenaWords.Validity(built, store.Build(built, 4));
                Assert.Equal(0b0101UL, (kept.IsEmpty ? ulong.MaxValue : kept[0]) & 0b1111UL);
            }
            finally
            {
                built.Reset();
            }
        }
        finally
        {
            store.Release();
            arena.Reset();
        }
    }

    /// <summary>The rows' variants as text, null for a null row: those of <paramref name="picked"/>, or all.</summary>
    private static List<string?> Texts(Row[] rows, List<int>? picked)
    {
        List<string?> texts = [];
        foreach (int row in picked ?? [.. System.Linq.Enumerable.Range(0, rows.Length)])
        {
            texts.Add(rows[row].Extra?.ToJson());
        }

        return texts;
    }

    /// <summary>What <paramref name="store"/> holds, built into an arena and read back as variants.</summary>
    private static List<string?> Read(ColumnStore store)
    {
        CanonicalArena arena = new CanonicalArena(16, TestAccount.Shared);
        try
        {
            int rows = store.Rows;
            int node = store.Build(arena, rows);
            Variant?[] values = new Variant?[rows];
            ColumnData.CopyVariants(arena, node, values.AsSpan());
            List<string?> texts = [];
            foreach (Variant? value in values)
            {
                texts.Add(value?.ToJson());
            }

            return texts;
        }
        finally
        {
            arena.Reset();
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [VortexRecord]
    public partial record struct Row(int Id, Variant? Extra);
}
