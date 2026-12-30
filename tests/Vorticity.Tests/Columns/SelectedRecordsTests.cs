// The rows a batch selects read as records: those alone, in the batch's order, whatever its other rows hold.
//
// THE ORACLE IS THE RECORDS WRITTEN, picked by LINQ. What the read allocates is counted on its thread: the texts of the rows
// picked, and nothing of the thousands of rows beside them.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Buffers;
using Xunit;

namespace Vorticity.Tests.Columns;

public sealed partial class SelectedRecordsTests
{
    private const int Rows = 8_192;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>No row selected, one, a few, most and all, of columns of every kind: the records of those rows, in order, however many are read at a time.</summary>
    [Fact]
    public async Task TheRowsABatchSelectsAreReadInItsOrder()
    {
        Item[] items = Items();
        await ReadAsync(items, batch =>
        {
            Item[] rows = [];
            RecordBinding binding = RecordBinding.For<Item>(batch.Schema, null);
            foreach (int step in (int[])[int.MaxValue, 5_000, 700, 3, 1])
            {
                int[] picked = [.. Enumerable.Range(0, batch.RowCount).Where(row => row % step == Math.Min(1, step - 1))];
                Select(batch, picked);
                foreach (int window in (int[])[batch.RowCount, SelectedRecords.Window, 77])
                {
                    List<Item> read = [];
                    (int root, int count) = SelectedRecords.Gather(batch);
                    for (int start = 0; start < count; start += window)
                    {
                        int taken = Math.Min(window, count - start);
                        SelectedRecords.Fill(batch, root, start, taken, binding, ref rows, projected: true, scratch: null);
                        read.AddRange(rows.AsSpan(0, taken));
                    }

                    Assert.Equal(picked.Select(row => Text(items[(int)batch.StartRow + row])), read.Select(static item => Text(item)));
                }
            }
        });
    }

    /// <summary>Four rows of eight thousand make four rows' texts: a few kilobytes, where the whole batch's take a megabyte.</summary>
    [Fact]
    public async Task TheRowsNotSelectedMakeNoRecord() =>
        await ReadAsync(Items(), static batch =>
        {
            Item[] rows = [];
            RecordBinding binding = RecordBinding.For<Item>(batch.Schema, null);
            Select(batch, [1, 2_000, 4_000, 8_000]);
            SelectedRecords.Fill(batch, SelectedRecords.Gather(batch).Root, 0, 4, binding, ref rows, projected: true, scratch: null);
            long start = GC.GetAllocatedBytesForCurrentThread();
            (int root, int count) = SelectedRecords.Gather(batch);
            SelectedRecords.Fill(batch, root, 0, count, binding, ref rows, projected: true, scratch: null);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
            Assert.Equal(4, count);
            Assert.True(allocated < 8_192, $"{allocated} bytes for four rows");
        });

    private static void Select(RecordBatch batch, int[] picked)
    {
        VortexBuffer words = batch.Arena.Allocate((batch.RowCount + 63) / 64 * sizeof(ulong), 64, out Span<byte> bytes);
        Span<ulong> bits = MemoryMarshal.Cast<byte, ulong>(bytes);
        foreach (int row in picked)
        {
            bits[row >> 6] |= 1UL << (row & 63);
        }

        batch.Select(words, picked.Length);
    }

    private static async Task ReadAsync(Item[] items, Action<RecordBatch> read)
    {
        string path = Path.GetTempFileName();
        try
        {
            await using (VortexFileWriter writer = VortexSession.Default.CreateWriter<Item>(path))
            {
                await writer.WriteAsync<Item>(items, Ct);
                await writer.CompleteAsync(Ct);
            }

            await using VortexFile file = await VortexSession.Default.OpenAsync(path, cancellationToken: Ct);
            int batches = 0;
            await foreach (RecordBatch batch in file.Scan<Item>().ToBatchesAsync(Ct))
            {
                using (batch)
                {
                    if (batch.RowCount >= Rows)
                    {
                        read(batch);
                        batches++;
                    }
                }
            }

            Assert.True(batches > 0, "no batch of a whole block");
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    private static Item[] Items()
    {
        Random random = new Random(13);
        return [.. Enumerable.Range(0, 2 * Rows).Select(i => new Item(
            i,
            random.Next(4) == 0 ? null : $"the name of item number {random.Next(100_000)}",
            $"kind-{random.Next(5)}",
            [.. Enumerable.Range(0, random.Next(4)).Select(_ => random.Next(100))],
            random.Next(3) == 0 ? null : random.Next(1_000) / 4.0))];
    }

    private static string Text(Item item) => $"{item.Id} {item.Name ?? "-"} {item.Kind} [{string.Join(",", item.Counts)}] {item.Score}";

    [VortexRecord]
    public partial record struct Item(long Id, string? Name, string Kind, int[] Counts, double? Score);
}
