// The zstd level a write asks for: the range the options accept, the bytes it changes and the ones
// it leaves alone, and the shared compressors that serve every level.
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using ManagedCompressions.Zstd;
using Vorticity.Codecs;
using Vorticity.Tests.Scan;
using Vorticity.Writing;

using Xunit;

namespace Vorticity.Tests.Writing;

public sealed partial class ZstdLevelTests
{
    private const int Rows = 3 * 8_192;

    private static readonly Guid Pinned = new Guid("5a5a5a5a-5a5a-4a5a-8a5a-5a5a5a5a5a5a");

    private static readonly string[] Words =
    [
        "GET", "POST", "/index.html", "/api/v1/items", "?page=", "&sort=desc", "Mozilla/5.0", "Chrome/131.0",
        "200", "404", "gzip", "keep-alive", "text/html", "application/json", "utf-8", "max-age=3600",
    ];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void TheLevelIsOneZstdHas()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new VortexWriteOptions { ZstdLevel = ZstdCompressor.MaxLevel + 1 });
        Assert.Throws<ArgumentOutOfRangeException>(() => new VortexWriteOptions { ZstdLevel = ZstdCompressor.MinLevel - 1 });
        Assert.Equal(0, new VortexWriteOptions().ZstdLevel);
        Assert.Equal(-5, new VortexWriteOptions { ZstdLevel = -5 }.ZstdLevel);
        Assert.Equal(ZstdCompressor.MaxLevel, new VortexWriteOptions { ZstdLevel = ZstdCompressor.MaxLevel }.ZstdLevel);
    }

    [Fact]
    public async Task AColumnZstdTakesIsWrittenAtTheLevelAsked()
    {
        Line[] rows = Lines();
        string fast = await WriteAsync(rows, level: 1, degree: 1);
        string strong = await WriteAsync(rows, level: 19, degree: 1);
        string standard = await WriteAsync(rows, level: 0, degree: 1);
        try
        {
            long fastBytes = new FileInfo(fast).Length;
            long strongBytes = new FileInfo(strong).Length;
            long standardBytes = new FileInfo(standard).Length;
            Assert.True(strongBytes < standardBytes && standardBytes < fastBytes, $"level 19 {strongBytes} B, 3 {standardBytes} B, 1 {fastBytes} B");

            foreach (string path in new[] { fast, strong, standard })
            {
                await using VortexFile file = await VortexFile.OpenAsync(path, Ct);
                Assert.Equal(rows.Select(r => r.Text), await file.Scan<Line>().Select(r => r.Text).ToListAsync(Ct));
            }
        }
        finally
        {
            System.IO.File.Delete(fast);
            System.IO.File.Delete(strong);
            System.IO.File.Delete(standard);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(19)]
    public async Task AFileIsTheSameBytesOnAnyNumberOfThreadsAtAnyLevel(int level)
    {
        Line[] rows = Lines();
        string one = await WriteAsync(rows, level, degree: 1);
        string many = await WriteAsync(rows, level, degree: 8);
        try
        {
            Assert.Equal(await System.IO.File.ReadAllBytesAsync(one, Ct), await System.IO.File.ReadAllBytesAsync(many, Ct));
        }
        finally
        {
            System.IO.File.Delete(one);
            System.IO.File.Delete(many);
        }
    }

    /// <summary>A level whose tables find no memory gives way to a lower one: the frame is larger, and holds the same bytes.</summary>
    [Theory]
    [InlineData(19, 3, new[] { 19, 19, 3 })]
    [InlineData(19, 1, new[] { 19, 19, 3, 3, 1 })]
    [InlineData(3, 1, new[] { 3, 3, 1 })]
    public void AFrameWithoutMemoryForItsLevelIsCompressedAtALowerOne(int level, int most, int[] tried)
    {
        byte[] content = System.Text.Encoding.UTF8.GetBytes(string.Join('\n', Lines().Take(2_000).Select(static line => line.Text)));
        byte[] frame = new byte[ZstdFrameEncoder.GetMaxCompressedLength(content.Length)];
        List<int> levels = [];
        ZstdFrameEncoder encoder = new ZstdFrameEncoder(level)
        {
            Allocates = at =>
            {
                levels.Add(at);
                if (at > most)
                {
                    throw new OutOfMemoryException();
                }
            },
        };
        Assert.Equal(System.Buffers.OperationStatus.Done, encoder.Compress(content, frame, out int consumed, out int written));
        Assert.Equal(content.Length, consumed);
        Assert.Equal(tried, levels);
        Assert.True(encoder.IsLowered);
        byte[] back = new byte[content.Length];
        Assert.True(System.IO.Compression.ZstandardDecoder.TryDecompress(frame.AsSpan(0, written), back, out int read));
        Assert.Equal(content.Length, read);
        Assert.Equal(content, back);

        // The next frame goes to the lower level at once.
        levels.Clear();
        Assert.Equal(System.Buffers.OperationStatus.Done, encoder.Compress(content, frame, out _, out _));
        Assert.Equal([tried[^1]], levels);

        // And the next file is not given this compressor.
        ZstdEncoders.Return(encoder);
        ZstdFrameEncoder next = ZstdEncoders.Rent(level);
        Assert.NotSame(encoder, next);
        ZstdEncoders.Return(next);
    }

    /// <summary>No level finds memory: the failure is told.</summary>
    [Fact]
    public void AFrameNoLevelHasMemoryForFails()
    {
        ZstdFrameEncoder encoder = new ZstdFrameEncoder(19) { Allocates = static _ => throw new OutOfMemoryException() };
        Assert.Throws<OutOfMemoryException>(() => encoder.Compress(new byte[100], new byte[1_000], out _, out _));
    }

    [Fact]
    public void TheSharedCompressorsServeTheLevelAsked()
    {
        ZstdFrameEncoder fast = ZstdEncoders.Rent(1);
        ZstdFrameEncoder standard = ZstdEncoders.Rent(0);
        Assert.Equal(1, fast.Level);
        Assert.Equal(ZstdFrameEncoder.DefaultLevel, standard.Level);
        ZstdEncoders.Return(fast);
        ZstdEncoders.Return(standard);

        // Whichever compressors the other tests give back meanwhile, a rental is of its level.
        ZstdFrameEncoder again = ZstdEncoders.Rent(1);
        Assert.Equal(1, again.Level);
        ZstdEncoders.Return(again);
        ZstdFrameEncoder strong = ZstdEncoders.Rent(19);
        Assert.Equal(19, strong.Level);
        ZstdEncoders.Return(strong);
    }

    /// <summary>Log lines of a few hundred distinct words: text zstd shrinks, and shrinks more at a higher level.</summary>
    private static Line[] Lines()
    {
        Random random = new Random(42);
        Line[] rows = new Line[Rows];
        for (int row = 0; row < Rows; row++)
        {
            int words = 6 + random.Next(6);
            rows[row] = new Line(string.Join(' ', Enumerable.Range(0, words).Select(_ => Words[random.Next(Words.Length)] + random.Next(40))));
        }

        return rows;
    }

    private static async Task<string> WriteAsync(Line[] rows, int level, int degree)
    {
        Decoders.EnsureRegistered();
        string path = Path.Combine(Path.GetTempPath(), $"vorticity-zstd-level-{Guid.NewGuid():N}.vortex");
        VortexWriteOptions options = new VortexWriteOptions
        {
            ZstdLevel = level,
            DegreeOfParallelism = degree,
            Identity = Pinned,
            Hints = ImmutableDictionary<string, EncodingHint>.Empty.Add(nameof(Line.Text), EncodingHint.Zstd),
        };
        await using VortexFileWriter writer = VortexSession.Default.CreateWriter<Line>(path, options);
        await writer.WriteAsync<Line>(rows, Ct);
        await writer.CompleteAsync(Ct);
        return path;
    }

    [VortexRecord]
    public partial record struct Line(string Text);
}
