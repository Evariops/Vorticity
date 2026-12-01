// What a read of a file whose buffers another writer compressed with `vortex.zstd_buffers` pays: every batch of every
// column decoded, each node's compressed buffers read back from its metadata and decompressed.
//
// The conformance corpus's zstd_buffers file, written by the reference implementation, read whole from memory.
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using BenchmarkDotNet.Attributes;

using Vorticity.IO;
using Vorticity.Scanning;

namespace Vorticity.Benchmarks.Audit;

/// <summary>A file of zstd-compressed buffers read whole.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public class AuditZstdBuffersBenchmarks
{
    private VortexFile _file = null!;

    /// <summary>Opens the corpus file from memory.</summary>
    [GlobalSetup]
    public void Setup()
    {
        string path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../tests/Vorticity.Conformance/corpus/encodings/zstd_buffers.vortex"));
        _file = VortexFile.OpenAsync(new MemorySegmentSource(System.IO.File.ReadAllBytes(path)), VortexOpenOptions.Default).AsTask().GetAwaiter().GetResult();
        Console.WriteLine($"// {_file.RowCount} rows, {Read()} batches");
    }

    /// <summary>Closes the file.</summary>
    [GlobalCleanup]
    public void Cleanup() => _file.DisposeAsync().AsTask().GetAwaiter().GetResult();

    /// <summary>Every batch read.</summary>
    [Benchmark]
    public int Read() => ReadAsync().GetAwaiter().GetResult();

    private async Task<int> ReadAsync()
    {
        int batches = 0;
        await foreach (RecordBatch batch in _file.ScanBuilder().WithDegreeOfParallelism(1).ExecuteAsync().ConfigureAwait(false))
        {
            batches++;
            batch.Dispose();
        }

        return batches;
    }
}
