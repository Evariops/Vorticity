// What a comparison costs a row of a float column against a literal the column's type holds exactly (0.5) and one it
// does not (0.1, a double between two floats), and of an int column against a literal past its range (5e9).
//
// 65,536 rows of float values in [0, 1) and of int values.
using System;
using System.Runtime.InteropServices;

using BenchmarkDotNet.Attributes;

using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Compute;
using Vorticity.Expressions;
using Vorticity.Types;

namespace Vorticity.Benchmarks.Audit;

/// <summary>Float and narrow integer columns against literals of a wider type.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public class AuditFloatLiteralBenchmarks
{
    private const int Rows = 65_536;

    private readonly byte[] _states = new byte[Rows];
    private CanonicalArena _arena = null!;
    private int _floats;
    private int _ints;

    /// <summary>Builds the columns.</summary>
    [GlobalSetup]
    public void Setup()
    {
        Random random = new Random(191);
        DTypeArena types = new DTypeArena();
        _arena = new CanonicalArena(64);
        VortexBuffer floats = _arena.Allocate(Rows * 4, 64, out Span<byte> f);
        VortexBuffer ints = _arena.Allocate(Rows * 4, 64, out Span<byte> i);
        Span<float> fs = MemoryMarshal.Cast<byte, float>(f);
        Span<int> its = MemoryMarshal.Cast<byte, int>(i);
        for (int row = 0; row < Rows; row++)
        {
            fs[row] = random.NextSingle();
            its[row] = random.Next();
        }

        _floats = _arena.AddPrimitive(types.Primitive(PType.F32, Nullability.NonNullable), Rows, Validity.NonNullable, PType.F32, floats);
        _ints = _arena.AddPrimitive(types.Primitive(PType.I32, Nullability.NonNullable), Rows, Validity.NonNullable, PType.I32, ints);
    }

    /// <summary>A float column greater than 0.5, which a float holds, by row.</summary>
    [Benchmark(OperationsPerInvoke = Rows)]
    public byte Held()
    {
        ComparisonKernels.Compare(_arena, _floats, ComparisonOp.Greater, FilterLiteral.From(0.5), _states);
        return _states[^1];
    }

    /// <summary>A float column greater than 0.1, which no float is, by row.</summary>
    [Benchmark(OperationsPerInvoke = Rows)]
    public byte Between()
    {
        ComparisonKernels.Compare(_arena, _floats, ComparisonOp.Greater, FilterLiteral.From(0.1), _states);
        return _states[^1];
    }

    /// <summary>An int column below 5e9, past its range, by row.</summary>
    [Benchmark(OperationsPerInvoke = Rows)]
    public byte Past()
    {
        ComparisonKernels.Compare(_arena, _ints, ComparisonOp.Less, FilterLiteral.From(5_000_000_000L), _states);
        return _states[^1];
    }
}
