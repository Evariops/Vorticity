// What the row of a column's least value costs found, as a scan asked for the row of its minimum does, a
// batch at a time.
//
// 65,536 random longs or ints, or doubles or floats, every row valid.
using System;

using BenchmarkDotNet.Attributes;

using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Compute;
using Vorticity.Types;

namespace Vorticity.Benchmarks.Audit;

/// <summary>The row of the least value.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public class AuditExtremesBenchmarks
{
    private const int Rows = 65_536;

    private CanonicalArena _arena = null!;
    private int _node;

    /// <summary>The values' width.</summary>
    [Params(4, 8)]
    public int Width { get; set; }

    /// <summary>Whether the values are floats rather than integers.</summary>
    [Params(false, true)]
    public bool Floats { get; set; }

    /// <summary>Builds the column.</summary>
    [GlobalSetup]
    public void Setup()
    {
        _arena = new CanonicalArena(64);
        VortexBuffer values = _arena.Allocate(Rows * Width, 64, out Span<byte> into);
        Random random = new Random(149);
        random.NextBytes(into);
        for (int i = 0; Floats && i < Rows; i++)
        {
            if (Width == 8)
            {
                System.Runtime.InteropServices.MemoryMarshal.Cast<byte, double>(into)[i] = random.NextDouble() - 0.5;
            }
            else
            {
                System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(into)[i] = (float)(random.NextDouble() - 0.5);
            }
        }

        PType ptype = Floats ? (Width == 8 ? PType.F64 : PType.F32) : Width == 8 ? PType.I64 : PType.I32;
        _node = _arena.AddPrimitive(new DTypeArena().Primitive(ptype, Nullability.NonNullable), Rows, Validity.NonNullable, ptype, values);
    }

    /// <summary>The least value's row, by row.</summary>
    [Benchmark(OperationsPerInvoke = Rows)]
    public int Least() => Extremes.TryFind(_arena, _node, default, listed: false, wantMin: true, out int row) ? row : -1;
}
