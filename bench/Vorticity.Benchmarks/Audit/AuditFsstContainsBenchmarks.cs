// What a substring costs answered on an FSST column's codes: the automaton of the pattern built over each chunk's
// symbol table, then each row walked a code a step. A pattern of 6 bytes and one of 24, which no row holds, in chunks
// of 1,024 rows and of 8,192.
//
// 262,144 rows of 200 URL paths of 20 to 60 bytes, written as FSST.
using System;

using BenchmarkDotNet.Attributes;

using Vorticity.Compute;
using Vorticity.Expressions;

namespace Vorticity.Benchmarks.Audit;

/// <summary>A substring over FSST codes.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public partial class AuditFsstContainsBenchmarks
{
    private const int Rows = 1 << 18;

    private AuditChunks _chunks = null!;
    private EncodedPredicate _predicate = null!;
    private readonly ulong[] _truth = new ulong[1 << 14];
    private readonly ulong[] _known = new ulong[1 << 14];

    /// <summary>The rows of a chunk.</summary>
    [Params(1_024, 8_192)]
    public int ChunkRows { get; set; }

    /// <summary>The pattern's length.</summary>
    [Params(6, 24)]
    public int PatternBytes { get; set; }

    /// <summary>A path.</summary>
    [VortexRecord]
    public partial record struct Path(string Value);

    /// <summary>Writes the column and reads its chunks.</summary>
    [GlobalSetup]
    public void Setup()
    {
        Random random = new Random(1013);
        string[] paths = new string[200];
        for (int i = 0; i < paths.Length; i++)
        {
            paths[i] = $"/api/v{i % 3}/tenants/{random.Next(1000):D4}/" + new string((char)('a' + (i % 26)), random.Next(4, 40));
        }

        Path[] rows = new Path[Rows];
        for (int i = 0; i < Rows; i++)
        {
            rows[i] = new Path(paths[random.Next(paths.Length)]);
        }

        _chunks = AuditChunks.Write(rows, "Value", EncodingHint.Fsst, rowBlockSize: ChunkRows);
        string pattern = PatternBytes == 6 ? "zq/ten" : "/tenants/9999/qqqqqqqqqqq";
        _predicate = EncodedPredicate.Contains(FilterLiteral.From(pattern[..PatternBytes]));
        Console.WriteLine($"// {_chunks.Count} chunks, {_chunks.Encodings}; answered {Contains()}");
    }

    /// <summary>Closes the file.</summary>
    [GlobalCleanup]
    public void Cleanup() => _chunks.Dispose();

    /// <summary>The substring over every chunk, by row.</summary>
    [Benchmark(OperationsPerInvoke = Rows)]
    public long Contains() => _chunks.Evaluate(_predicate, _truth, _known);
}
