using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Parquet;
using Vorticity.Parquet.Metadata;
using Vorticity.Parquet.Reading;
using Xunit;

namespace Vorticity.Tests.Parquet;

/// <summary>
/// Byte arrays as the writer stages them: a page the dictionary codes, whose codes stand for its values, a page it gives up
/// on, whose values come back from its entries, and a page it never sees. Each reads back the values given, and its bounds,
/// its counts and its sizes are those the file's verifier finds in the values read.
/// </summary>
public sealed partial class ByteArrayStagingTests
{
    [VortexRecord]
    public partial record struct Text(string Few, string? Sparse, string Many, string Turning, string? Mixed, string Long, string Spread, byte[] Raw, string?[] Words);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<CompressionProfile, ParquetEncodingHint, DataPageVersion, int> Writes()
    {
        TheoryData<CompressionProfile, ParquetEncodingHint, DataPageVersion, int> writes = [];
        foreach (CompressionProfile profile in Enum.GetValues<CompressionProfile>())
        {
            writes.Add(profile, ParquetEncodingHint.Auto, DataPageVersion.V2, 1);
        }

        foreach (ParquetEncodingHint hint in (ParquetEncodingHint[])[ParquetEncodingHint.Plain, ParquetEncodingHint.Dictionary, ParquetEncodingHint.DeltaLengthByteArray, ParquetEncodingHint.DeltaByteArray])
        {
            writes.Add(CompressionProfile.Auto, hint, DataPageVersion.V1, 1);
        }

        writes.Add(CompressionProfile.Auto, ParquetEncodingHint.Auto, DataPageVersion.V1, 4);
        return writes;
    }

    [Theory]
    [MemberData(nameof(Writes))]
    public async Task EveryPageReadsBackUnderItsOwnBounds(CompressionProfile profile, ParquetEncodingHint hint, DataPageVersion version, int degree)
    {
        Random random = new(41);
        Text[] rows = Rows(random, 9_000);
        string[] columns = ["Few", "Sparse", "Many", "Turning", "Mixed", "Long", "Spread", "Raw"];
        ParquetWriteOptions options = new()
        {
            Profile = profile,
            Hints = hint == ParquetEncodingHint.Auto ? null : columns.ToDictionary(column => column, _ => hint),
            DataPageVersion = version,
            DegreeOfParallelism = degree,
            Compression = ParquetCompression.Snappy,
            BlockRows = 1_024,
            RowGroupRows = 4_096,
            PageBytes = 48 << 10,
            BloomFilters = new Dictionary<string, double> { ["Many"] = 0.01, ["Turning"] = 0.01 },
        };
        string path = Path.Combine(Path.GetTempPath(), $"vorticity-bytes-{Guid.NewGuid():N}.parquet");
        try
        {
            await using (ParquetFileWriter writer = VortexSession.Default.CreateParquetWriter<Text>(path, options))
            {
                int start = 0;
                for (int batch = 0; start < rows.Length; batch++)
                {
                    // Batches that end inside blocks, and row groups that end inside batches' blocks: the rows staged
                    // past the last whole block are carried into the next row group.
                    int take = Math.Min(random.Next(1, 700), rows.Length - start);
                    await writer.WriteAsync<Text>(rows.AsSpan(start, take), Ct);
                    start += take;
                    if (batch % 9 == 5)
                    {
                        await writer.FlushAsync(Ct);
                    }
                }

                await writer.CompleteAsync(Ct);
            }

            await using ParquetFile file = await ParquetFile.OpenAsync(path, Ct);
            List<string> read = [];
            await foreach (Text row in file.Scan<Text>().ToRecordsAsync(Ct))
            {
                read.Add(Render(row));
            }

            Assert.Equal(rows.Select(Render), read);
            Assert.Empty(await file.VerifyAsync(Ct));
            if (hint == ParquetEncodingHint.Auto && profile == CompressionProfile.Auto)
            {
                // The column whose values stop repeating holds chunks of codes, then of another encoding.
                const uint Coded = 1u << (int)ParquetEncoding.RleDictionary;
                const uint Delta = (1u << (int)ParquetEncoding.DeltaLengthByteArray) | (1u << (int)ParquetEncoding.DeltaByteArray);
                uint[] turning = [.. Enumerable.Range(0, file.Metadata.RowGroups.Count).Select(group => file.Footer.Chunk(group, 3).Encodings)];
                Assert.Contains(turning, encodings => (encodings & Coded) != 0 && (encodings & Delta) != 0);
            }
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    [VortexRecord]
    public partial record struct Texts(string? Value, string[] Listed);

    /// <summary>
    /// A column whose pages are staged PLAIN and one whose bytes are staged apart from their lengths: the same pages cut at the same
    /// rows, the same bounds and the same filter.
    /// </summary>
    [Theory]
    [InlineData(ParquetEncodingHint.DeltaLengthByteArray)]
    [InlineData(ParquetEncodingHint.DeltaByteArray)]
    public async Task PagesAreCutBoundedAndFilteredHoweverTheyAreStaged(ParquetEncodingHint hint)
    {
        Random random = new(43);
        Texts[] rows = new Texts[5_000];
        for (int i = 0; i < rows.Length; i++)
        {
            // Values past a page among them, on their own and in a row's list.
            int most = random.Next(400) == 0 ? 30_000 : 90;
            rows[i] = new Texts(random.Next(6) == 0 ? null : Spread(random, most), [.. Enumerable.Range(0, random.Next(4)).Select(_ => Spread(random, most))]);
        }

        string path = Path.Combine(Path.GetTempPath(), $"vorticity-bytes-{Guid.NewGuid():N}.parquet");
        try
        {
            string plain = await Describe(ParquetEncodingHint.Plain);
            Assert.Equal(plain, await Describe(hint));

            async Task<string> Describe(ParquetEncodingHint pinned)
            {
                ParquetWriteOptions options = new()
                {
                    Hints = new Dictionary<string, ParquetEncodingHint> { ["Value"] = pinned, ["Listed.list.element"] = pinned },
                    BloomFilters = new Dictionary<string, double> { ["Value"] = 0.01, ["Listed.list.element"] = 0.01 },
                    Compression = ParquetCompression.Uncompressed,
                    BlockRows = 1_024,
                    RowGroupRows = 2_048,
                    PageBytes = 16 << 10,
                };
                await using (ParquetFileWriter writer = VortexSession.Default.CreateParquetWriter<Texts>(path, options))
                {
                    await writer.WriteAsync<Texts>(rows, Ct);
                    await writer.CompleteAsync(Ct);
                }

                await using ParquetFile file = await ParquetFile.OpenAsync(path, Ct);
                Assert.Empty(await file.VerifyAsync(Ct));
                WrittenFile written = new(await System.IO.File.ReadAllBytesAsync(path, Ct));
                System.Text.StringBuilder described = new();
                for (int group = 0; group < file.Metadata.RowGroups.Count; group++)
                {
                    for (int column = 0; column < 2; column++)
                    {
                        ColumnChunkMetadata chunk = file.Footer.Chunk(group, column);
                        Assert.True(chunk.BloomFilterLength > 0);
                        PageLocation[] pages = written.Pages(group, column);
                        Assert.True(pages.Length > 2, "a block of the column takes pages of its own");
                        ColumnIndex index = ColumnIndex.Read(written.Bytes.AsMemory((int)chunk.ColumnIndexOffset, chunk.ColumnIndexLength), pages.Length);
                        described.Append(Convert.ToHexString(written.Bytes.AsSpan((int)chunk.BloomFilterOffset, chunk.BloomFilterLength)));
                        for (int page = 0; page < pages.Length; page++)
                        {
                            described.Append('\n').Append(written.Header(pages[page]).ValueCount).Append(' ')
                                .Append(Convert.ToHexString(index.Min(page))).Append(' ').Append(Convert.ToHexString(index.Max(page)));
                        }
                    }
                }

                return described.ToString();
            }
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    [VortexRecord]
    public partial record struct Tagged(string[] Tags);

    /// <summary>More distinct values in one page than the distinct table takes: it is abandoned among a batch's rows, those staged before it held as codes.</summary>
    [Fact]
    public async Task APageThatOutgrowsTheDistinctTableKeepsTheRowsBefore()
    {
        const int Lists = 6_000;
        const int Each = 200;
        Tagged[] rows = new Tagged[Lists];
        for (int i = 0; i < Lists; i++)
        {
            string[] tags = new string[Each];
            for (int k = 0; k < Each; k++)
            {
                tags[k] = $"{(i * Each) + k:x}";
            }

            rows[i] = new Tagged(tags);
        }

        string path = Path.Combine(Path.GetTempPath(), $"vorticity-bytes-{Guid.NewGuid():N}.parquet");
        try
        {
            ParquetWriteOptions options = new() { Compression = ParquetCompression.Uncompressed, DegreeOfParallelism = 1 };
            await using (ParquetFileWriter writer = VortexSession.Default.CreateParquetWriter<Tagged>(path, options))
            {
                for (int start = 0; start < Lists; start += 500)
                {
                    await writer.WriteAsync<Tagged>(rows.AsSpan(start, 500), Ct);
                }

                await writer.CompleteAsync(Ct);
            }

            await using ParquetFile file = await ParquetFile.OpenAsync(path, Ct);
            int row = 0;
            await foreach (Tagged read in file.Scan<Tagged>().ToRecordsAsync(Ct))
            {
                Assert.Equal(rows[row++].Tags, read.Tags);
            }

            Assert.Equal(Lists, row);
            Assert.True(file.Footer.Chunk(0, 0).DictionaryPageOffset < 0, "no page of the chunk is coded");
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    private static Text[] Rows(Random random, int count)
    {
        string[] few = ["", "a", "twelve bytes", "thirteen bytes", "héhé"];
        Text[] rows = new Text[count];
        for (int i = 0; i < count; i++)
        {
            // A dictionary that grows past each width of its codes, and one of values that repeat, then never do.
            string many = "name-" + random.Next(2 + (i / 4));
            string turning = i % 4_096 < 2_500 ? "word " + random.Next(70) : $"once {random.NextInt64():x} {i}";
            rows[i] = new Text(
                few[random.Next(few.Length)],
                i % 4_000 < 1_200 || random.Next(3) > 0 ? null : few[random.Next(few.Length)],
                many,
                turning,
                random.Next(5) switch { 0 => null, 1 => "", 2 => new string((char)('a' + random.Next(26)), random.Next(1, 90)), 3 => "abcdefgh" + random.Next(4), _ => $"mixed {i}" },
                $"https://example.org/a/path/that/many/share/{random.Next(100_000)}/{new string('x', random.Next(120))}",
                Spread(random, 140),
                RawOf(random),
                [.. Enumerable.Range(0, random.Next(5)).Select(_ => random.Next(6) == 0 ? null : "tag " + random.Next(300))]);
        }

        return rows;
    }

    /// <summary>Text of any length up to <paramref name="most"/>, held in its view or out of it, of one copy's size or past it.</summary>
    private static string Spread(Random random, int most)
    {
        char[] text = new char[random.Next(most)];
        foreach (ref char unit in text.AsSpan())
        {
            unit = (char)('a' + random.Next(26));
        }

        return new string(text);
    }

    private static byte[] RawOf(Random random)
    {
        byte[] bytes = new byte[random.Next(20)];
        random.NextBytes(bytes);
        return bytes;
    }

    private static string Render(Text row) =>
        $"{row.Few}|{row.Sparse ?? "null"}|{row.Many}|{row.Turning}|{row.Mixed ?? "null"}|{row.Long}|{row.Spread}|{Convert.ToHexString(row.Raw)}|{string.Join(',', row.Words.Select(word => word ?? "null"))}";
}
