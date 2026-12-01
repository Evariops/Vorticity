// What an aggregate pays to read a batch of fixed-width values in its storage type: 8,192 UUIDs, their bytes read as
// 128-bit integers in the order of the bytes; and 8,192 decimals stored in 64 or 32 bits, widened to 128.
using System;
using System.Runtime.InteropServices;

using BenchmarkDotNet.Attributes;

using Vorticity.Aggregating;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Types;
using Vorticity.Types.Numerics;

namespace Vorticity.Benchmarks.Audit;

/// <summary>Fixed-width values read in an aggregate's storage type.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public class AuditFixedWidenBenchmarks
{
    private const int Rows = 8_192;

    private readonly CanonicalArena _arena = new CanonicalArena();
    private int _node;
    private ScratchBlock<UInt128> _uuids;
    private ScratchBlock<Int128> _decimals;

    /// <summary>The column read.</summary>
    [Params("uuid", "dec64", "dec32")]
    public string Kind { get; set; } = "uuid";

    /// <summary>Fills the column.</summary>
    [GlobalSetup]
    public void Setup()
    {
        DTypeArena types = new DTypeArena();
        Random random = new Random(43);
        if (Kind == "uuid")
        {
            VortexBuffer bytes = _arena.Allocate(Rows * 16, 16, out Span<byte> raw);
            random.NextBytes(raw);
            DType u8 = types.Primitive(PType.U8, Nullability.NonNullable);
            int elements = _arena.AddPrimitive(u8, Rows * 16, Validity.NonNullable, PType.U8, bytes);
            _node = _arena.AddFixedSizeList(types.FixedSizeList(u8, 16, Nullability.NonNullable), Rows, Validity.NonNullable, elements, 16);
            return;
        }

        bool wide = Kind == "dec64";
        VortexBuffer values = _arena.Allocate(Rows * (wide ? 8 : 4), 8, out Span<byte> held);
        if (wide)
        {
            Span<long> longs = MemoryMarshal.Cast<byte, long>(held);
            for (int i = 0; i < Rows; i++)
            {
                longs[i] = random.NextInt64(-1_000_000_000_000, 1_000_000_000_000);
            }
        }
        else
        {
            Span<int> ints = MemoryMarshal.Cast<byte, int>(held);
            for (int i = 0; i < Rows; i++)
            {
                ints[i] = random.Next(int.MinValue, int.MaxValue);
            }
        }

        byte precision = wide ? (byte)18 : (byte)9;
        _node = _arena.AddDecimal(types.Decimal(precision, 2, Nullability.NonNullable), Rows, Validity.NonNullable,
            wide ? DecimalStorageType.I64 : DecimalStorageType.I32, precision, 2, values);
    }

    /// <summary>The batch's values read: a value.</summary>
    [Benchmark(OperationsPerInvoke = Rows)]
    public long Read() => Kind == "uuid"
        ? (long)FixedReader.Values(_arena, _node, StorageKind.Uuid, ref _uuids, out _)[Rows - 1]
        : (long)FixedReader.Values(_arena, _node, StorageKind.Decimal, ref _decimals, out _)[Rows - 1];
}
