// What a group by of five columns costs a row when one of them is a text longer than a key's word holds: 1,048,576 rows of
// four integers, two of them distinct on every row, and a name among 64 of 30 to 40 bytes, which the writer stores in a
// dictionary, grouped by all five and counted, at one lane: a group a row. The groups' counts are read.
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using BenchmarkDotNet.Attributes;

using Vorticity.IO;

namespace Vorticity.Benchmarks.Audit;

/// <summary>A group by of five columns, one a long text.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public partial class AuditTupleTextBenchmarks
{
    private const int Rows = 1 << 20;

    private VortexFile _file = null!;

    /// <summary>A row.</summary>
    [VortexRecord]
    public partial record struct Row(int A, int B, int C, int D, string Name);

    /// <summary>A group and its rows.</summary>
    [VortexRecord]
    public partial record struct Counted(int A, int B, int C, int D, string Name, long Count);

    /// <summary>Writes the file and opens it from memory.</summary>
    [GlobalSetup]
    public void Setup()
    {
        string path = Path.Combine(Path.GetTempPath(), $"vorticity-audit-tupletext-{Guid.NewGuid():N}.vortex");
        try
        {
            WriteAsync(path).GetAwaiter().GetResult();
            _file = VortexFile.OpenAsync(new MemorySegmentSource(System.IO.File.ReadAllBytes(path)), VortexOpenOptions.Default).AsTask().GetAwaiter().GetResult();
        }
        finally
        {
            System.IO.File.Delete(path);
        }

        Console.WriteLine($"// {Group()} rows counted");
    }

    private static async Task WriteAsync(string path)
    {
        string[] names = new string[64];
        for (int n = 0; n < names.Length; n++)
        {
            names[n] = $"service-{n:D2}/endpoint/{new string((char)('a' + (n % 26)), 10 + (n % 10))}";
        }

        Row[] rows = new Row[Rows];
        Random random = new Random(5);
        for (int i = 0; i < Rows; i++)
        {
            rows[i] = new Row(random.Next(), random.Next(), i % 1_000, i % 37, names[random.Next(names.Length)]);
        }

        await using VortexFileWriter writer = VortexSession.Default.CreateWriter<Row>(path);
        await writer.WriteAsync<Row>(rows, CancellationToken.None).ConfigureAwait(false);
        await writer.CompleteAsync(CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>Closes the file.</summary>
    [GlobalCleanup]
    public void Cleanup() => _file.DisposeAsync().AsTask().GetAwaiter().GetResult();

    /// <summary>Every row grouped and counted: a row.</summary>
    [Benchmark(OperationsPerInvoke = Rows)]
    public long Group() => GroupAsync().GetAwaiter().GetResult();

    private async Task<long> GroupAsync()
    {
        Vorticity.Aggregation query = _file.Scan<Row>().GroupBy(r => (r.Name, r.A, r.B, r.C, r.D)).Select(g => (g.Key.Item2, g.Key.Item3, g.Key.Item4, g.Key.Item5, g.Key.Item1, g.Count()));
        query.Plan.CoreLanes = 1;
        long rows = 0;
        await foreach (Columns<Counted> batch in query.As<Counted>())
        {
            foreach (long count in batch.Column<long>(5).Values)
            {
                rows += count;
            }
        }

        return rows;
    }
}
