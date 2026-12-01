// What a scan pays to find the rows of a filter a sorted column covers exactly: 1,048,576 rows of a key rising by one and
// a value, the rows whose key falls in a range of 4,096 asked for and their values read, from memory.
using System;
using System.Threading;
using System.Threading.Tasks;

using BenchmarkDotNet.Attributes;

using Vorticity.IO;

namespace Vorticity.Benchmarks.Audit;

/// <summary>The rows of a range of a sorted key.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public partial class AuditExactCoverBenchmarks
{
    private const int Rows = 1 << 20;

    private VortexFile _file = null!;

    /// <summary>A row.</summary>
    [VortexRecord]
    public partial record struct Keyed(long Key, long Value);

    /// <summary>Writes the file and opens it from memory.</summary>
    [GlobalSetup]
    public void Setup()
    {
        string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"vorticity-audit-cover-{Guid.NewGuid():N}.vortex");
        try
        {
            WriteAsync(path).GetAwaiter().GetResult();
            _file = VortexFile.OpenAsync(new MemorySegmentSource(System.IO.File.ReadAllBytes(path)), VortexOpenOptions.Default).AsTask().GetAwaiter().GetResult();
        }
        finally
        {
            System.IO.File.Delete(path);
        }

        Console.WriteLine($"// {Range()} summed");
    }

    private static async Task WriteAsync(string path)
    {
        Keyed[] rows = new Keyed[Rows];
        for (int i = 0; i < Rows; i++)
        {
            rows[i] = new Keyed(i, i * 7L);
        }

        await using VortexFileWriter writer = VortexSession.Default.CreateWriter<Keyed>(path);
        await writer.WriteAsync<Keyed>(rows, CancellationToken.None).ConfigureAwait(false);
        await writer.CompleteAsync(CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>Closes the file.</summary>
    [GlobalCleanup]
    public void Cleanup() => _file.DisposeAsync().AsTask().GetAwaiter().GetResult();

    /// <summary>The values of the keys in [500,000, 504,096), summed.</summary>
    [Benchmark]
    public long Range() => RangeAsync().GetAwaiter().GetResult();

    private async Task<long> RangeAsync()
    {
        long sum = 0;
        await foreach (long value in _file.Scan<Keyed>().Where(r => r.Key >= 500_000L && r.Key < 504_096L).Select(r => r.Value))
        {
            sum += value;
        }

        return sum;
    }
}
