// A builder of a list's paths prepares a flight's batch on the line's owner while a lane folds the flight before. A tree the
// writer's account refuses gives the region up there, on the lane: what the preparation still holds stays its own, and is
// given back by whoever holds it once it is done with it.
using System;
using System.IO;
using System.IO.Pipelines;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Types;
using Vorticity.Writing;
using Xunit;

namespace Vorticity.Tests.Writing;

public sealed partial class PathCountsBuilderTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// Two batches made ready, the second as the next flight's would be while the first folds: the first's fold is refused
    /// its tree and gives the region up, and the second keeps its blocks and their values, which the pool would otherwise
    /// lend again (and, in these tests, poison). Folding it after gives it back; nothing more is prepared, and the region is
    /// written as nothing.
    /// </summary>
    [Fact]
    public async Task ATreeRefusedLeavesABatchStillHeldToItsHolder()
    {
        Row[] rows = new Row[2_000];
        for (int i = 0; i < rows.Length; i++)
        {
            rows[i] = new Row(i % 3 == 0 ? "api" : "db", i % 5 == 0 ? ["main"] : ["main", "run", $"f{i % 7}"], i);
        }

        using MemoryStream stream = new MemoryStream();
        await using (VortexFileWriter writer = VortexSession.Default.CreateWriter(PipeWriter.Create(stream, new StreamPipeWriterOptions(leaveOpen: true)), Row.Schema))
        {
            await writer.WriteAsync<Row>(rows, Ct);
            await writer.CompleteAsync(Ct);
        }

        await using VortexFile file = await MemoryFiles.OpenAsync(stream.ToArray());
        DType schema = VortexTypes.ToDType(Row.Schema, new DTypeArena());
        PathCountsPlan plan = new PathCountsPlan([nameof(Row.Service)], [nameof(Row.Stack)], ListEnd.Last, [nameof(Row.Value)], 1 << 14);
        int batches = 0;
        await foreach (RecordBatch read in file.Scan<Row>().ToBatchesAsync(Ct))
        {
            using RecordBatch batch = read;
            CanonicalArena arena = batch.Arena;
            CanonicalNode root = arena.GetNode(batch.RootIndex);
            int[] fields = [root.GetFieldIndex(0), root.GetFieldIndex(1), root.GetFieldIndex(2)];
            int count = batch.RowCount;
            PathCountsBuilder builder = PathCountsBuilder.For(plan, schema, new Refusing())!;
            try
            {
                PathsBatch first = builder.Prepare(arena, fields, count)!;
                PathsBatch held = builder.Prepare(arena, fields, count)!;
                Int128[] values = held.Values.AsSpan(0, count).ToArray();

                builder.Feed(first);
                Assert.NotNull(builder.Abandoned);
                Assert.True(held.Values.Length >= count, "The batch still held was given back.");
                Assert.True(values.AsSpan().SequenceEqual(held.Values.AsSpan(0, count)), "The batch still held lost its values.");

                builder.Feed(held);
                Assert.Null(builder.Prepare(arena, fields, count));
                Assert.Null(builder.Finish());
            }
            finally
            {
                builder.Release();
            }

            batches++;
        }

        Assert.True(batches > 0, "The file gave no batch.");
    }

    /// <summary>
    /// A tree past what the table numbers, 2^29 nodes, here a bound of 1 024 the test sets: the region is given up, as for a
    /// refusal of memory, and the batch folds without throwing, since an index the reader may do without refuses no row.
    /// </summary>
    [Fact]
    public async Task ATreePastWhatTheTableNumbersGivesTheRegionUp()
    {
        Row[] rows = new Row[3_000];
        for (int i = 0; i < rows.Length; i++)
        {
            rows[i] = new Row("api", ["main", $"f{i}"], i);
        }

        using MemoryStream stream = new MemoryStream();
        await using (VortexFileWriter writer = VortexSession.Default.CreateWriter(PipeWriter.Create(stream, new StreamPipeWriterOptions(leaveOpen: true)), Row.Schema))
        {
            await writer.WriteAsync<Row>(rows, Ct);
            await writer.CompleteAsync(Ct);
        }

        await using VortexFile file = await MemoryFiles.OpenAsync(stream.ToArray());
        DType schema = VortexTypes.ToDType(Row.Schema, new DTypeArena());
        PathCountsPlan plan = new PathCountsPlan([nameof(Row.Service)], [nameof(Row.Stack)], ListEnd.First, [nameof(Row.Value)], 1 << 14);
        TestAccount account = new TestAccount();
        PathCountsBuilder builder = PathCountsBuilder.For(plan, schema, account)!;
        builder.MostTableNodes = 1_024;
        try
        {
            await foreach (RecordBatch read in file.Scan<Row>().ToBatchesAsync(Ct))
            {
                using RecordBatch batch = read;
                CanonicalNode root = batch.Arena.GetNode(batch.RootIndex);
                int[] fields = [root.GetFieldIndex(0), root.GetFieldIndex(1), root.GetFieldIndex(2)];
                if (builder.Prepare(batch.Arena, fields, batch.RowCount) is { } prepared)
                {
                    builder.Feed(prepared);
                }
            }

            Assert.NotNull(builder.Abandoned);
            Assert.Null(builder.Finish());
        }
        finally
        {
            builder.Release();
        }

        Assert.Equal(0, account.Held);
    }

    /// <summary>An account that refuses every block it counts, as a writer's does past its budget.</summary>
    private sealed class Refusing : MemoryAccount
    {
        internal override bool TryTake(long bytes) => false;

        internal override void Give(long bytes)
        {
        }

        internal override VortexMemoryException Refused(long bytes) => new VortexMemoryException($"This test's account refuses every block, and {bytes} bytes were asked.");
    }

    [VortexRecord]
    public partial record struct Row(string Service, string[] Stack, long Value);
}
