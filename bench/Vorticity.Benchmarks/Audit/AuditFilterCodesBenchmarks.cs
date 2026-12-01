// What keeping a selection's rows of a dictionary column costs when the selection comes as row indices: the codes of the
// rows kept taken, a row at a time.
//
// 65,536 rows of 32-bit codes into 256 longs, one row in three kept, by their indices.
using System;
using System.Runtime.InteropServices;

using BenchmarkDotNet.Attributes;

using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Compute;
using Vorticity.Types;

namespace Vorticity.Benchmarks.Audit;

/// <summary>A dictionary column's rows kept by their indices.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public class AuditFilterCodesBenchmarks
{
    private const int Rows = 65_536;

    private readonly CanonicalArena _arena = new CanonicalArena();
    private readonly uint[] _codes = new uint[Rows];
    private int[] _indices = [];
    private DType _type;

    /// <summary>Draws the codes and the indices.</summary>
    [GlobalSetup]
    public void Setup()
    {
        Random random = new Random(233);
        _type = new DTypeArena().Primitive(PType.I64, Nullability.NonNullable);
        for (int row = 0; row < Rows; row++)
        {
            _codes[row] = (uint)random.Next(256);
        }

        _indices = new int[Rows / 3];
        for (int i = 0; i < _indices.Length; i++)
        {
            _indices[i] = i * 3;
        }
    }

    /// <summary>The column built in the reset arena, its codes copied in, then its rows kept: a row kept.</summary>
    [Benchmark(OperationsPerInvoke = Rows / 3)]
    public int Keep()
    {
        _arena.ResetKeepingBlocks();
        VortexBuffer values = _arena.Allocate(256 * sizeof(long), sizeof(long), out Span<byte> valueBytes);
        valueBytes.Clear();
        int valuesNode = _arena.AddPrimitive(_type, 256, Validity.NonNullable, PType.I64, values);
        VortexBuffer codes = _arena.Allocate(Rows * sizeof(uint), sizeof(uint), out Span<byte> codeBytes);
        MemoryMarshal.AsBytes(_codes.AsSpan()).CopyTo(codeBytes);
        int node = _arena.AddDictionary(_type, Rows, Validity.NonNullable, codes, valuesNode);
        return CanonicalFilter.Apply(_arena, node, _indices);
    }
}
