using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Parquet;
using Vorticity.Parquet.Encodings;
using Vorticity.Parquet.Metadata;
using Xunit;

namespace Vorticity.Tests.Parquet;

/// <summary>
/// Which values of a text column the reader checks as UTF-8 (docs/design/17-parquet.md, 5.5): the delta encodings', refused
/// when they are not; a plain page's and a dictionary's are delivered as the file holds them.
/// </summary>
public sealed class TextValidationTests : IDisposable
{
    /// <summary>Three texts, the second not UTF-8: a lone continuation byte and one no sequence starts with.</summary>
    private static readonly byte[][] Values = ["first"u8.ToArray(), [0x61, 0xBF, 0xFF], "third"u8.ToArray()];

    private readonly string _path = Path.Combine(Path.GetTempPath(), $"vx-text-{Guid.NewGuid():N}.parquet");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => System.IO.File.Delete(_path);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APlainPageAndADictionaryAreDeliveredAsTheFileHoldsThem(bool dictionary)
    {
        // The codes 0, 1 and 2, of two bits, bit-packed in one group of eight behind their width.
        await WriteAsync(column => dictionary
            ? column.Dictionary(Values.Length, HandBuiltFile.Binaries(Values)).Declared(Values.Length, [2, 3, 0b10_01_00, 0], ParquetEncoding.RleDictionary)
            : column.Declared(Values.Length, HandBuiltFile.Binaries(Values), ParquetEncoding.Plain));

        Assert.Equal(Values, await ReadAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADeltaEncodingsValuesAreRefusedWhenTheyAreNotText(bool prefixed)
    {
        int[] lengths = [.. Values.Select(static value => value.Length)];
        byte[] data = [.. Values.SelectMany(static value => value)];
        int[] prefixes = new int[lengths.Length];
        byte[] page = new byte[1_024];
        int size = prefixed
            ? DeltaByteArrays.EncodePrefixes(data, lengths, prefixes, lengths, page)
            : DeltaByteArrays.EncodeLengths(lengths, data, page);
        await WriteAsync(column => column.Declared(
            Values.Length, page[..size], prefixed ? ParquetEncoding.DeltaByteArray : ParquetEncoding.DeltaLengthByteArray));

        ParquetFormatException refused = await Assert.ThrowsAsync<ParquetFormatException>(ReadAsync);
        Assert.Contains("A value of the text column 'text' is not UTF-8.", refused.Message, StringComparison.Ordinal);
    }

    private async Task WriteAsync(Func<HandBuiltFile.Column, HandBuiltFile.Column> pages)
    {
        HandBuiltFile file = new HandBuiltFile(1);
        file.Leaf("text", FieldRepetition.Required, PhysicalType.ByteArray, ConvertedType.Utf8);
        file.Rows = Values.Length;
        pages(file.Chunk(PhysicalType.ByteArray, "text"));
        await System.IO.File.WriteAllBytesAsync(_path, file.ToBytes(), Ct);
    }

    private async Task<List<byte[]>> ReadAsync()
    {
        List<byte[]> read = [];
        await using ParquetFile file = await ParquetFile.OpenAsync(_path, Ct);
        await foreach (RecordBatch batch in file.Scan().ToBatchesAsync(Ct))
        {
            using (batch)
            {
                Column<string> texts = batch.View.Column<string>(0);
                for (int row = 0; row < batch.RowCount; row++)
                {
                    read.Add(texts[row].ToArray());
                }
            }
        }

        return read;
    }
}
