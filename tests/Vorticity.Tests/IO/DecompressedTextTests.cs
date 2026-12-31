// The texts zstd compressed, kept decompressed for the questions that read them again: the same answers with and without,
// from the second time on, within the cache's budget, for as long as the file is open and no longer than a batch needs.
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.IO;
using Xunit;

namespace Vorticity.Tests.IO;

public sealed partial class DecompressedTextTests : IAsyncLifetime
{
    private const int Rows = 60_000;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _path = Path.Combine(Path.GetTempPath(), $"vorticity-texts-{Guid.NewGuid():N}.vortex");
    private readonly List<Line> _lines = [.. Enumerable.Range(0, Rows).Select(Made)];

    [VortexRecord]
    public readonly partial record struct Line(string Plain, string? Accented, byte[]? Raw, long Number);

    // Texts of one length in two columns, nulls, texts past ASCII in a part of the chunks alone, and bytes that are no text.
    private static Line Made(int row) => new Line(
        string.Create(CultureInfo.InvariantCulture, $"GET /api/v{row % 7}/orders/{(uint)(row * 2_654_435_761L):x8}/lines"),
        row % 11 == 3 ? null : string.Create(CultureInfo.InvariantCulture, $"{(row > Rows / 2 ? "é" : "e_")}t {row % 5} {(uint)(row * 40_503L):x8} fin"),
        row % 13 == 5 ? null : [0xFF, (byte)row, (byte)(row >> 8), 0x80, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, (byte)(row % 3)],
        row);

    public async ValueTask InitializeAsync()
    {
        ImmutableDictionary<string, EncodingHint> hints = ImmutableDictionary<string, EncodingHint>.Empty
            .Add(nameof(Line.Plain), EncodingHint.Zstd).Add(nameof(Line.Accented), EncodingHint.Zstd).Add(nameof(Line.Raw), EncodingHint.Zstd);
        await using VortexFileWriter writer = VortexSession.Default.CreateWriter<Line>(_path, new VortexWriteOptions { Hints = hints });
        await writer.WriteRecordsAsync<Line>(_lines.ToArray(), Ct);
        await writer.CompleteAsync(Ct);
    }

    public ValueTask DisposeAsync()
    {
        System.IO.File.Delete(_path);
        return ValueTask.CompletedTask;
    }

    private static VortexSession Session(SegmentCache cache, bool isMapped, int degree, bool keeps = true) => VortexSession.Create(options =>
    {
        options.SegmentCache = cache;
        options.KeepDecompressedText = keeps;
        options.MapFiles = isMapped;
        options.MaxDegreeOfParallelism = degree;
    });

    [Theory]
    [InlineData(true, 1)]
    [InlineData(true, 4)]
    [InlineData(false, 1)]
    [InlineData(false, 4)]
    public async Task WhatIsReadAgainIsDecompressedNoMore(bool isMapped, int degree)
    {
        SegmentCache cache = new SegmentCache(256L << 20);
        await using VortexSession session = Session(cache, isMapped, degree);
        await using VortexFile file = await session.OpenAsync(_path, cancellationToken: Ct);
        long first = 0;
        for (int turn = 0; turn < 4; turn++)
        {
            Assert.Equal(_lines.Count(static line => line.Plain.Contains("/v3/", StringComparison.Ordinal) && line.Plain.Contains("7a", StringComparison.Ordinal)),
                await file.Scan<Line>().Where(l => l.Plain.Contains("/v3/") && l.Plain.Contains("7a")).CountAsync(Ct));
            await SameAsync(file);
            first = turn == 0 ? cache.TextsServed : first;
        }

        // Twice in the first turn, by two questions: the second kept what the third read.
        Assert.True(cache.TextsServed > first, "Nothing was read again.");
        Assert.True(cache.HeldBytes > _lines.Sum(static line => (long)line.Plain.Length), $"{cache.HeldBytes} bytes held.");
    }

    [Fact]
    public async Task NothingIsKeptUnlessAsked()
    {
        SegmentCache cache = new SegmentCache(256L << 20);
        await using VortexSession session = Session(cache, isMapped: true, degree: 1, keeps: false);
        await using VortexFile file = await session.OpenAsync(_path, cancellationToken: Ct);
        for (int turn = 0; turn < 3; turn++)
        {
            await SameAsync(file);
        }

        // The cache of a process that maps no file holds the segments all the same.
        Assert.Equal((0, 0), (cache.TextsKept, cache.TextsServed));
    }

    [Fact]
    public async Task ATextReadOnceIsNotKept()
    {
        SegmentCache cache = new SegmentCache(256L << 20);
        await using VortexSession session = Session(cache, isMapped: true, degree: 1);
        await using VortexFile file = await session.OpenAsync(_path, cancellationToken: Ct);
        await SameAsync(file);
        Assert.Equal(0, cache.TextsKept);
    }

    /// <summary>A cache that holds a part of the texts alone lets the oldest go, and what a question is reading stays as it is.</summary>
    [Fact]
    public async Task ACacheTooSmallForThemAllAnswersTheSame()
    {
        SegmentCache cache = new SegmentCache(1L << 20);
        await using VortexSession session = Session(cache, isMapped: true, degree: 4);
        await using VortexFile file = await session.OpenAsync(_path, cancellationToken: Ct);
        for (int turn = 0; turn < 4; turn++)
        {
            await SameAsync(file);
            Assert.InRange(cache.HeldBytes, 0, cache.CapacityBytes);
        }
    }

    [Fact]
    public async Task ABatchKeepsItsTextWhenTheCacheLetsItGo()
    {
        SegmentCache cache = new SegmentCache(256L << 20);
        await using VortexSession session = Session(cache, isMapped: true, degree: 1);
        await using VortexFile file = await session.OpenAsync(_path, cancellationToken: Ct);
        await SameAsync(file);
        await SameAsync(file);
        int row = 0;
        await foreach (Line line in file.Scan<Line>().ToRecordsAsync(Ct))
        {
            if (row % 1_000 == 0)
            {
                cache.Clear();
            }

            Same(_lines[row++], line);
        }

        Assert.Equal(Rows, row);
    }

    [Fact]
    public async Task AFileThatClosesTakesItsTextsWithIt()
    {
        SegmentCache cache = new SegmentCache(256L << 20);
        await using VortexSession session = Session(cache, isMapped: true, degree: 1);
        await using (VortexFile file = await session.OpenAsync(_path, cancellationToken: Ct))
        {
            await SameAsync(file);
            await SameAsync(file);
            Assert.True(cache.HeldBytes > 0);
        }

        Assert.Equal(0, cache.HeldBytes);
    }

    private async Task SameAsync(VortexFile file)
    {
        int row = 0;
        await foreach (Line line in file.Scan<Line>().ToRecordsAsync(Ct))
        {
            Same(_lines[row++], line);
        }

        Assert.Equal(Rows, row);
    }

    private static void Same(Line expected, Line read)
    {
        Assert.Equal((expected.Plain, expected.Accented, expected.Number), (read.Plain, read.Accented, read.Number));
        Assert.Equal(expected.Raw, read.Raw);
    }
}
