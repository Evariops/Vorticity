// What a consumer reading a number column row by row pays a value through the column's indexer: 65,536 longs, summed
// through Column<long>[i], and through Column<long?>[i] over a column with one row in ten null.
using System;
using System.Runtime.InteropServices;

using BenchmarkDotNet.Attributes;

using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Types;

namespace Vorticity.Benchmarks.Audit;

/// <summary>A number column read through its indexer.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public class AuditNumberColumnBenchmarks
{
    private const int Rows = 65_536;

    private readonly CanonicalArena _arena = new CanonicalArena();
    private int _plain;
    private int _nullable;

    /// <summary>Fills the columns.</summary>
    [GlobalSetup]
    public void Setup()
    {
        DTypeArena types = new DTypeArena();
        Random random = new Random(107);
        VortexBuffer values = _arena.Allocate(Rows * sizeof(long), 64, out Span<byte> bytes);
        Span<long> longs = MemoryMarshal.Cast<byte, long>(bytes);
        for (int i = 0; i < Rows; i++)
        {
            longs[i] = random.Next();
        }

        _plain = _arena.AddPrimitive(types.Primitive(PType.I64, Nullability.NonNullable), Rows, Validity.NonNullable, PType.I64, values);
        VortexBuffer bits = _arena.Allocate(Rows / 8, 8, out Span<byte> bitBytes);
        for (int i = 0; i < Rows; i++)
        {
            if (i % 10 != 0)
            {
                bitBytes[i >> 3] |= (byte)(1 << (i & 7));
            }
        }

        Validity validity = Validity.Bitmap(_arena.AddBool(types.Bool(Nullability.NonNullable), Rows, Validity.NonNullable, bits, 0));
        _nullable = _arena.AddPrimitive(types.Primitive(PType.I64, Nullability.Nullable), Rows, validity, PType.I64, values);
    }

    /// <summary>The longs summed through the indexer: a value.</summary>
    [Benchmark(OperationsPerInvoke = Rows)]
    public long Plain()
    {
        Column<long> column = new Column<long>(_arena, _plain, VortexType.Int64, null);
        long sum = 0;
        for (int i = 0; i < Rows; i++)
        {
            sum += column[i];
        }

        return sum;
    }

    /// <summary>The nullable longs summed through the indexer, a null as zero: a value.</summary>
    [Benchmark(OperationsPerInvoke = Rows)]
    public long Nullable()
    {
        Column<long?> column = new Column<long?>(_arena, _nullable, VortexType.Int64.Nullable, null);
        long sum = 0;
        for (int i = 0; i < Rows; i++)
        {
            sum += column[i] ?? 0;
        }

        return sum;
    }
}
