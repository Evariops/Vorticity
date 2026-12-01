// What a question pays a Parquet file's Bloom filters: for each row group, the filter of the column an equality asks about
// read and copied out, then probed, a group ruled out when the value is absent.
//
// 4,194,304 unique ids in four row groups of 1,048,576, a Bloom filter at 1 % on the id (about 1.2 MB a group), an
// equality on an id no group holds: each group read, its filter probed, every group ruled out.
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using BenchmarkDotNet.Attributes;

using Vorticity.Parquet;

namespace Vorticity.Benchmarks.Audit;

/// <summary>An equality ruled out by row groups' Bloom filters.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public partial class AuditParquetBloomBenchmarks
{
    private const int Rows = 1 << 22;

    private string _path = null!;
    private ParquetFile _file = null!;

    /// <summary>An id.</summary>
    [VortexRecord]
    public partial record struct Row(long Id);

    /// <summary>Writes the file and opens it.</summary>
    [GlobalSetup]
    public void Setup()
    {
        _path = Path.Combine(Path.GetTempPath(), $"vorticity-audit-pqbloom-{Guid.NewGuid():N}.parquet");
        WriteAsync().GetAwaiter().GetResult();
        _file = VortexSession.Default.OpenParquetAsync(_path, null, CancellationToken.None).AsTask().GetAwaiter().GetResult();
        Console.WriteLine($"// {Count()} rows match");
    }

    private async Task WriteAsync()
    {
        Row[] rows = new Row[Rows];
        for (int i = 0; i < Rows; i++)
        {
            rows[i] = new Row(i * 2L);
        }

        ParquetWriteOptions options = new ParquetWriteOptions
        {
            RowGroupRows = 1 << 20,
            BloomFilters = new Dictionary<string, double> { ["Id"] = 0.01 },
        };
        await using ParquetFileWriter writer = VortexSession.Default.CreateParquetWriter<Row>(_path, options);
        await writer.WriteAsync<Row>(rows, CancellationToken.None).ConfigureAwait(false);
        await writer.CompleteAsync(CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>Closes and deletes the file.</summary>
    [GlobalCleanup]
    public void Cleanup()
    {
        _file.DisposeAsync().AsTask().GetAwaiter().GetResult();
        System.IO.File.Delete(_path);
    }

    /// <summary>The rows equal to an odd id, which no group holds.</summary>
    [Benchmark]
    public long Count() => _file.Scan("Id").Where($"Id = {1_234_567L}").CountAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
}
