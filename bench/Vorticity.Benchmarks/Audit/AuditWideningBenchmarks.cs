// What widening a batch's numbers costs a value: 8,192 values of a column read as 64-bit integers by an aggregate over an
// order (32-bit, 16-bit and 8-bit integers), or as doubles (floats), the batch read anew each time; and 8,192 floats
// summed exactly, through doubles.
using System;
using System.Runtime.InteropServices;

using BenchmarkDotNet.Attributes;

using Vorticity.Aggregating;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Types;

namespace Vorticity.Benchmarks.Audit;

/// <summary>Numbers widened a batch at a time.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public class AuditWideningBenchmarks
{
    private const int Rows = 8_192;

    private readonly CanonicalArena _arena = new CanonicalArena();
    private readonly float[] _floats = new float[Rows];
    private int _node;
    private PType _type;
    private long _batch;
    private WideColumn<long> _longs;
    private WideColumn<double> _doubles;

    /// <summary>The column's type.</summary>
    [Params("i32", "i16", "u8", "f32")]
    public string Type { get; set; } = "i32";

    /// <summary>Fills the column.</summary>
    [GlobalSetup]
    public void Setup()
    {
        _type = Type switch { "i32" => PType.I32, "i16" => PType.I16, "u8" => PType.U8, _ => PType.F32 };
        int width = _type switch { PType.I32 or PType.F32 => 4, PType.I16 => 2, _ => 1 };
        Random random = new Random(41);
        VortexBuffer buffer = _arena.Allocate(Rows * width, 8, out Span<byte> bytes);
        random.NextBytes(bytes);
        if (_type == PType.F32)
        {
            Span<float> floats = MemoryMarshal.Cast<byte, float>(bytes);
            for (int i = 0; i < Rows; i++)
            {
                floats[i] = (float)(random.NextDouble() * 1000);
            }
        }

        for (int i = 0; i < Rows; i++)
        {
            _floats[i] = (float)(random.NextDouble() * 1000);
        }

        _node = _arena.AddPrimitive(new DTypeArena().Primitive(_type, Nullability.NonNullable), Rows, Validity.NonNullable, _type, buffer);
    }

    /// <summary>The batch's values widened: a value.</summary>
    [Benchmark(OperationsPerInvoke = Rows)]
    public double Widen()
    {
        _batch++;
        return _type == PType.F32
            ? _doubles.Of(_arena, _batch, _node, _type, out _)[Rows - 1]
            : _longs.Of(_arena, _batch, _node, _type, out _)[Rows - 1];
    }

    /// <summary>Floats summed exactly: a value.</summary>
    [Benchmark(OperationsPerInvoke = Rows)]
    public double FloatSum()
    {
        IndexedFloatSum<float> sum = default;
        IndexedSum state = sum.Seed();
        sum.AddSpan(ref state, _floats);
        return state.Value;
    }
}
