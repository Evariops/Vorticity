// What a scan pays to validate a column of views it reads twice: a filter on a text column that the scan also returns,
// decoded by the filter's own pass and again for the rows kept, its views and their bytes checked each time.
//
// 262,144 log lines of 40 to 100 characters, written as plain views, one lane, from memory; the filter keeps a line in two.
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using BenchmarkDotNet.Attributes;

using Vorticity.Expressions;
using Vorticity.IO;
using Vorticity.Scanning;

namespace Vorticity.Benchmarks.Audit;

/// <summary>A filtered scan of a text column it returns.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public partial class AuditViewValidationScanBenchmarks
{
    private const int Rows = 262_144;

    private VortexFile _file = null!;
    private VortexExpr _filter = null!;

    /// <summary>A log line.</summary>
    [VortexRecord]
    public partial record struct Line(string Text);

    /// <summary>Writes the file and opens it from memory.</summary>
    [GlobalSetup]
    public void Setup()
    {
        Random random = new Random(227);
        Line[] lines = new Line[Rows];
        for (int i = 0; i < Rows; i++)
        {
            lines[i] = new Line((random.Next(2) == 0 ? "a" : "b") + new string((char)('c' + random.Next(20)), random.Next(40, 100)));
        }

        string path = Path.Combine(Path.GetTempPath(), $"vorticity-audit-viewscan-{Guid.NewGuid():N}.vortex");
        try
        {
            WriteAsync(path, lines).GetAwaiter().GetResult();
            _file = VortexFile.OpenAsync(new MemorySegmentSource(System.IO.File.ReadAllBytes(path)), VortexOpenOptions.Default).AsTask().GetAwaiter().GetResult();
        }
        finally
        {
            System.IO.File.Delete(path);
        }

        _filter = Expr.StartsWith(Expr.Field("Text"), FilterLiteral.From("a"));
        Console.WriteLine($"// {Scan()} rows kept");
    }

    private static async Task WriteAsync(string path, Line[] lines)
    {
        VortexWriteOptions options = new VortexWriteOptions { Hints = ImmutableDictionary<string, EncodingHint>.Empty.Add("Text", EncodingHint.Canonical) };
        await using VortexFileWriter writer = VortexSession.Default.CreateWriter<Line>(path, options);
        await writer.WriteAsync<Line>(lines, CancellationToken.None).ConfigureAwait(false);
        await writer.CompleteAsync(CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>Closes the file.</summary>
    [GlobalCleanup]
    public void Cleanup() => _file.DisposeAsync().AsTask().GetAwaiter().GetResult();

    /// <summary>The lines that start with an a, read.</summary>
    [Benchmark]
    public long Scan() => ScanAsync().GetAwaiter().GetResult();

    private async Task<long> ScanAsync()
    {
        long rows = 0;
        await foreach (RecordBatch batch in _file.ScanBuilder().Project("Text").Where(_filter).WithDegreeOfParallelism(1).ExecuteAsync().ConfigureAwait(false))
        {
            rows += batch.RowCount;
            batch.Dispose();
        }

        return rows;
    }
}
