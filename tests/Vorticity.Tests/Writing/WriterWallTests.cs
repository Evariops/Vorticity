using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Aggregating;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Parquet;
using Vorticity.Writing;
using Xunit;

namespace Vorticity.Tests.Writing;

/// <summary>
/// The memory budget is a wall for a writer too: short of room, it writes what it holds, then waits for its turn, and its file
/// holds every row it was given.
/// </summary>
public sealed partial class WriterWallTests
{
    private const int Few = 200_000;
    private const int Many = 5 * Few;

    // The rows of a call, which the caller's builder holds whole.
    private const int CallRows = 10_000;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [VortexRecord]
    public partial record struct Line(long Number, string Text, int Few, double Measure);

    /// <summary>
    /// What writers go on by without asking: the rows of a call, in buffers grown by doubling, those of its last block that
    /// wait for their chunk, and a chunk's encoding.
    /// </summary>
    private static long Floor(int writers) => writers * (4L << 20);

    /// <summary>What a writer's lanes go on by past the room asked for a block: a chunk each being encoded.</summary>
    private static long Encoding(int lanes) => (512L << 10) + (lanes * (128L << 10));

    [Theory]
    [InlineData(8, 1, 1)]
    [InlineData(8, 8, 1)]
    [InlineData(16, 1, 1)]
    [InlineData(16, 8, 1)]
    [InlineData(8, 4, 4)]
    public async Task FiveTimesTheRowsHoldNoMore(int mib, int degree, int writers)
    {
        QueryMemoryBudget few = new QueryMemoryBudget((long)mib << 20);
        await WriteAllAsync(few, degree, writers, Few);
        QueryMemoryBudget many = new QueryMemoryBudget((long)mib << 20);
        await WriteAllAsync(many, degree, writers, Many);
        long most = Math.Max(few.CeilingBytes, Floor(writers)) + Encoding(degree);
        Assert.True(
            few.PeakBytes <= most && many.PeakBytes <= most,
            $"{writers} at {degree}: {few.PeakBytes >> 10} KiB held at the peak of {Few} rows, {many.PeakBytes >> 10} of {Many}, under {most >> 10}");
        Assert.Equal(0, many.ReservedBytes);
    }

    /// <summary>
    /// A writer that gives a transit context back holds none of its blocks: they stayed in it, counted for that writer until
    /// another had taken the context, which filled them with rows no one counted.
    /// </summary>
    [Fact]
    public void AContextGivenBackHoldsNoBlock()
    {
        QueryMemoryBudget budget = new QueryMemoryBudget(8L << 20);
        using WorkAccount work = new WorkAccount(budget, "a writer");
        ScanContext context = TransitContexts.Rent(work);
        _ = context.Canonical.Allocate(1 << 20, 64);
        Assert.True(work.Held >= 1 << 20, $"{work.Held} bytes counted");
        TransitContexts.Return(context);
        Assert.Equal(0, work.Held);
    }

    /// <summary>What another holds of the budget, and never gives back, neither fails a writer nor has it wait for good.</summary>
    [Theory]
    [InlineData(1, 1)]
    [InlineData(4, 1)]
    [InlineData(4, 4)]
    public async Task ABudgetHeldWholeByAnotherFailsNoWriter(int degree, int writers)
    {
        QueryMemoryBudget budget = new QueryMemoryBudget(8L << 20);
        using QueryMemory other = new QueryMemory(budget);
        Assert.True(other.TryGrow(budget.CeilingBytes));
        await WriteAllAsync(budget, degree, writers, Few);
        long past = budget.PeakBytes - budget.CeilingBytes;
        Assert.True(past <= Floor(writers) + Encoding(degree), $"{writers} at {degree}: {past >> 10} KiB held past a budget another holds whole, under {(Floor(writers) + Encoding(degree)) >> 10}");
        Assert.Equal(budget.CeilingBytes, budget.ReservedBytes);
    }

    /// <summary>
    /// A budget taken whole by another after the last write, before the file ends: the end ends the writer's chunks shorter, as
    /// a write would, whatever its columns gather by then, and the file holds every row.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task ABudgetTakenBeforeTheEndFailsNoWriter(int degree)
    {
        string directory = TestScratch.Create("vorticity-writes-");
        try
        {
            int cut = 0;
            for (int calls = 1; calls <= 16; calls++)
            {
                string path = Path.Combine(directory, $"{calls}.vortex");
                QueryMemoryBudget budget = new QueryMemoryBudget(8L << 20);
                using QueryMemory other = new QueryMemory(budget);
                await using VortexSession session = VortexSession.Create(o =>
                {
                    o.JobMemoryBudget = budget;
                    o.MaxDegreeOfParallelism = degree;
                });
                await using (VortexFileWriter writer = session.CreateWriter<Line>(path))
                {
                    for (int call = 0; call < calls; call++)
                    {
                        await writer.WriteAsync<Line>([.. Enumerable.Range(call * CallRows, CallRows).Select(static i => Of(i))], Ct);
                    }

                    int before = writer.GroupsCutShort;
                    other.HoldOn(budget.CeilingBytes);
                    await writer.CompleteAsync(Ct);
                    cut += writer.GroupsCutShort - before;
                }

                Assert.Equal(budget.CeilingBytes, budget.ReservedBytes);
                await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
                Assert.Equal(
                    (calls * CallRows, Enumerable.Range(0, calls * CallRows).Sum(static i => Of(i).Number)),
                    (await file.Scan<Line>().CountAsync(Ct), await file.Scan<Line>().SumAsync(l => l.Number, Ct)));
            }

            Assert.True(cut > 0, "no file's end ended a group for want of memory");
        }
        finally
        {
            Refusals.DeleteDirectory(directory);
        }
    }

    /// <summary>A Parquet writer ends its row groups sooner, short of memory: the same rows, in more of them.</summary>
    [Theory]
    [InlineData(1, false)]
    [InlineData(8, false)]
    [InlineData(1, true)]
    [InlineData(8, true)]
    public async Task AParquetWriterEndsItsRowGroupsSooner(int degree, bool held)
    {
        QueryMemoryBudget budget = new QueryMemoryBudget(8L << 20);
        if (held)
        {
            Assert.True(budget.TryReserve(budget.CeilingBytes));
        }

        string directory = TestScratch.Create("vorticity-writes-");
        try
        {
            string path = Path.Combine(directory, "written.parquet");
            await using VortexSession session = VortexSession.Create(o =>
            {
                o.JobMemoryBudget = budget;
                o.MaxDegreeOfParallelism = degree;
            });
            await using (ParquetFileWriter writer = session.CreateParquetWriter<Line>(path))
            {
                Line[] rows = new Line[CallRows];
                for (int from = 0; from < Many; from += rows.Length)
                {
                    for (int i = 0; i < rows.Length; i++)
                    {
                        rows[i] = Of(from + i);
                    }

                    await writer.WriteAsync<Line>(rows, Ct);
                }

                await writer.CompleteAsync(Ct);
            }

            long past = budget.PeakBytes - budget.CeilingBytes;
            Assert.Equal(held ? budget.CeilingBytes : 0, budget.ReservedBytes);
            await using VortexSession reading = VortexSession.Create(static _ => { });
            await using ParquetFile file = await reading.OpenParquetAsync(path, cancellationToken: Ct);
            Assert.Equal((Many, Enumerable.Range(0, Many).Sum(static i => Of(i).Number)), (await file.Scan<Line>().CountAsync(Ct), await file.Scan<Line>().SumAsync(l => l.Number, Ct)));
            long most = held ? Floor(1) + Encoding(degree) : Encoding(degree);
            Assert.True(past <= most, $"{past >> 10} KiB held past a budget of {budget.CeilingBytes >> 10}, under {most >> 10}");
        }
        finally
        {
            Refusals.DeleteDirectory(directory);
        }
    }

    /// <summary>With room, a writer writes what it wrote under no budget, byte for byte, and nothing before it ends.</summary>
    [Fact]
    public async Task ABudgetWithRoomChangesNoByte()
    {
        string directory = TestScratch.Create("vorticity-writes-");
        try
        {
            Guid identity = Guid.NewGuid();
            string free = Path.Combine(directory, "free.vortex");
            string bound = Path.Combine(directory, "bound.vortex");
            await using (VortexSession session = VortexSession.Create(static _ => { }))
            {
                await WriteAsync(session, free, Few, identity);
            }

            await using (VortexSession session = VortexSession.Create(o => o.JobMemoryBudget = new QueryMemoryBudget(256L << 20)))
            {
                await WriteAsync(session, bound, Few, identity);
            }

            Assert.Equal(await System.IO.File.ReadAllBytesAsync(free, Ct), await System.IO.File.ReadAllBytesAsync(bound, Ct));
        }
        finally
        {
            Refusals.DeleteDirectory(directory);
        }
    }

    private static async Task WriteAllAsync(QueryMemoryBudget budget, int degree, int writers, int rows)
    {
        string directory = TestScratch.Create("vorticity-writes-");
        try
        {
            string[] paths = [.. Enumerable.Range(0, writers).Select(w => Path.Combine(directory, $"{w}.vortex"))];
            await using (VortexSession session = VortexSession.Create(o =>
            {
                o.JobMemoryBudget = budget;
                o.MaxDegreeOfParallelism = degree;
            }))
            {
                await Task.WhenAll(paths.Select(path => Task.Run(() => WriteAsync(session, path, rows), Ct))).WaitAsync(TimeSpan.FromMinutes(1), Ct);
            }

            await using VortexSession reading = VortexSession.Create(static _ => { });
            foreach (string path in paths)
            {
                await using VortexFile file = await reading.OpenAsync(path, cancellationToken: Ct);
                long number = 0;
                await foreach (Line line in file.Scan<Line>().ToRecordsAsync(Ct))
                {
                    if (line != Of(number))
                    {
                        Assert.Equal(Of(number), line);
                    }

                    number++;
                }

                Assert.Equal(rows, number);
            }
        }
        finally
        {
            Refusals.DeleteDirectory(directory);
        }
    }

    private static Line Of(long number)
    {
        ulong mixed = (ulong)number * 0x9E3779B97F4A7C15;
        return new Line((long)(mixed >> 20), $"line {mixed >> 40:x} of {number % 1000}", (int)(number % 50), mixed / 1e6);
    }

    private static async Task WriteAsync(VortexSession session, string path, int count, Guid? identity = null)
    {
        await using VortexFileWriter writer = session.CreateWriter<Line>(path, identity is { } id ? VortexWriteOptions.Default.WithIdentity(id) : null);
        Line[] rows = new Line[CallRows];
        for (int from = 0; from < count; from += rows.Length)
        {
            for (int i = 0; i < rows.Length; i++)
            {
                rows[i] = Of(from + i);
            }

            await writer.WriteAsync<Line>(rows, Ct);
        }

        await writer.CompleteAsync(Ct);
    }
}
