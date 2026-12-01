// What a filter of three comparisons costs a batch once its first conjunct has ruled most rows out: each next conjunct
// judged over the rows left open, which are counted first.
//
// A batch of 65,536 rows of three 64-bit columns drawn among 10,000; the first comparison keeps 1 % or 50 % of the rows,
// the two others half each.
using System;
using System.Runtime.InteropServices;

using BenchmarkDotNet.Attributes;

using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Compute;
using Vorticity.Expressions;
using Vorticity.Types;

namespace Vorticity.Benchmarks.Audit;

/// <summary>A conjunction of three comparisons over a batch.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public class AuditConjunctOpenBenchmarks
{
    private const int Rows = 65_536;

    private readonly byte[] _states = new byte[Rows];
    private CanonicalArena _arena = null!;
    private int _root;
    private FilterEvaluator _evaluator = null!;

    /// <summary>The share of rows the first comparison keeps, in percent.</summary>
    [Params(1, 50)]
    public int Kept { get; set; }

    /// <summary>Builds the batch and the evaluator, its conjuncts ordered by a few batches.</summary>
    [GlobalSetup]
    public void Setup()
    {
        Random random = new Random(191);
        _arena = new CanonicalArena(64);
        DTypeArena types = new DTypeArena();
        DType i64 = types.Primitive(PType.I64, Nullability.NonNullable);
        int[] columns = new int[3];
        for (int c = 0; c < columns.Length; c++)
        {
            VortexBuffer buffer = _arena.Allocate(Rows * sizeof(long), sizeof(long), out Span<byte> bytes);
            Span<long> values = MemoryMarshal.Cast<byte, long>(bytes);
            for (int i = 0; i < Rows; i++)
            {
                values[i] = random.Next(10_000);
            }

            columns[c] = _arena.AddPrimitive(i64, Rows, Validity.NonNullable, PType.I64, buffer);
        }

        DType schema = types.Struct(["a", "b", "c"], [i64, i64, i64], Nullability.NonNullable);
        _root = _arena.AddStruct(schema, Rows, Validity.NonNullable, columns);
        _evaluator = new FilterEvaluator(Expr.And(
            Expr.And(Expr.Lt(Expr.Field("a"), Expr.Literal(FilterLiteral.From(100L * Kept))),
            Expr.Lt(Expr.Field("b"), Expr.Literal(FilterLiteral.From(5_000L)))),
            Expr.Lt(Expr.Field("c"), Expr.Literal(FilterLiteral.From(5_000L)))));
        for (int warm = 0; warm < 8; warm++)
        {
            Filter();
        }

        Console.WriteLine($"// {Kept} %: {_states.AsSpan().Count(Trilean.True)} rows kept");
    }

    /// <summary>The batch's states, a row.</summary>
    [Benchmark(OperationsPerInvoke = Rows)]
    public byte Filter()
    {
        _evaluator.Evaluate(_arena, _root, Rows, _states);
        return _states[^1];
    }
}
