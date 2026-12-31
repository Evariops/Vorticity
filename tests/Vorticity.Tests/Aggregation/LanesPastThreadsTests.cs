using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Vorticity.Tests.Aggregation;

/// <summary>
/// More lanes than the pool may run threads, under a budget their tables outgrow: a lane that waited for memory, or for its
/// turn, on a thread would hold it from the lane it waits for.
/// </summary>
[Collection(nameof(MemoryPeaksCollection))]
[Trait("Category", "RunsAlone")]
public sealed partial class LanesPastThreadsTests
{
    [Fact]
    public async Task LanesWaitOnTasksWhenThePoolHasNoThreadToSpare()
    {
        string path = await WriteAsync();
        int threads = Environment.ProcessorCount;
        ThreadPool.GetMaxThreads(out int workers, out int ports);
        try
        {
            (List<long> expected, long tables) = await SumsAsync(path, Budgets.Of(1L << 30), degree: 2 * threads);
            QueryMemoryBudget under = Budgets.Of(Math.Max(4L << 20, tables / 4));
            Assert.True(ThreadPool.SetMaxThreads(threads, ports));
            (List<long> pressed, _) = await SumsAsync(path, under, degree: 2 * threads).WaitAsync(TimeSpan.FromMinutes(2), Ct);
            Assert.Equal(expected, pressed);
            Assert.Equal(0, under.ReservedBytes);
        }
        finally
        {
            ThreadPool.SetMaxThreads(workers, ports);
            System.IO.File.Delete(path);
        }
    }

    private static async Task<string> WriteAsync()
    {
        const int rows = 1_200_000;
        Row[] data = new Row[rows];
        for (int row = 0; row < rows; row++)
        {
            data[row] = new Row((int)(((ulong)row * 0x9E37_79B9_7F4A_7C15UL >> 24) % 100_000), row % 100);
        }

        string path = Path.Combine(AppContext.BaseDirectory, "lanes-past-threads", $"rows-{Environment.ProcessId}-{Guid.NewGuid():N}.vortex");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using VortexFileWriter writer = VortexSession.Default.CreateWriter<Row>(path);
        await writer.WriteAsync<Row>(data, Ct);
        await writer.CompleteAsync(Ct);
        return path;
    }

    private static async Task<(List<long> Sums, long Peak)> SumsAsync(string path, QueryMemoryBudget budget, int degree)
    {
        await using VortexSession session = VortexSession.Create(options =>
        {
            options.MaxDegreeOfParallelism = degree;
            options.MemoryBudget = budget;
        });

        await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
        Aggregation<long> sums = file.Scan<Row>().With(new ScanOptions { BatchRows = 1_024 }).GroupBy(r => r.Key).OrderBy(g => g.Key).Select(g => g.Sum(x => x.Value));
        return (await sums.ToListAsync(Ct), budget.PeakBytes);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [VortexRecord]
    public partial record struct Row(int Key, long Value);
}
