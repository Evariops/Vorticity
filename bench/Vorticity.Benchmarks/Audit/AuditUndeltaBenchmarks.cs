// What the per-lane prefix sum of fastlanes.delta costs a value, whole blocks of 1,024 values of 8 to 64 bits read
// back in row order. Run as it is and under DOTNET_EnableAVX512=0 (AVX2) and DOTNET_EnableAVX2=0 (SSE).
//
// 64 blocks, 65,536 values, random bases and deltas.
using System;

using BenchmarkDotNet.Attributes;

using Vorticity.Arrays.Decoders.Compressed;

namespace Vorticity.Benchmarks.Audit;

/// <summary>The delta decode of whole blocks, by width.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public class AuditUndeltaBenchmarks
{
    private const int Values = 1 << 16;

    private byte[] _bases = null!;
    private byte[] _deltas = null!;
    private byte[] _output = null!;
    private int _lanes;

    /// <summary>The values' width in bytes.</summary>
    [Params(1, 2, 4, 8)]
    public int Width { get; set; }

    /// <summary>Draws the bases and the deltas.</summary>
    [GlobalSetup]
    public void Setup()
    {
        Random random = new Random(197);
        _lanes = 1024 / (Width * 8);
        _bases = new byte[Values / 1024 * _lanes * Width];
        _deltas = new byte[Values * Width];
        _output = new byte[Values * Width];
        random.NextBytes(_bases);
        random.NextBytes(_deltas);
    }

    /// <summary>Every block summed into the output, by value.</summary>
    [Benchmark(OperationsPerInvoke = Values)]
    public byte Undelta()
    {
        DeltaDecoder.Undelta(_bases, _deltas, _output, Width, _lanes, 0, Values);
        return _output[^1];
    }

    /// <summary>As <see cref="Undelta"/>, the output zeroed first, as a block allocated cleared is, by value.</summary>
    [Benchmark(OperationsPerInvoke = Values)]
    public byte Cleared()
    {
        _output.AsSpan().Clear();
        DeltaDecoder.Undelta(_bases, _deltas, _output, Width, _lanes, 0, Values);
        return _output[^1];
    }
}
