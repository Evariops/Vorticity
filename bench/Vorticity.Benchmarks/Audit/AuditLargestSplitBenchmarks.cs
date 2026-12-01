// What an aggregation over a source that copies its reads pays before its first read: the bytes of the largest split,
// found by walking the split plan over the projected columns' layout, to bound a split read ahead.
//
// 4,194,304 rows of four columns written in blocks of 8,192 rows, opened from memory; the walk over two of them.
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using BenchmarkDotNet.Attributes;

using Vorticity.IO;
using Vorticity.Scanning;

namespace Vorticity.Benchmarks.Audit;

/// <summary>The largest split's bytes of a scan.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public partial class AuditLargestSplitBenchmarks
{
    private const int Rows = 1 << 22;

    private VortexFile _file = null!;

    /// <summary>Four columns.</summary>
    [VortexRecord]
    public partial record struct Row(long Id, double Value, int Code, long At);

    /// <summary>Writes the file and opens it from memory.</summary>
    [GlobalSetup]
    public void Setup()
    {
        string path = Path.Combine(Path.GetTempPath(), $"vorticity-audit-largest-{Guid.NewGuid():N}.vortex");
        try
        {
            WriteAsync(path).GetAwaiter().GetResult();
            _file = VortexFile.OpenAsync(new MemorySegmentSource(System.IO.File.ReadAllBytes(path)), VortexOpenOptions.Default).AsTask().GetAwaiter().GetResult();
        }
        finally
        {
            System.IO.File.Delete(path);
        }

        Console.WriteLine($"// {Largest()} bytes");
    }

    private static async Task WriteAsync(string path)
    {
        Row[] rows = new Row[Rows];
        Random random = new Random(373);
        for (int i = 0; i < Rows; i++)
        {
            rows[i] = new Row(i, random.NextDouble(), random.Next(100), 1_700_000_000_000L + i);
        }

        await using VortexFileWriter writer = VortexSession.Default.CreateWriter<Row>(path, new VortexWriteOptions { BlockRows = 8_192 });
        await writer.WriteAsync<Row>(rows, CancellationToken.None).ConfigureAwait(false);
        await writer.CompleteAsync(CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>Closes the file.</summary>
    [GlobalCleanup]
    public void Cleanup() => _file.DisposeAsync().AsTask().GetAwaiter().GetResult();

    /// <summary>The largest split's bytes over two columns.</summary>
    [Benchmark]
    public long Largest() => _file.ScanBuilder().Project("Id", "Value").LargestSplitBytes();
}
