// The contract BETWEEN the two passes, which no order test and no golden vector can see.
//
// Pass 1 says how many bytes each row needs; pass 2 writes them. If pass 1 over-counts, the keys
// still sort correctly and still match their golden bytes - they simply carry trailing bytes
// nobody wrote, which read as whatever the pooled buffer happened to hold. That is a real bug
// (two encodings of the same row can then differ) and it is invisible to every other test in this
// folder, so it gets its own: encode the same input into two destinations pre-filled with
// DIFFERENT bytes and require the results to be identical. A byte the encoder never wrote is the
// one thing that would differ.
using System;
using System.Linq;
using Vorticity.Types;
using Vorticity.Types.Numerics;
using Vorticity.RowEncoding;
using Xunit;

namespace Vorticity.Tests.RowEncoding;

public sealed class RowTwoPassTests
{
    /// <summary>Builds a column set exercising every encoder path, including both null bodies.</summary>
    internal static int[] EveryPath(RowFixture fixture, out RowSortField[] fields)
    {
        int ints = fixture.Primitive<int>(PType.I32, [1, -2, 3, 4], [true, true, false, true]);
        int flags = fixture.Bool([true, false, true, false], [true, false, true, true]);
        int nulls = fixture.Nulls(4);
        int money = fixture.Decimal([1, -2, 3, 4], precision: 7, scale: 2, DecimalStorageType.I64);
        int text = fixture.VarBin(
        [
            RowTestHelp.Utf8("a value long enough to cross the thirty-two byte block boundary"),
            null,
            [],
            RowTestHelp.Utf8("x"),
        ]);

        int structChildText = fixture.VarBin(
            [RowTestHelp.Utf8("one"), RowTestHelp.Utf8("two"), RowTestHelp.Utf8("three"), null]);
        int structChildInt = fixture.Primitive<int>(PType.I32, [9, 8, 7, 6]);
        int composite = fixture.Struct(
            ["t", "i"], [structChildText, structChildInt], rows: 4, valid: [true, false, true, false]);

        int fslElements = fixture.Primitive<int>(PType.I32, [1, 2, 3, 4, 5, 6, 7, 8]);
        int list = fixture.FixedSizeList(fslElements, size: 2, rows: 4, valid: [true, false, true, true]);

        int varElements = fixture.VarBin(
            [RowTestHelp.Utf8("p"), null, RowTestHelp.Utf8("qq"), RowTestHelp.Utf8("rrr"),
             [], RowTestHelp.Utf8("s"), RowTestHelp.Utf8("t"), RowTestHelp.Utf8("u")]);
        int varList = fixture.FixedSizeList(varElements, size: 2, rows: 4, valid: [false, true, true, false]);

        fields =
        [
            RowSortField.Ascending,
            new RowSortField(descending: true, nullsFirst: false),
            RowSortField.Ascending,
            new RowSortField(descending: true, nullsFirst: true),
            new RowSortField(descending: false, nullsFirst: false),
            RowSortField.Ascending,
            new RowSortField(descending: true, nullsFirst: true),
            RowSortField.Ascending,
        ];

        return [ints, flags, nulls, money, text, composite, list, varList];
    }

    /// <summary>
    /// Every byte the size pass reserved is written by the write pass - proved by writing into two
    /// differently pre-filled buffers and requiring the same answer.
    /// </summary>
    [Fact]
    public void EveryReservedByteIsWritten()
    {
        using RowFixture fixture = new RowFixture();
        int[] columns = EveryPath(fixture, out RowSortField[] fields);
        const int rows = 4;

        int[] sizes = new int[rows];
        int total = RowEncoder.ComputeSizes(fixture.Arena, columns, fields, sizes);
        int[] offsets = new int[rows];
        Assert.Equal(total, RowEncoder.ComputeOffsets(sizes, offsets));

        byte[] overZeros = new byte[total];
        byte[] overOnes = new byte[total];
        Array.Fill(overOnes, (byte)0xFF);

        int[] cursorsA = new int[rows];
        int[] cursorsB = new int[rows];
        RowEncoder.Encode(fixture.Arena, columns, fields, offsets, cursorsA, overZeros);
        RowEncoder.Encode(fixture.Arena, columns, fields, offsets, cursorsB, overOnes);

        Assert.Equal(overZeros, overOnes);

        // And the write pass advanced each cursor by exactly what the size pass reserved, which is
        // what lets the cursor array double as the output's per-row sizes.
        Assert.Equal(sizes, cursorsA);
        Assert.Equal(sizes, cursorsB);
    }

    /// <summary>The pooled entry point agrees with the span entry point, byte for byte.</summary>
    [Fact]
    public void ThePooledAndSpanEntryPointsAgree()
    {
        using RowFixture fixture = new RowFixture();
        int[] columns = EveryPath(fixture, out RowSortField[] fields);
        const int rows = 4;

        int[] sizes = new int[rows];
        int total = RowEncoder.ComputeSizes(fixture.Arena, columns, fields, sizes);
        int[] offsets = new int[rows];
        _ = RowEncoder.ComputeOffsets(sizes, offsets);
        byte[] manual = new byte[total];
        RowEncoder.Encode(fixture.Arena, columns, fields, offsets, new int[rows], manual);

        using RowKeys keys = RowEncoder.Encode(fixture.Arena, columns, fields);
        Assert.Equal(rows, keys.RowCount);
        Assert.Equal(total, keys.TotalBytes);
        Assert.Equal(manual, keys.Elements.ToArray());
        Assert.Equal(sizes, keys.Sizes.ToArray());
        Assert.Equal(offsets, keys.Offsets.ToArray());
    }

    /// <summary>
    /// Keys encoded into the keys of another batch, a stream's, are those a new encoding gives: of more rows and longer
    /// texts than the keys held, which grow, then of fewer and shorter, which the buffers hold; nothing of the keys before
    /// is read past what the new ones hold.
    /// </summary>
    [Fact]
    public void KeysEncodedIntoAnotherBatchsAreThoseANewEncodingGives()
    {
        using RowFixture fixture = new RowFixture();
        int[] small = EveryPath(fixture, out RowSortField[] fields);
        Random random = new Random(2026_11_11);
        byte[]?[] texts = [.. Enumerable.Range(0, 3_000).Select(i => i % 17 == 0 ? null : System.Text.Encoding.UTF8.GetBytes(new string('k', random.Next(0, 80))))];
        int text = fixture.VarBin(texts);
        int number = fixture.Primitive<long>(PType.I64, [.. Enumerable.Range(0, 3_000).Select(_ => random.NextInt64())]);
        int few = fixture.VarBin([RowTestHelp.Utf8("x"), null]);
        int fewNumbers = fixture.Primitive<long>(PType.I64, [7, -7]);
        RowSortField[] two = [RowSortField.Ascending, new RowSortField(descending: true, nullsFirst: true)];

        using RowKeys stream = RowEncoder.Encode(fixture.Arena, small, fields);
        foreach ((int[] columns, RowSortField[] order) in ((int[], RowSortField[])[])[([text, number], two), ([few, fewNumbers], two), (small, fields)])
        {
            using RowKeys fresh = RowEncoder.Encode(fixture.Arena, columns, order);
            Assert.Same(stream, RowEncoder.Encode(fixture.Arena, columns, order, stream));
            Assert.Equal(fresh.RowCount, stream.RowCount);
            Assert.Equal(fresh.TotalBytes, stream.TotalBytes);
            Assert.Equal(fresh.Elements.ToArray(), stream.Elements.ToArray());
            Assert.Equal(fresh.Sizes.ToArray(), stream.Sizes.ToArray());
            Assert.Equal(fresh.Offsets.ToArray(), stream.Offsets.ToArray());
            Assert.Throws<ArgumentOutOfRangeException>(() => stream.Row(fresh.RowCount).Length);
        }
    }

    /// <summary>Encoding is deterministic: the same input twice gives the same bytes.</summary>
    [Fact]
    public void EncodingTheSameInputTwiceGivesTheSameBytes()
    {
        using RowFixture fixture = new RowFixture();
        int[] columns = EveryPath(fixture, out RowSortField[] fields);

        using RowKeys first = RowEncoder.Encode(fixture.Arena, columns, fields);
        byte[] snapshot = first.Elements.ToArray();
        using RowKeys second = RowEncoder.Encode(fixture.Arena, columns, fields);

        Assert.Equal(snapshot, second.Elements.ToArray());
    }

    /// <summary>The sizing pass does not walk fixed-width columns, so its cost is theirs to prove.</summary>
    [Fact]
    public void SizesAreTheSumOfTheColumnsContributions()
    {
        using RowFixture fixture = new RowFixture();
        int ints = fixture.Primitive<int>(PType.I32, [1, 2, 3]);
        int text = fixture.VarBin([RowTestHelp.Utf8("a"), [], null]);
        RowSortField[] fields = [RowSortField.Ascending, RowSortField.Ascending];

        int[] sizes = new int[3];
        int total = RowEncoder.ComputeSizes(fixture.Arena, [ints, text], fields, sizes);

        // i32 is 5 bytes on every row; the text is 34, 1 and 1.
        Assert.Equal([5 + 34, 5 + 1, 5 + 1], sizes);
        Assert.Equal(5 + 34 + 5 + 1 + 5 + 1, total);
    }

    /// <summary>The batch overload encodes the root struct's fields as columns, in schema order.</summary>
    [Fact]
    public void TheBatchOverloadEncodesTheRootFields()
    {
        using RowFixture fixture = new RowFixture();
        int a = fixture.Primitive<int>(PType.I32, [2, 1]);
        int b = fixture.Primitive<int>(PType.I32, [10, 20]);
        int root = fixture.Struct(["a", "b"], [a, b], rows: 2);
        RowSortField[] fields = [RowSortField.Ascending, RowSortField.Ascending];

        using RecordBatch batch = new RecordBatch(fixture.Arena, root, 0);
        using RowKeys fromBatch = RowEncoder.Encode(batch, fields);
        using RowKeys fromColumns = RowEncoder.Encode(fixture.Arena, [a, b], fields);

        Assert.Equal(fromColumns.Elements.ToArray(), fromBatch.Elements.ToArray());
    }

    [Fact]
    public void SortingIndicesPutsThemInKeyOrder()
    {
        using RowFixture fixture = new RowFixture();
        int column = fixture.Primitive<int>(PType.I32, [5, 1, 4, 1, 9], [true, true, false, true, true]);
        using RowKeys keys = RowEncoder.Encode(
            fixture.Arena, [column], [new RowSortField(descending: false, nullsFirst: false)]);

        int[] indices = [0, 1, 2, 3, 4];
        keys.SortIndices(indices);

        // Nulls last: 1, 1, 5, 9, then the null.
        Assert.Equal(2, indices[^1]);
        Assert.True(keys.Compare(indices[0], indices[1]) <= 0);
        Assert.True(keys.Compare(indices[1], indices[2]) <= 0);
        Assert.True(keys.Compare(indices[2], indices[3]) <= 0);
    }

    /// <summary>
    /// Thousands of rows, keys of a text sharing long prefixes, some null, then an integer, their indices shuffled: sorted,
    /// they are a permutation of the indices, in the order a comparison of the keys gives.
    /// </summary>
    [Fact]
    public void SortingManyShuffledIndicesPutsThemInKeyOrder()
    {
        using RowFixture fixture = new RowFixture();
        Random random = new Random(2026_11_11);
        const int Rows = 5_000;
        byte[]?[] texts = new byte[]?[Rows];
        int[] numbers = new int[Rows];
        for (int i = 0; i < Rows; i++)
        {
            texts[i] = random.Next(20) == 0 ? null : System.Text.Encoding.UTF8.GetBytes($"service-name-shared-prefix-{random.Next(30)}/{new string('x', random.Next(0, 12))}");
            numbers[i] = random.Next(-50, 50);
        }

        int text = fixture.VarBin(texts);
        int number = fixture.Primitive<int>(PType.I32, numbers);
        using RowKeys keys = RowEncoder.Encode(fixture.Arena, [text, number], [RowSortField.Ascending, new RowSortField(descending: true, nullsFirst: false)]);
        int[] indices = [.. Enumerable.Range(0, Rows).OrderBy(_ => random.Next())];
        keys.SortIndices(indices);

        Assert.Equal(Enumerable.Range(0, Rows), indices.Order());
        for (int i = 1; i < Rows; i++)
        {
            Assert.True(keys.Compare(indices[i - 1], indices[i]) <= 0, $"rows {indices[i - 1]} and {indices[i]} at {i}");
        }
    }

    /// <summary>
    /// Keys of two texts of a few values, one of them the start of another and one empty, and an instant few rows share:
    /// what a run of rows shares past the bytes that sorted it is passed over at once, whether it ends within a text's
    /// padding, within the instant or with the key, and the rows of one key stay in their order.
    /// </summary>
    [Theory]
    [InlineData(20_000, 5, 7)]
    [InlineData(20_000, 1, 1)]
    [InlineData(3_000, 2, 40)]
    public void KeysOfRepeatedTextsSortByWhatTheyDoNotShare(int rows, int services, int instants)
    {
        using RowFixture fixture = new RowFixture();
        Random random = new Random(rows + services);
        string[] names = ["", "api", "api-gateway", "a service of a name longer than the thirty-two bytes of a block", "z"];
        string[] metrics = ["cpu.user", "cpu.user.percent", "http.server.request.duration.seconds"];
        byte[]?[] first = new byte[]?[rows];
        byte[]?[] second = new byte[]?[rows];
        long[] at = new long[rows];
        for (int i = 0; i < rows; i++)
        {
            first[i] = System.Text.Encoding.UTF8.GetBytes(names[random.Next(services)]);
            second[i] = random.Next(9) == 0 ? null : System.Text.Encoding.UTF8.GetBytes(metrics[random.Next(metrics.Length)]);
            at[i] = 1_790_000_000_000L + (random.Next(instants) * 1_000L);
        }

        using RowKeys keys = RowEncoder.Encode(
            fixture.Arena, [fixture.VarBin(first), fixture.VarBin(second), fixture.Primitive<long>(PType.I64, at)],
            [RowSortField.Ascending, RowSortField.Ascending, RowSortField.Ascending]);
        int[] sorted = [.. Enumerable.Range(0, rows)];
        keys.SortStable(sorted);

        int[] expected = [.. Enumerable.Range(0, rows)];
        Array.Sort(expected, (left, right) => keys.Compare(left, right) is var order && order != 0 ? order : left.CompareTo(right));
        Assert.Equal(expected, sorted);
    }

    /// <summary>
    /// Keys sharing a text of 64 KiB: the radix passes stop going down past 512 bytes, and the rest of each run is sorted by
    /// comparison, a permutation in key order, rows of one key in ascending order. Each eight bytes shared went a frame down
    /// before, 8 400 frames for these keys, past a thread's stack.
    /// </summary>
    [Fact]
    public void KeysSharingALongPrefixSortWithoutGoingDownAFrameAnEightBytes()
    {
        using RowFixture fixture = new RowFixture();
        Random random = new Random(2026_11_24);
        const int Rows = 200;
        string shared = new string('k', 64 << 10);
        byte[]?[] texts = new byte[]?[Rows];
        for (int i = 0; i < Rows; i++)
        {
            // Some rows part from the others at 1 000 or 30 000 bytes in, the rest at the end, a few with one key.
            string text = i % 17 == 0 ? shared[..1_000] + "a" + shared : i % 23 == 0 ? shared[..30_000] + "b" + shared : shared;
            texts[i] = System.Text.Encoding.UTF8.GetBytes(text + (char)('a' + random.Next(4)));
        }

        int column = fixture.VarBin(texts);
        using RowKeys keys = RowEncoder.Encode(fixture.Arena, [column], [RowSortField.Ascending]);
        int[] ordered = [.. Enumerable.Range(0, Rows)];
        keys.SortIndices(ordered);

        Assert.Equal(Enumerable.Range(0, Rows), ordered.Order());
        for (int i = 1; i < Rows; i++)
        {
            int compared = keys.Compare(ordered[i - 1], ordered[i]);
            Assert.True(compared < 0 || (compared == 0 && ordered[i - 1] < ordered[i]), $"rows {ordered[i - 1]} and {ordered[i]} at {i}");
        }
    }

    [Fact]
    public void DisposedKeysRefuseEveryAccessor()
    {
        using RowFixture fixture = new RowFixture();
        int column = fixture.Primitive<int>(PType.I32, [1]);
        RowKeys keys = RowEncoder.Encode(fixture.Arena, [column], [RowSortField.Ascending]);
        keys.Dispose();

        Assert.Throws<ObjectDisposedException>(() => keys.Row(0).Length);
        Assert.Throws<ObjectDisposedException>(() => keys.Elements.Length);
        Assert.Throws<ObjectDisposedException>(() => keys.Offsets.Length);
        Assert.Throws<ObjectDisposedException>(() => keys.Sizes.Length);

        // Disposing twice must not return a pooled buffer twice, which would be corruption.
        keys.Dispose();
    }
}
