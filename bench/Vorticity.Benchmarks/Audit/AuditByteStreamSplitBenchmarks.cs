// What BYTE_STREAM_SPLIT costs a value: a page's streams gathered back into values as a read decodes them, and values
// split into streams as a write encodes them. 32,768 values of 2, 4 and 8 bytes (halves, floats, doubles), and of 5 and 16
// bytes (fixed-length decimals). Run as it is (AVX-512 on Zen 4), under DOTNET_EnableAVX512=0 (AVX2) and under
// DOTNET_EnableAVX2=0 (SSE).
using System;

using BenchmarkDotNet.Attributes;

using Vorticity.Parquet.Encodings;

namespace Vorticity.Benchmarks.Audit;

/// <summary>Values gathered from and split into byte streams.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public class AuditByteStreamSplitBenchmarks
{
    private const int Values = 32_768;

    private byte[] _values = [];
    private byte[] _streams = [];
    private byte[] _into = [];

    /// <summary>The bytes of a value.</summary>
    [Params(2, 4, 8, 5, 16)]
    public int Width { get; set; }

    /// <summary>Draws the values and splits them.</summary>
    [GlobalSetup]
    public void Setup()
    {
        Random random = new Random(239);
        _values = new byte[Values * Width];
        random.NextBytes(_values);
        _streams = new byte[_values.Length];
        _into = new byte[_values.Length];
        ByteStreamSplit.Encode(_values, Width, _streams);
    }

    /// <summary>The streams gathered into values: a value.</summary>
    [Benchmark(OperationsPerInvoke = Values)]
    public byte Decode()
    {
        ByteStreamSplit.Decode(_streams, Width, _into);
        return _into[Values / 2];
    }

    /// <summary>The values split into streams: a value.</summary>
    [Benchmark(OperationsPerInvoke = Values)]
    public byte Encode()
    {
        ByteStreamSplit.Encode(_values, Width, _into);
        return _into[Values / 2];
    }
}
