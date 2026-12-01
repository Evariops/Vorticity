// What a page's one-bit values cost as the RLE/bit-packing hybrid: a nullable column's definition levels, which its
// validity's bits are, or booleans. Each bit spread into a byte and the bytes planned and packed, or the bitmap planned
// a word at a time and its bytes copied into the packed runs.
//
// 8,192 values: one in ten clear (a validity), or half of them at random (booleans).
using System;

using BenchmarkDotNet.Attributes;

using Vorticity.Parquet.Encodings;

namespace Vorticity.Benchmarks.Audit;

/// <summary>One-bit values encoded as runs.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public class AuditBitLevelsBenchmarks
{
    private const int Count = 8_192;

    private readonly byte[] _bits = new byte[Count / 8];
    private readonly byte[] _bytes = new byte[Count];
    private readonly byte[] _into = new byte[RleHybridEncoder.MaxSize(Count, 1)];

    /// <summary>The share of clear bits, in percent.</summary>
    [Params(10, 50)]
    public int Clear { get; set; }

    /// <summary>Draws the bits.</summary>
    [GlobalSetup]
    public void Setup()
    {
        Random random = new Random(263);
        for (int i = 0; i < Count; i++)
        {
            if (random.Next(100) >= Clear)
            {
                _bits[i >> 3] |= (byte)(1 << (i & 7));
            }
        }
    }

    /// <summary>A byte a value, then planned and packed: a value.</summary>
    [Benchmark(Baseline = true, OperationsPerInvoke = Count)]
    public int Bytes()
    {
        BitPacking.Unpack8(_bits, 1, _bytes);
        return RleHybridEncoder.Size(_bytes, 1) + RleHybridEncoder.Encode(_bytes, 1, _into);
    }

    /// <summary>The bitmap planned and copied as it lies: a value.</summary>
    [Benchmark(OperationsPerInvoke = Count)]
    public int Bits() => RleHybridEncoder.SizeBits(_bits, 0, Count) + RleHybridEncoder.EncodeBits(_bits, 0, Count, _into);
}
