// A file's row count is the writer's word, and a hostile file gives any. The decode of a column holds what it makes to the
// read's decompression ceiling, so a file of a few kilobytes that declares two billion rows is refused rather than
// allocated. A filter answered on a column's encoding reads the same count, and must be held to the same ceiling: past it,
// the encoding is not asked, and the ordinary decode answers the rows a batch at a time, or refuses them, as it does
// without a filter.
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipelines;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Expressions;
using Vorticity.File;
using Vorticity.IO;
using Vorticity.Scanning;
using Vorticity.Types;
using Vorticity.Writing;
using Xunit;

namespace Vorticity.Tests.Scan;

public sealed class ForgedRowCountTests
{
    /// <summary>The rows each file holds, a count no other number of its bytes takes: where it is written, it is forged.</summary>
    internal const int Rows = 0x12345;

    private static readonly Dictionary<string, Task<byte[]>> Written = new()
    {
        ["dictionary"] = WriteAsync(i => ((i * 7919L) % 7) * 1_000_003L),
        ["runs"] = WriteAsync(i => (i / 5000) % 7),
        ["sparse"] = WriteAsync(i => i % 4001 == 0 ? 3 : 0),
        ["blocks"] = WriteAsync(i => i % 4001 == 0 ? 3 : i, BlockRows),
    };

    /// <summary>The rows of each block of the file of many blocks.</summary>
    internal const int BlockRows = 8192;

    /// <summary>
    /// The count forged to 2^31 - 63 rows and past: a bitmap of the rows counted its words in 32 bits, and a filtered read
    /// threw an argument error where a file can only be read or refused as malformed.
    /// </summary>
    [Theory]
    [InlineData("dictionary", 2_147_483_585L)]
    [InlineData("sparse", 2_147_483_585L)]
    [InlineData("sparse", int.MaxValue)]
    public async Task AFilteredReadOfACountPastWhatABitmapCountsReadsOrIsRefused(string shape, long forged)
    {
        byte[] bytes = Forged(await Written[shape], forged);
        _ = await Refusals.ReadOrRefusedAsync<VortexFormatException>(() => ReadAsync(bytes, VortexOpenOptions.Default, filtered: true));
    }

    /// <summary>
    /// The count of a file of many blocks forged to more blocks than a mask of them counts, and to as many as it counts
    /// short of a word's worth: a filtered read reads the file or refuses it as malformed, never with an overflow. Its zone
    /// map, of ten zones, refuses the count when the file opens; the mask's own refusal is held by
    /// <see cref="BlockMaskTests"/>.
    /// </summary>
    [Theory]
    [InlineData(2_147_483_585L * BlockRows)]
    [InlineData((int.MaxValue + 1L) * BlockRows)]
    [InlineData(1L << 62)]
    [InlineData(long.MaxValue)]
    [InlineData(-1L)]
    public async Task AFilteredReadOfMoreBlocksThanAMaskCountsReadsOrIsRefused(long forged)
    {
        byte[] bytes = Forged(await Written["blocks"], forged);
        _ = await Refusals.ReadOrRefusedAsync<VortexFormatException>(() => ReadAsync(bytes, VortexOpenOptions.Default, filtered: true));
    }

    /// <summary>The words of a bit a row, up to the most rows an array counts.</summary>
    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(64, 1)]
    [InlineData(65, 2)]
    [InlineData(2_147_483_584, 33_554_431)]
    [InlineData(2_147_483_585, 33_554_432)]
    [InlineData(int.MaxValue, 33_554_432)]
    public void ABitmapCountsItsWordsPastTwoBillionRows(int rows, int words)
    {
        Assert.Equal(words, Vorticity.Compute.PredicateBits.WordsOf(rows));
    }

    /// <summary>
    /// The count forged past the ceiling of 4 MiB: the filtered read answers as the read without it does, the same rows
    /// or the same refusal, whether the encoding answered or the decode did.
    /// </summary>
    [Theory]
    [InlineData("dictionary", 3_000_000L)]
    [InlineData("runs", 3_000_000L)]
    [InlineData("sparse", 3_000_000L)]
    public async Task AFilteredReadOfAForgedCountAnswersAsTheReadWithoutIt(string shape, long forged)
    {
        byte[] bytes = Forged(await Written[shape], forged);
        VortexOpenOptions options = new VortexOpenOptions { MaxDecompressedBytes = 4 << 20 };
        long threes = -1;
        bool readWhole = await Refusals.ReadOrRefusedAsync<VortexFormatException>(async () => threes = await ThreesAsync(bytes, options));
        long filtered = -1;
        bool readFiltered = await Refusals.ReadOrRefusedAsync<VortexFormatException>(async () => filtered = await ReadAsync(bytes, options, filtered: true));
        Assert.Equal(readWhole, readFiltered);
        Assert.Equal(threes, filtered);
    }

    /// <summary>The files read as they were written, with the filter and without: the ceiling refuses nothing a writer made.</summary>
    [Theory]
    [InlineData("dictionary")]
    [InlineData("runs")]
    [InlineData("sparse")]
    public async Task TheFilesAsWrittenRead(string shape)
    {
        byte[] bytes = await Written[shape];
        VortexOpenOptions options = new VortexOpenOptions { MaxDecompressedBytes = 4 << 20 };
        Assert.Equal(Rows, await ReadAsync(bytes, options, filtered: false));
        long expected = 0;
        for (int i = 0; i < Rows; i++)
        {
            expected += shape switch
            {
                "dictionary" => 0,
                "runs" => (i / 5000) % 7 == 3 ? 1 : 0,
                _ => i % 4001 == 0 ? 1 : 0,
            };
        }

        Assert.Equal(expected, await ReadAsync(bytes, options, filtered: true));
    }

    /// <summary>The bytes of <paramref name="written"/>, every eight that hold <see cref="Rows"/> holding <paramref name="forged"/>.</summary>
    internal static byte[] Forged(byte[] written, long forged)
    {
        byte[] bytes = (byte[])written.Clone();
        Span<byte> want = stackalloc byte[8];
        BitConverter.TryWriteBytes(want, (long)Rows);
        int found = 0;
        for (int i = 0; i + 8 <= bytes.Length; i++)
        {
            if (bytes.AsSpan(i, 8).SequenceEqual(want))
            {
                BitConverter.TryWriteBytes(bytes.AsSpan(i, 8), forged);
                found++;
                i += 7;
            }
        }

        Assert.True(found > 0, "The row count was found nowhere in the file.");
        return bytes;
    }

    /// <summary>The rows a read of <paramref name="bytes"/> gives, all of them or those whose value is 3.</summary>
    internal static async Task<long> ReadAsync(byte[] bytes, VortexOpenOptions options, bool filtered)
    {
        await using VortexFile file = await VortexFile.OpenAsync(new MemorySegmentSource(bytes), options);
        ScanBuilder scan = file.ScanBuilder();
        if (filtered)
        {
            scan = scan.Where(Expr.Eq(Expr.Field("v"), Expr.Literal(FilterLiteral.From(3L))));
        }

        long rows = 0;
        await foreach (RecordBatch batch in scan.ExecuteAsync().WithCancellation(TestContext.Current.CancellationToken))
        {
            using (batch)
            {
                rows += batch.RowCount;
            }
        }

        return rows;
    }

    /// <summary>The rows whose value is 3, counted over a read of every row without a filter.</summary>
    private static async Task<long> ThreesAsync(byte[] bytes, VortexOpenOptions options)
    {
        await using VortexFile file = await VortexFile.OpenAsync(new MemorySegmentSource(bytes), options);
        long threes = 0;
        await foreach (RecordBatch batch in file.ScanBuilder().ExecuteAsync().WithCancellation(TestContext.Current.CancellationToken))
        {
            using (batch)
            {
                ReadOnlySpan<long> values = batch.Column(0).AsPrimitive<long>().Values;
                foreach (long value in values[..batch.RowCount])
                {
                    threes += value == 3 ? 1 : 0;
                }
            }
        }

        return threes;
    }

    /// <summary>
    /// A file of one column of 64-bit integers, <see cref="Rows"/> rows valued by <paramref name="value"/>, in one block
    /// without a zone map, or in blocks of <paramref name="blockRows"/> with theirs. A zone map holds as many zones as its
    /// rows make, so that a count forged over one zone is refused when the file opens, before the filter it is about.
    /// </summary>
    internal static async Task<byte[]> WriteAsync(Func<int, long> value, int? blockRows = null)
    {
        DTypeArena types = new DTypeArena();
        DType i64 = types.Primitive(PType.I64, Nullability.NonNullable);
        DType schema = types.Struct(["v"], [i64], Nullability.NonNullable);
        CanonicalArena arena = new CanonicalArena();
        VortexBuffer values = arena.Allocate(Rows * sizeof(long), sizeof(long), out Span<byte> destination);
        Span<long> longs = MemoryMarshal.Cast<byte, long>(destination);
        for (int i = 0; i < Rows; i++)
        {
            longs[i] = value(i);
        }

        int column = arena.AddPrimitive(i64, Rows, Validity.NonNullable, PType.I64, values);
        int root = arena.AddStruct(schema, Rows, Validity.NonNullable, [column]);
        using MemoryStream stream = new MemoryStream();
        VortexWriteOptions options = new VortexWriteOptions
        {
            RowBlockSize = blockRows ?? 1 << 20,
            DataBlockTargetBytes = 1L << 30,
            Zones = blockRows is not null,
        };
        await using (VortexFileWriter writer = VortexFileWriter.Create(new PipeSegmentSink(PipeWriter.Create(stream, new StreamPipeWriterOptions(leaveOpen: true))), schema, options))
        {
            using RecordBatch batch = new RecordBatch(arena, root, 0);
            await writer.WriteAsync(batch, TestContext.Current.CancellationToken);
            await writer.CompleteAsync(TestContext.Current.CancellationToken);
        }

        return stream.ToArray();
    }
}
