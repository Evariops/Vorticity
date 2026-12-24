using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Layouts;
using Vorticity.Scanning;
using Vorticity.Tests.Scan;
using Xunit;

namespace Vorticity.Tests.Layouts;

// Columns of lists and of structs, whose rows are taken by selections, by windows and out of whole chunks.
public sealed partial class WindowedChunkTests
{
    /// <summary>Rows taken from chunks of lists and of structs, far apart, close together and everywhere, are the rows written.</summary>
    [Fact]
    public async Task RowsTakenFromChunksOfListsAndStructsAreTheirRows()
    {
        string path = await WriteNestedAsync();
        try
        {
            await using VortexFile file = await VortexFile.OpenAsync(path, TestContext.Current.CancellationToken);
            Random random = new Random(3);
            long[][] takes =
            [
                [0, 1, 1_023, 1_024, 65_535, 65_536, Rows - 1],
                [.. Enumerable.Range(100_000, 3_000).Select(static row => (long)row)],
                [.. Enumerable.Range(0, Rows).Where(_ => random.Next(700) == 0).Select(static row => (long)row)],
                [.. Enumerable.Range(0, Rows).Where(_ => random.Next(3) == 0).Select(static row => (long)row)],
            ];
            foreach (long[] wanted in takes)
            {
                int at = 0;
                await foreach (RecordBatch batch in file.ScanBuilder().Take(wanted).ExecuteAsync().WithCancellation(TestContext.Current.CancellationToken))
                {
                    using (batch)
                    {
                        Nested[] rows = new Nested[batch.RowCount];
                        Nested.ReadRows(batch.As<Nested>(), rows);
                        for (int i = 0; i < rows.Length; i++)
                        {
                            AssertNested(NestedRow((int)wanted[at++]), rows[i]);
                        }
                    }
                }

                Assert.Equal(wanted.Length, at);
            }
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    private static void AssertNested(Nested expected, Nested actual)
    {
        Assert.Equal(expected.Id, actual.Id);
        Assert.Equal(expected.Numbers, actual.Numbers);
        Assert.Equal(expected.Words, actual.Words);
        Assert.Equal(expected.At, actual.At);
        Assert.Equal(expected.Stops, actual.Stops);
    }

    private static Nested NestedRow(int row)
    {
        uint mixed = (uint)row * 2_654_435_761u;
        int[] numbers = new int[mixed >> 29];
        for (int i = 0; i < numbers.Length; i++)
        {
            numbers[i] = (int)((mixed >> 12) & 0xFFFF) + i;
        }

        string[] words = new string[(mixed >> 20) & 3];
        for (int i = 0; i < words.Length; i++)
        {
            words[i] = i == 1 ? Labels[row % Labels.Length] : $"a longer word, number {row + i}";
        }

        Stamped at = StampedRow(row);
        return new Nested(row, numbers, words, at, row % 5 == 0 ? [at, StampedRow(row + 1)] : []);
    }

    private static Stamped StampedRow(int row) => new Stamped(
        new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMilliseconds((row * 37L) + (row % 11)),
        ((row * 7_919L) % 1_000_003) / 100m,
        Labels[row % Labels.Length] + (row % 1_000));

    private static async Task<string> WriteNestedAsync()
    {
        string directory = Path.Combine(AppContext.BaseDirectory, "windows");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, $"nested-{Environment.ProcessId}-{Guid.NewGuid():N}.vortex");
        await using VortexFileWriter writer = VortexSession.Default.CreateWriter<Nested>(path, new VortexWriteOptions { DataBlockTargetBytes = 64 << 20 });
        Nested[] block = new Nested[writer.BlockRows];
        for (int start = 0; start < Rows; start += writer.BlockRows)
        {
            int count = Math.Min(writer.BlockRows, Rows - start);
            for (int i = 0; i < count; i++)
            {
                block[i] = NestedRow(start + i);
            }

            await writer.WriteAsync<Nested>(block.AsSpan(0, count), CancellationToken.None);
        }

        await writer.CompleteAsync(CancellationToken.None);
        return path;
    }

    /// <summary>A row of lists, of a struct of a date, a decimal and a text, and of a list of such structs.</summary>
    [VortexRecord]
    internal partial record struct Nested(long Id, int[] Numbers, string[] Words, Stamped At, Stamped[] Stops);

    /// <summary>A date, a decimal and a text.</summary>
    [VortexRecord]
    internal partial record struct Stamped(DateTime When, [property: VortexColumn(Precision = 18, Scale = 2)] decimal Price, string Place);
}
