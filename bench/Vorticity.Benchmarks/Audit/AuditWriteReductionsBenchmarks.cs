// What the reductions of a Parquet write cost a value: a page of doubles' and floats' bounds in IEEE 754's total order with
// their NaNs counted, as its statistics take them; and DELTA_BINARY_PACKED's deltas, their least and each miniblock's
// width, with the packing, of a page of longs; and an ALP page of doubles, its vectors' extents and references. 8,192
// values. Run as it is (AVX-512 on Zen 4), under DOTNET_EnableAVX512=0 (AVX2) and under DOTNET_EnableAVX2=0 (128-bit
// vectors only, as ARM64 has).
using System;
using System.Runtime.InteropServices;

using BenchmarkDotNet.Attributes;

using Vorticity.Parquet.Encodings;
using Vorticity.Parquet.Writing;

namespace Vorticity.Benchmarks.Audit;

/// <summary>A write's reductions over a page.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public class AuditWriteReductionsBenchmarks
{
    private const int Count = 8_192;

    private readonly double[] _doubles = new double[Count];
    private readonly float[] _floats = new float[Count];
    private readonly long[] _longs = new long[Count];
    private readonly byte[] _encoded = new byte[(Count * 9) + 4_096];
    private readonly Alp.Scratch _scratch = new Alp.Scratch();

    /// <summary>Draws the values.</summary>
    [GlobalSetup]
    public void Setup()
    {
        Random random = new Random(283);
        long at = 1_700_000_000_000_000;
        for (int i = 0; i < Count; i++)
        {
            _doubles[i] = Math.Round(random.NextDouble() * 10_000, 2);
            _floats[i] = (float)_doubles[i];
            at += random.Next(2_000_000);
            _longs[i] = at;
        }
    }

    /// <summary>A page of doubles' bounds: a value.</summary>
    [Benchmark(OperationsPerInvoke = Count)]
    public long DoubleBounds() => ChunkStatistics.DoubleExtremes(MemoryMarshal.Cast<double, long>(_doubles), out long low, out _) + low;

    /// <summary>A page of floats' bounds: a value.</summary>
    [Benchmark(OperationsPerInvoke = Count)]
    public long FloatBounds() => ChunkStatistics.FloatExtremes(MemoryMarshal.Cast<float, int>(_floats), out int low, out _) + low;

    /// <summary>A page of longs as their deltas: a value.</summary>
    [Benchmark(OperationsPerInvoke = Count)]
    public int Deltas() => DeltaBinaryPacked.Encode64(_longs, _encoded);

    /// <summary>A page of doubles as ALP: a value.</summary>
    [Benchmark(OperationsPerInvoke = Count)]
    public int AlpDoubles() => Alp.Encode(_doubles, _encoded, _scratch);
}
