// The footers kept parsed for a file opened again: known by their bytes alone, let go of when nothing opens them, and never a
// file's keys.
using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Buffers;
using Vorticity.Parquet;
using Vorticity.Parquet.Metadata;
using Vorticity.Parquet.Schema;
using Xunit;

namespace Vorticity.Tests.Parquet;

/// <summary>What <see cref="KeptFooters"/> keeps, and what an open that takes a kept footer answers.</summary>
public sealed partial class KeptFootersTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"vx-kept-{Guid.NewGuid():N}.parquet");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => System.IO.File.Delete(_path);

    /// <summary>A file written anew at the same path, as long and of as many rows, is read as what it became.</summary>
    [Fact]
    public async Task AFileWrittenAnewIsReadAsWhatItBecame()
    {
        for (int first = 1; first <= 3; first++)
        {
            await WriteAsync(first * 1_000_000);
            for (int open = 0; open < 4; open++)
            {
                await using ParquetFile file = await ParquetFile.OpenAsync(_path, Ct);
                Assert.Equal(4, file.RowGroupCount);
                Assert.Equal(1, await file.Scan<Row>().Where(row => row.Id == (first * 1_000_000) + 77).CountAsync(Ct));
                Assert.Equal(0, await file.Scan<Row>().Where(row => row.Id == ((first - 1) * 1_000_000) + 77).CountAsync(Ct));
                Assert.Equal((5 * ((first * 1_000_000) + 77)) + 10_000, await file.Scan<Row>().Where(row => row.Name == "n77").SumAsync(row => row.Id, Ct));
            }
        }
    }

    /// <summary>Files open at once on one kept footer answer alike, and one closed leaves the others theirs.</summary>
    [Fact]
    public async Task FilesOpenOnOneFooterDoNotNeedEachOther()
    {
        await WriteAsync(5_000_000);
        await using ParquetFile last = await OpenThriceAsync();
        for (int open = 0; open < 3; open++)
        {
            await using ParquetFile other = await ParquetFile.OpenAsync(_path, Ct);
            Assert.Equal(1, await other.Scan<Row>().Where(row => row.Id == 5_000_005).CountAsync(Ct));
        }

        Assert.Equal(1, await last.Scan<Row>().Where(row => row.Id == 5_000_005).CountAsync(Ct));
        Assert.Equal("Id", last.Metadata.Columns[0].Path);
    }

    /// <summary>A footer is kept from the second time it is met, and goes once the registry asked twice with no open between.</summary>
    [Fact]
    public async Task AFooterIsKeptFromItsSecondOpenAndGoesUnused()
    {
        await WriteAsync(1);
        byte[] bytes = FooterOf(await System.IO.File.ReadAllBytesAsync(_path, Ct));
        KeptFooters kept = new KeptFooters();
        Assert.Null(kept.Find(bytes, out _, out bool again));
        Assert.False(again);
        Assert.Null(kept.Find(bytes, out ulong hash, out again));
        Assert.True(again);

        ParquetFooter footer = ParquetFooter.Read(bytes.AsSpan().ToArray());
        kept.Keep(hash, footer, ParquetSchema.Compile(footer.Schema, footer.ColumnOrders, footer.Value));
        Assert.Same(footer, kept.Find(bytes, out _, out _)?.Footer);
        Assert.Equal(footer.HeldBytes, kept.HeldBytes);

        // Another footer under the same place is another file's.
        bytes[^1] ^= 1;
        Assert.Null(kept.Find(bytes, out _, out _));
        bytes[^1] ^= 1;

        kept.LetGoUnused(collection: false);
        Assert.NotNull(kept.Find(bytes, out _, out _));
        kept.LetGoUnused(collection: false);
        Assert.Equal(1, kept.Count);
        kept.LetGoUnused(collection: false);
        Assert.Equal((0, 0L), (kept.Count, kept.HeldBytes));
    }

    /// <summary>The footers kept stay within their bound, the one opened the longest ago leaving first; the work's need takes them all.</summary>
    [Fact]
    public async Task TheFootersKeptStayWithinTheirBound()
    {
        await WriteAsync(1);
        ParquetFooter footer = ParquetFooter.Read(FooterOf(await System.IO.File.ReadAllBytesAsync(_path, Ct)));
        ParquetSchema schema = ParquetSchema.Compile(footer.Schema, footer.ColumnOrders, footer.Value);
        KeptFooters kept = new KeptFooters(5 * footer.HeldBytes);
        for (ulong hash = 1; hash <= 8; hash++)
        {
            kept.Keep(hash, footer, schema);
        }

        Assert.Equal((5, 5 * footer.HeldBytes), (kept.Count, kept.HeldBytes));
        kept.GiveBack(KeptKind.Segments, long.MaxValue);
        Assert.Equal(5, kept.Count);
        kept.GiveBack(KeptKind.Blocks, 1);
        Assert.Equal((0, 0L), (kept.Count, kept.HeldBytes));

        // A footer past a quarter of the bound is not kept.
        KeptFooters small = new KeptFooters((4 * footer.HeldBytes) - 1);
        small.Keep(1, footer, schema);
        Assert.Equal(0, small.Count);
    }

    /// <summary>A file whose footer is signed or encrypted asks for its keys at each open, however often it was opened with them.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnEncryptedFileAsksForItsKeysAtEachOpen(bool plaintextFooter)
    {
        byte[] key = Encoding.UTF8.GetBytes("0123456789abcdef");
        await WriteAsync(9, new ParquetEncryption { FooterKey = key, WritePlaintextFooter = plaintextFooter });
        ParquetOpenOptions options = new ParquetOpenOptions { Decryption = new ParquetDecryption { FooterKey = key } };
        for (int open = 0; open < 4; open++)
        {
            await using ParquetFile file = await VortexSession.Default.OpenParquetAsync(_path, options, Ct);
            Assert.Equal(1, await file.Scan<Row>().Where(row => row.Id == 9).CountAsync(Ct));
        }

        await Assert.ThrowsAsync<ParquetUnsupportedException>(async () =>
        {
            await using ParquetFile file = await ParquetFile.OpenAsync(_path, Ct);
            await file.Scan<Row>().Where(row => row.Id == 9).CountAsync(Ct);
        });
    }

    private async Task<ParquetFile> OpenThriceAsync()
    {
        for (int open = 0; open < 2; open++)
        {
            await using ParquetFile file = await ParquetFile.OpenAsync(_path, Ct);
        }

        return await ParquetFile.OpenAsync(_path, Ct);
    }

    /// <summary>The footer of a file held whole: before its length and its magic.</summary>
    private static byte[] FooterOf(byte[] file) => file[^(8 + BitConverter.ToInt32(file, file.Length - 8))..^8];

    private async Task WriteAsync(int first, ParquetEncryption? encryption = null)
    {
        Row[] rows = new Row[4_096];
        for (int i = 0; i < rows.Length; i++)
        {
            rows[i] = new Row(first + i, "n" + (i % 1_000));
        }

        // Written whole each time: a file open on this path keeps the bytes it mapped.
        System.IO.File.Delete(_path);
        ParquetWriteOptions options = new ParquetWriteOptions { BlockRows = 1_024, RowGroupRows = 1_024, Encryption = encryption };
        await using ParquetFileWriter writer = VortexSession.Default.CreateParquetWriter<Row>(_path, options);
        await writer.WriteAsync<Row>(rows, Ct);
        await writer.CompleteAsync(Ct);
    }

    [VortexRecord]
    public partial record struct Row(long Id, string Name);
}
