// What a consumer pays a value to copy a batch's durations or UUIDs out of a column: 8,192 64-bit tick counts copied as
// TimeSpan, and 8,192 UUIDs of 16 bytes copied as Guid, their bytes in the order the format keeps them.
using System;
using System.Runtime.InteropServices;

using BenchmarkDotNet.Attributes;

using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Types;

namespace Vorticity.Benchmarks.Audit;

/// <summary>Durations and UUIDs copied out of a column.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public class AuditColumnCopyBenchmarks
{
    private const int Rows = 8_192;

    private readonly CanonicalArena _arena = new CanonicalArena();
    private readonly TimeSpan[] _spans = new TimeSpan[Rows];
    private readonly Guid[] _guids = new Guid[Rows];
    private int _ticks;
    private int _uuids;

    /// <summary>Fills the columns.</summary>
    [GlobalSetup]
    public void Setup()
    {
        DTypeArena types = new DTypeArena();
        Random random = new Random(97);
        VortexBuffer ticks = _arena.Allocate(Rows * sizeof(long), sizeof(long), out Span<byte> tickBytes);
        Span<long> values = MemoryMarshal.Cast<byte, long>(tickBytes);
        for (int i = 0; i < Rows; i++)
        {
            values[i] = random.NextInt64(0, TimeSpan.TicksPerDay * 365);
        }

        _ticks = _arena.AddPrimitive(types.Primitive(PType.I64, Nullability.NonNullable), Rows, Validity.NonNullable, PType.I64, ticks);
        VortexBuffer bytes = _arena.Allocate(Rows * 16, 16, out Span<byte> raw);
        random.NextBytes(raw);
        DType u8 = types.Primitive(PType.U8, Nullability.NonNullable);
        int elements = _arena.AddPrimitive(u8, Rows * 16, Validity.NonNullable, PType.U8, bytes);
        _uuids = _arena.AddFixedSizeList(types.FixedSizeList(u8, 16, Nullability.NonNullable), Rows, Validity.NonNullable, elements, 16);
    }

    /// <summary>The durations copied: a value.</summary>
    [Benchmark(OperationsPerInvoke = Rows)]
    public TimeSpan Spans()
    {
        Vorticity.ColumnData.CopySpans(_arena, _ticks, _spans);
        return _spans[Rows - 1];
    }

    /// <summary>The UUIDs copied: a value.</summary>
    [Benchmark(OperationsPerInvoke = Rows)]
    public Guid Guids()
    {
        Vorticity.ColumnData.CopyGuids(_arena, _uuids, _guids);
        return _guids[Rows - 1];
    }
}
