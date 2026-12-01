// What a Parquet read pays a nullable column's pages: each page's values decoded where they are dense, one per valid row,
// then spread over its rows, a null row's slot zero; the batches read whole (Consume.Batch).
//
// 1,048,576 longs, one in ten null, in pages of the writer's default size, encoded as a dictionary of 1,000 values, as
// DELTA_BINARY_PACKED, or as BYTE_STREAM_SPLIT, uncompressed, read from memory, one lane.
#pragma warning disable VX0003 // The encoding hints are experimental.
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using BenchmarkDotNet.Attributes;

using Vorticity.Parquet;
using Vorticity.Scanning;

namespace Vorticity.Benchmarks.Audit;

/// <summary>A nullable column's pages read.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public partial class AuditNullablePagesBenchmarks
{
    private const int Rows = 1 << 20;

    private string _path = null!;
    private ParquetFile _file = null!;

    /// <summary>The column's encoding.</summary>
    [Params(ParquetEncodingHint.Dictionary, ParquetEncodingHint.DeltaBinaryPacked, ParquetEncodingHint.ByteStreamSplit)]
    public ParquetEncodingHint Encoding { get; set; }

    /// <summary>A value or none.</summary>
    [VortexRecord]
    public partial record struct Row(long? Value);

    /// <summary>Writes the file and opens it.</summary>
    [GlobalSetup]
    public void Setup()
    {
        _path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"vorticity-audit-nullpages-{Guid.NewGuid():N}.parquet");
        WriteAsync().GetAwaiter().GetResult();
        _file = VortexSession.Default.OpenParquetAsync(_path, null, CancellationToken.None).AsTask().GetAwaiter().GetResult();
        Console.WriteLine($"// {Read()} read");
    }

    private async Task WriteAsync()
    {
        Random random = new Random(241);
        Row[] rows = new Row[Rows];
        for (int i = 0; i < Rows; i++)
        {
            rows[i] = new Row(random.Next(10) == 0 ? null : 1_000_000L + random.Next(1_000));
        }

        ParquetWriteOptions options = new ParquetWriteOptions
        {
            Compression = ParquetCompression.Uncompressed,
            Hints = new Dictionary<string, ParquetEncodingHint> { ["Value"] = Encoding },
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

    /// <summary>Every row read: a row.</summary>
    [Benchmark(OperationsPerInvoke = Rows)]
    public long Read() => ReadAsync().GetAwaiter().GetResult();

    private async Task<long> ReadAsync()
    {
        long sum = 0;
        await foreach (RecordBatch batch in _file.Scan().With(new ScanOptions { DegreeOfParallelism = 1 }).ToBatchesAsync(CancellationToken.None).ConfigureAwait(false))
        {
            using (batch)
            {
                sum += Vorticity.Bench.Scenarios.Consume.Batch(batch);
            }
        }

        return sum;
    }
}
