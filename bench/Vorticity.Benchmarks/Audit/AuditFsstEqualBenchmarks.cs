// What an equality costs answered on an FSST column's codes, a row at a time: the codes' offsets read, the length
// compared, and the codes when the length matches. A column without nulls and one with a null in ten.
//
// 262,144 rows of 200 URL paths of 20 to 60 bytes, written as FSST in chunks of 8,192 rows; the literal is one of them.
using System;

using BenchmarkDotNet.Attributes;

using Vorticity.Compute;
using Vorticity.Expressions;

namespace Vorticity.Benchmarks.Audit;

/// <summary>An equality over FSST codes.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public partial class AuditFsstEqualBenchmarks
{
    private const int Rows = 1 << 18;

    private AuditChunks _chunks = null!;
    private EncodedPredicate _predicate = null!;
    private readonly ulong[] _truth = new ulong[1 << 14];
    private readonly ulong[] _known = new ulong[1 << 14];

    /// <summary>Whether a row in ten is null.</summary>
    [Params(false, true)]
    public bool Nulls { get; set; }

    /// <summary>A path.</summary>
    [VortexRecord]
    public partial record struct Path(string? Value);

    /// <summary>Writes the column and reads its chunks.</summary>
    [GlobalSetup]
    public void Setup()
    {
        Random random = new Random(1009);
        string[] paths = new string[200];
        for (int i = 0; i < paths.Length; i++)
        {
            paths[i] = $"/api/v{i % 3}/tenants/{random.Next(1000):D4}/" + new string((char)('a' + (i % 26)), random.Next(4, 40));
        }

        Path[] rows = new Path[Rows];
        for (int i = 0; i < Rows; i++)
        {
            rows[i] = new Path(Nulls && random.Next(10) == 0 ? null : paths[random.Next(paths.Length)]);
        }

        _chunks = AuditChunks.Write(rows, "Value", EncodingHint.Fsst, rowBlockSize: 8_192);
        _predicate = EncodedPredicate.Compare(ComparisonOp.Equal, FilterLiteral.From(paths[17]));
        Console.WriteLine($"// {_chunks.Count} chunks, {_chunks.Encodings}; answered {Equal()}");
    }

    /// <summary>Closes the file.</summary>
    [GlobalCleanup]
    public void Cleanup() => _chunks.Dispose();

    /// <summary>The equality over every chunk, by row.</summary>
    [Benchmark(OperationsPerInvoke = Rows)]
    public long Equal() => _chunks.Evaluate(_predicate, _truth, _known);
}
