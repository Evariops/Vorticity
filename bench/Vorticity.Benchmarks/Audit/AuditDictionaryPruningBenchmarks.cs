// What a question pays to rule a Parquet row group out by its dictionaries: for each column the filter reads alone, a
// reader of its dictionaries made, the group's dictionary pages read and decoded, and the filter asked of their values.
//
// One row group of 8,192 rows, two text columns of three and five values each, a count of the rows where either column
// holds a value inside its bounds that neither dictionary holds: both dictionaries read, the group ruled out.
using System;
using System.Threading;
using System.Threading.Tasks;

using BenchmarkDotNet.Attributes;

using Vorticity.Expressions;
using Vorticity.Parquet;

namespace Vorticity.Benchmarks.Audit;

/// <summary>A count two dictionaries rule out.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public partial class AuditDictionaryPruningBenchmarks
{
    private const int Rows = 8_192;

    private static readonly string[] Tags = ["apple", "cherry", "plum"];
    private static readonly string[] Notes = ["n-1", "n-2", "n-3", "n-4", "n-5"];

    private string _path = null!;
    private ParquetFile _file = null!;
    private VortexExpr _filter = null!;

    /// <summary>Two tags.</summary>
    [VortexRecord]
    public partial record struct Row(string Tag, string Note);

    /// <summary>Writes the file and opens it.</summary>
    [GlobalSetup]
    public void Setup()
    {
        _path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"vorticity-audit-dictprune-{Guid.NewGuid():N}.parquet");
        WriteAsync().GetAwaiter().GetResult();
        _file = VortexSession.Default.OpenParquetAsync(_path, null, CancellationToken.None).AsTask().GetAwaiter().GetResult();
        _filter = Expr.Or(
            Expr.Eq(Expr.Field("Tag"), Expr.Literal(FilterLiteral.From("grape"))),
            Expr.Eq(Expr.Field("Note"), Expr.Literal(FilterLiteral.From("n-2x"))));
        Console.WriteLine($"// {Count()} rows counted");
    }

    private async Task WriteAsync()
    {
        Row[] rows = new Row[Rows];
        for (int i = 0; i < Rows; i++)
        {
            rows[i] = new Row(Tags[i % Tags.Length], Notes[i % Notes.Length]);
        }

        await using ParquetFileWriter writer = VortexSession.Default.CreateParquetWriter<Row>(_path, new ParquetWriteOptions());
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

    /// <summary>The rows either column matches, none.</summary>
    [Benchmark]
    public long Count() => _file.Scan().Where(_filter).CountAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
}
