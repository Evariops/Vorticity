// What a key-ordered read pays per window when its splits are decoded on several lanes: 262,144 rows (a `Key`, a `Value`)
// written as four sorted runs whose keys interleave, as sorted appends one after the other, in chunks of one block of
// 1,024 rows, read from a file in memory in key order four lanes wide, windows of 4,096 or 32,768 entries: each window
// touches a split of each run, which the lanes decode one each; the key indexed as sorted runs. Every key and value read.
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using BenchmarkDotNet.Attributes;

using Vorticity.Arrays;
using Vorticity.Indexes;
using Vorticity.IO;
using Vorticity.Scanning;

namespace Vorticity.Benchmarks.Audit;

/// <summary>A key-ordered read decoded on four lanes.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public partial class AuditKeyOrderLanesBenchmarks
{
    private const int Rows = 262_144;

    private VortexFile _file = null!;

    /// <summary>The entries a window walks: the batch size.</summary>
    [Params(4_096, 32_768)]
    public int Window { get; set; }

    /// <summary>A row: its key and its value.</summary>
    [VortexRecord]
    public partial record struct Keyed(long Key, double Value);

    /// <summary>Writes the file and opens it in memory.</summary>
    [GlobalSetup]
    public void Setup()
    {
        string path = Path.Combine(Path.GetTempPath(), $"vorticity-audit-key-lanes-{Guid.NewGuid():N}.vortex");
        try
        {
            Random random = new Random(61);
            Keyed[] rows = new Keyed[Rows];
            // Four runs of rows, each sorted, whose keys interleave: run r holds the keys 4k + r.
            int run = Rows / 4;
            for (int i = 0; i < Rows; i++)
            {
                rows[i] = new Keyed((4L * (i % run)) + (i / run), random.NextDouble());
            }

            WriteAsync(path, rows).GetAwaiter().GetResult();
            _file = VortexFile.OpenAsync(new MemorySegmentSource(System.IO.File.ReadAllBytes(path)), VortexOpenOptions.Default).AsTask().GetAwaiter().GetResult();
        }
        finally
        {
            System.IO.File.Delete(path);
        }

        Console.WriteLine($"// {Read()} summed");
    }

    /// <summary>Closes the file.</summary>
    [GlobalCleanup]
    public void Cleanup() => _file.DisposeAsync().AsTask().GetAwaiter().GetResult();

    /// <summary>Every row read in key order, its key and value summed.</summary>
    [Benchmark]
    public double Read() => ReadAsync().GetAwaiter().GetResult();

    private async Task<double> ReadAsync()
    {
        double sum = 0;
        await foreach (RecordBatch batch in _file.ScanBuilder().InKeyOrder(nameof(Keyed.Key)).WithDegreeOfParallelism(4).WithMaxBatchRows(Window).ExecuteAsync())
        {
            ReadOnlySpan<long> keys = batch.Column(0).AsPrimitive<long>().Values;
            ReadOnlySpan<double> values = batch.Column(1).AsPrimitive<double>().Values;
            for (int i = 0; i < keys.Length; i++)
            {
                sum += keys[i] + values[i];
            }
        }

        return sum;
    }

    private static async Task WriteAsync(string path, Keyed[] rows)
    {
        await using VortexFileWriter writer = VortexSession.Default.CreateWriter<Keyed>(path, new VortexWriteOptions { BlockRows = 1_024, ChunkTargetBytes = 8_192, Indexes = IndexPolicy.None.SortedRuns(nameof(Keyed.Key), required: true).WithBudgetPerMille(100_000) });
        await writer.WriteAsync<Keyed>(rows, CancellationToken.None).ConfigureAwait(false);
        await writer.CompleteAsync(CancellationToken.None).ConfigureAwait(false);
    }
}
