// What an ORDER BY of a result without a limit costs a row: the rows held, their positions sorted by the order's columns, the rows
// read back in that order. 1,048,576 rows from memory, sorted by a 64-bit integer, by a double, or by a nullable 32-bit
// integer descending, or rows of a text and an integer by the integer; each row's id, or name, is read.
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using BenchmarkDotNet.Attributes;

using Vorticity.IO;
using Vorticity.Scanning;

namespace Vorticity.Benchmarks.Audit;

/// <summary>Rows sorted without a limit.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public partial class AuditRowSortBenchmarks
{
    private const int Rows = 1 << 20;

    private VortexFile _file = null!;

    /// <summary>The column sorted by.</summary>
    [Params("long", "double", "int?", "text")]
    public string By { get; set; } = "long";

    /// <summary>A row.</summary>
    [VortexRecord]
    public partial record struct Item(long Id, long Value, double Score, int? Code, string Name);

    /// <summary>A row's id and value, as a result projects them.</summary>
    [VortexRecord]
    public partial record struct ByValue(long Id, long Value);

    /// <summary>A row's id and score.</summary>
    [VortexRecord]
    public partial record struct ByScore(long Id, double Score);

    /// <summary>A row's id and code.</summary>
    [VortexRecord]
    public partial record struct ByCode(long Id, int? Code);

    /// <summary>A row's name and value.</summary>
    [VortexRecord]
    public partial record struct ByName(string Name, long Value);

    /// <summary>Writes the file and opens it from memory.</summary>
    [GlobalSetup]
    public void Setup()
    {
        string path = Path.Combine(Path.GetTempPath(), $"vorticity-audit-rowsort-{Guid.NewGuid():N}.vortex");
        try
        {
            WriteAsync(path).GetAwaiter().GetResult();
            _file = VortexFile.OpenAsync(new MemorySegmentSource(System.IO.File.ReadAllBytes(path)), VortexOpenOptions.Default).AsTask().GetAwaiter().GetResult();
        }
        finally
        {
            System.IO.File.Delete(path);
        }

        Console.WriteLine($"// {Sort()} rows read");
    }

    private static async Task WriteAsync(string path)
    {
        Item[] rows = new Item[Rows];
        Random random = new Random(379);
        for (int i = 0; i < Rows; i++)
        {
            rows[i] = new Item(i, random.NextInt64(), random.NextDouble(), random.Next(10) == 0 ? null : random.Next(), $"row-{random.Next():D10}-{i:D8}");
        }

        await using VortexFileWriter writer = VortexSession.Default.CreateWriter<Item>(path);
        await writer.WriteAsync<Item>(rows, CancellationToken.None).ConfigureAwait(false);
        await writer.CompleteAsync(CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>Closes the file.</summary>
    [GlobalCleanup]
    public void Cleanup() => _file.DisposeAsync().AsTask().GetAwaiter().GetResult();

    /// <summary>Every row, in the order: a row.</summary>
    [Benchmark(OperationsPerInvoke = Rows)]
    public long Sort() => ReadAsync().GetAwaiter().GetResult();

    private async Task<long> ReadAsync()
    {
        Scan<Item> scan = _file.Scan<Item>();
        return By switch
        {
            "long" => await IdsAsync(scan.Select(r => (r.Id, r.Value)).As<ByValue>().OrderBy(r => r.Value), static r => r.Id).ConfigureAwait(false),
            "double" => await IdsAsync(scan.Select(r => (r.Id, r.Score)).As<ByScore>().OrderBy(r => r.Score), static r => r.Id).ConfigureAwait(false),
            "text" => await IdsAsync(scan.Select(r => (r.Name, r.Value)).As<ByName>().OrderBy(r => r.Value), static r => r.Name.Length).ConfigureAwait(false),
            _ => await IdsAsync(scan.Select(r => (r.Id, r.Code)).As<ByCode>().OrderByDescending(r => r.Code), static r => r.Id).ConfigureAwait(false),
        };
    }

    private static async Task<long> IdsAsync<TRecord>(Scan<TRecord> sorted, Func<TRecord, long> id)
        where TRecord : IVortexRecord<TRecord>
    {
        long read = 0;
        await foreach (TRecord row in sorted.ToRecordsAsync(CancellationToken.None).ConfigureAwait(false))
        {
            read += id(row) & 1;
        }

        return read;
    }
}
