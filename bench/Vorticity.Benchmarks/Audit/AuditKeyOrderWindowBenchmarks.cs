// What a key-ordered read pays to collect and arrange each window: 262,144 rows (a `Key`, a `Value`) in blocks of 1,024
// rows, read from a file in memory in key order on one lane, windows of 4,096 entries, every key and value read. The key
// is a sorted column, whose entries are its rows, or four sorted runs whose keys interleave, indexed as sorted runs, whose
// windows each take rows from every run.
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

/// <summary>A key-ordered read of a sorted column or of sorted runs.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public partial class AuditKeyOrderWindowBenchmarks
{
    private const int Rows = 262_144;

    private VortexFile _file = null!;

    /// <summary>Where the order comes from: the column sorted, or four interleaved runs indexed as sorted runs.</summary>
    [Params("Sorted", "Runs")]
    public string Source { get; set; } = "Sorted";

    /// <summary>A row: its key and its value.</summary>
    [VortexRecord]
    public partial record struct Keyed(long Key, double Value);

    /// <summary>Writes the file and opens it in memory.</summary>
    [GlobalSetup]
    public void Setup()
    {
        string path = Path.Combine(Path.GetTempPath(), $"vorticity-audit-key-window-{Guid.NewGuid():N}.vortex");
        try
        {
            Random random = new Random(67);
            Keyed[] rows = new Keyed[Rows];
            int run = Rows / 4;
            for (int i = 0; i < Rows; i++)
            {
                long key = Source == "Sorted" ? i : (4L * (i % run)) + (i / run);
                rows[i] = new Keyed(key, random.NextDouble());
            }

            WriteAsync(path, rows, Source == "Sorted").GetAwaiter().GetResult();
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
        await foreach (RecordBatch batch in _file.ScanBuilder().InKeyOrder(nameof(Keyed.Key)).WithDegreeOfParallelism(1).WithMaxBatchRows(4_096).ExecuteAsync())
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

    private static async Task WriteAsync(string path, Keyed[] rows, bool sorted)
    {
        VortexWriteOptions options = sorted
            ? new VortexWriteOptions { BlockRows = 1_024 }
            : new VortexWriteOptions { BlockRows = 1_024, Indexes = IndexPolicy.None.SortedRuns(nameof(Keyed.Key), required: true).WithBudgetPerMille(100_000) };
        await using VortexFileWriter writer = VortexSession.Default.CreateWriter<Keyed>(path, options);
        await writer.WriteAsync<Keyed>(rows, CancellationToken.None).ConfigureAwait(false);
        await writer.CompleteAsync(CancellationToken.None).ConfigureAwait(false);
    }
}
