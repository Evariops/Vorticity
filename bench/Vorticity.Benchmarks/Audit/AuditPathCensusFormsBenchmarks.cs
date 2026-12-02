// What a census of a variant column's paths costs a row when its rows' forms interleave: 65,536 rows of attributes, each
// one of three forms of 8 keys (log records of three sources, one row of each in turn), so that each row's metadata is
// the one two rows before, never the row before's; read from a file in memory, every row counted.
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using BenchmarkDotNet.Attributes;

using Vorticity.Compute;
using Vorticity.Expressions;
using Vorticity.IO;
using Vorticity.Scanning;
using Vorticity.Types.Variants;

namespace Vorticity.Benchmarks.Audit;

/// <summary>A census of a variant column whose rows' forms interleave.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public partial class AuditPathCensusFormsBenchmarks
{
    private const int Rows = 65_536;

    private readonly List<RecordBatch> _batches = [];
    private readonly ColumnFieldExpr _column = new ColumnFieldExpr(nameof(Line.Attributes));
    private readonly PathCensus _census = new PathCensus();
    private VortexFile _file = null!;

    /// <summary>A log line.</summary>
    [VortexRecord]
    public partial record struct Line(long Id, Variant Attributes);

    /// <summary>Writes the file and reads its batches.</summary>
    [GlobalSetup]
    public void Setup()
    {
        string path = Path.Combine(Path.GetTempPath(), $"vorticity-audit-census-forms-{Guid.NewGuid():N}.vortex");
        try
        {
            Random random = new Random(53);
            Line[] rows = new Line[Rows];
            for (int i = 0; i < Rows; i++)
            {
                // Form f names keys f*8 .. f*8+7, half texts and half integers.
                int form = i % 3;
                (string, Variant)[] pairs = new (string, Variant)[8];
                for (int k = 0; k < 8; k++)
                {
                    int key = (form * 8) + k;
                    pairs[k] = ($"s{form}k{key:D2}", k % 2 == 0 ? Variant.From($"v{random.Next(100)}") : Variant.From(random.Next(1_000)));
                }

                rows[i] = new Line(i, Variant.Object(pairs));
            }

            WriteAsync(path, rows).GetAwaiter().GetResult();
            _file = VortexFile.OpenAsync(new MemorySegmentSource(System.IO.File.ReadAllBytes(path)), VortexOpenOptions.Default).AsTask().GetAwaiter().GetResult();
        }
        finally
        {
            System.IO.File.Delete(path);
        }

        foreach (RecordBatch batch in _file.ScanBuilder().WithDegreeOfParallelism(1).ExecuteAsync().ToBlockingEnumerable())
        {
            using (batch)
            {
                _batches.Add(RecordBatch.Own(batch.Arena, batch.RootIndex, batch.StartRow, null, null, default, 0, Vorticity.Buffers.MemoryAccount.Caller));
            }
        }

        Console.WriteLine($"// {_batches.Count} batches; {Count()} rows counted");
    }

    /// <summary>Disposes the batches and the file.</summary>
    [GlobalCleanup]
    public void Cleanup()
    {
        foreach (RecordBatch batch in _batches)
        {
            batch.Dispose();
        }

        _census.Release();
        _file.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    /// <summary>Every row counted, by row.</summary>
    [Benchmark(OperationsPerInvoke = Rows)]
    public long Count()
    {
        _census.Clear();
        for (int b = 0; b < _batches.Count; b++)
        {
            RecordBatch batch = _batches[b];
            int node = FilterEvaluator.Resolve(batch.Arena, batch.RootIndex, _column, batch.RowCount);
            _census.Add(PathCensus.Prepare(batch.Arena, node, batch.RowCount));
        }

        return _census.Rows;
    }

    private static async Task WriteAsync(string path, Line[] rows)
    {
        await using VortexFileWriter writer = VortexSession.Default.CreateWriter<Line>(path, new VortexWriteOptions { BlockRows = 8_192 });
        await writer.WriteAsync<Line>(rows, CancellationToken.None).ConfigureAwait(false);
        await writer.CompleteAsync(CancellationToken.None).ConfigureAwait(false);
    }
}
