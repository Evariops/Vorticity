// What packing and unpacking costs a value at a width: DELTA_BINARY_PACKED's miniblocks, packed as a write encodes
// them and unpacked as a read decodes them, 32-bit values (INT32 deltas, a byte array's lengths) and 64-bit ones (INT64
// deltas, timestamps), the read's 64-bit unpack with its running sum. 4,096 values of random bits at the width.
using System;

using BenchmarkDotNet.Attributes;

using Vorticity.Parquet.Encodings;

namespace Vorticity.Benchmarks.Audit;

/// <summary>Values packed and unpacked at a width.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public class AuditBitPackingBenchmarks
{
    private const int Count = 4_096;

    private readonly uint[] _narrow = new uint[Count];
    private readonly ulong[] _wide = new ulong[Count];
    private readonly ulong[] _unpacked = new ulong[Count];
    private readonly long[] _sums = new long[Count];
    private byte[] _packed32 = [];
    private byte[] _packed64 = [];

    /// <summary>The bits a value takes.</summary>
    [Params(7, 13, 21, 31, 47)]
    public int Width { get; set; }

    /// <summary>Draws the values and packs them.</summary>
    [GlobalSetup]
    public void Setup()
    {
        Random random = new Random(277);
        for (int i = 0; i < Count; i++)
        {
            _narrow[i] = (uint)random.NextInt64(1L << Math.Min(Width, 32));
            _wide[i] = (ulong)random.NextInt64(1L << Width);
        }

        _packed32 = new byte[BitPacking.PackedBytes(Count, Math.Min(Width, 32)) + 8];
        _packed64 = new byte[BitPacking.PackedBytes(Count, Width) + 8];
        BitPacking.Pack32(_narrow, Math.Min(Width, 32), _packed32);
        BitPacking.Pack64(_wide, Width, _packed64);
    }

    /// <summary>32-bit values packed: a value.</summary>
    [Benchmark(OperationsPerInvoke = Count)]
    public byte Pack32()
    {
        BitPacking.Pack32(_narrow, Math.Min(Width, 32), _packed32);
        return _packed32[Count / 2];
    }

    /// <summary>64-bit values packed: a value.</summary>
    [Benchmark(OperationsPerInvoke = Count)]
    public byte Pack64()
    {
        BitPacking.Pack64(_wide, Width, _packed64);
        return _packed64[Count / 2];
    }

    /// <summary>64-bit values unpacked: a value.</summary>
    [Benchmark(OperationsPerInvoke = Count)]
    public ulong Unpack64()
    {
        BitPacking.Unpack64(_packed64, Width, _unpacked);
        return _unpacked[Count / 2];
    }

    /// <summary>64-bit deltas unpacked, then summed: a value.</summary>
    [Benchmark(OperationsPerInvoke = Count)]
    public ulong UnpackSum64()
    {
        BitPacking.Unpack64(_packed64, Width, _unpacked);
        return DeltaBinaryPacked.RunningSums(_unpacked, 3, 0, _sums);
    }
}
