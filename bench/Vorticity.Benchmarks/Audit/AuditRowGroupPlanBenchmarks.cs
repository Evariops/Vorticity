// What a filtered count of a Parquet file of many row groups pays to plan them: for each group, its statistics read as the
// bounds of the filter's column and asked whether the filter may match, or selects all, of its rows.
//
// 1,024 row groups of 8,192 unique longs in order (the fewest rows a group takes), a count of the ids under 4,194,304:
// half the groups proven whole by their bounds, half ruled out, none read.
using System;
using System.Threading;
using System.Threading.Tasks;

using BenchmarkDotNet.Attributes;

using Vorticity.Parquet;

namespace Vorticity.Benchmarks.Audit;

/// <summary>A count a file's row group statistics answer.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public partial class AuditRowGroupPlanBenchmarks
{
    private const int Groups = 1_024;
    private const int GroupRows = 8_192;

    private string _path = null!;
    private ParquetFile _file = null!;

    /// <summary>An id.</summary>
    [VortexRecord]
    public partial record struct Row(long Id);

    /// <summary>Writes the file and opens it.</summary>
    [GlobalSetup]
    public void Setup()
    {
        _path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"vorticity-audit-rgplan-{Guid.NewGuid():N}.parquet");
        WriteAsync().GetAwaiter().GetResult();
        _file = VortexSession.Default.OpenParquetAsync(_path, null, CancellationToken.None).AsTask().GetAwaiter().GetResult();
        Console.WriteLine($"// {Count()} rows counted");
    }

    private async Task WriteAsync()
    {
        Row[] rows = new Row[Groups * GroupRows];
        for (int i = 0; i < rows.Length; i++)
        {
            rows[i] = new Row(i);
        }

        await using ParquetFileWriter writer = VortexSession.Default.CreateParquetWriter<Row>(_path, new ParquetWriteOptions { RowGroupRows = GroupRows });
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

    /// <summary>The ids under half the rows: a row group planned.</summary>
    [Benchmark(OperationsPerInvoke = Groups)]
    public long Count() => _file.Scan("Id").Where($"Id < {Groups * GroupRows / 2}").CountAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
}
