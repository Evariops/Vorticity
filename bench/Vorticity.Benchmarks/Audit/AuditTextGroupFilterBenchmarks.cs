// What a group by of a text costs a row under a filter: 4,194,304 rows of a name among 200,000 of 20 bytes, too many for
// the writer's dictionary, and a value; the rows whose value is below one half (about half of them) grouped by name and
// counted at one lane, the table of names past the second level of cache. The groups' counts are read.
using System;
using System.Threading;
using System.Threading.Tasks;

using BenchmarkDotNet.Attributes;

using Vorticity.IO;

namespace Vorticity.Benchmarks.Audit;

/// <summary>A text grouped under a filter.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public partial class AuditTextGroupFilterBenchmarks
{
    private const int Rows = 1 << 22;

    private VortexFile _file = null!;

    /// <summary>A row.</summary>
    [VortexRecord]
    public partial record struct Visit(string Name, double Value);

    /// <summary>A name and its rows.</summary>
    [VortexRecord]
    public partial record struct Counted(string Name, long Count);

    /// <summary>Writes the file and opens it from memory.</summary>
    [GlobalSetup]
    public void Setup()
    {
        Random random = new Random(37);
        Visit[] rows = new Visit[Rows];
        for (int i = 0; i < Rows; i++)
        {
            rows[i] = new Visit($"user-{random.Next(200_000):D8}-name", random.NextDouble());
        }

        string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"vorticity-audit-textfilter-{Guid.NewGuid():N}.vortex");
        WriteAsync(path, rows).GetAwaiter().GetResult();
        byte[] bytes = System.IO.File.ReadAllBytes(path);
        System.IO.File.Delete(path);
        _file = VortexFile.OpenAsync(new MemorySegmentSource(bytes), VortexOpenOptions.Default).AsTask().GetAwaiter().GetResult();
        Console.WriteLine($"// {Count()} rows counted");
    }

    /// <summary>Closes the file.</summary>
    [GlobalCleanup]
    public void Cleanup() => _file.DisposeAsync().AsTask().GetAwaiter().GetResult();

    /// <summary>The kept rows grouped by name and counted, the counts summed.</summary>
    [Benchmark]
    public long Count() => CountAsync().GetAwaiter().GetResult();

    private async Task<long> CountAsync()
    {
        Scan<Visit> scan = _file.Scan<Visit>().With(new ScanOptions { DegreeOfParallelism = 1 }).Where(r => r.Value < 0.5);
        long sum = 0;
        await foreach (Columns<Counted> batch in scan.GroupBy(r => r.Name).Select(g => (g.Key, g.Count())).As<Counted>())
        {
            foreach (long count in batch.Column<long>(1).Values)
            {
                sum += count;
            }
        }

        return sum;
    }

    private static async Task WriteAsync(string path, Visit[] rows)
    {
        await using VortexFileWriter writer = VortexSession.Default.CreateWriter<Visit>(path);
        await writer.WriteAsync<Visit>(rows, CancellationToken.None).ConfigureAwait(false);
        await writer.CompleteAsync(CancellationToken.None).ConfigureAwait(false);
    }
}
