// What an IN of a few members costs over packed values: each block of 1,024 values unpacked, then compared with each
// member a vector of rows at a time. 65,536 rows of 12-bit values packed in 16-bit lanes, 4 or 12 members. Run as it is
// (AVX-512 on Zen 4) and under DOTNET_EnableAVX512=0 (AVX2).
using System;

using BenchmarkDotNet.Attributes;

using Vorticity.Arrays.Decoders.Compressed;

namespace Vorticity.Benchmarks.Audit;

/// <summary>A few members sought in packed values.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public class AuditPackedAnyOfBenchmarks
{
    private const int Blocks = 64;
    private const int BitWidth = 12;

    private ushort[] _packed = [];
    private ushort[] _members = [];
    private ulong[] _words = [];

    /// <summary>The members sought.</summary>
    [Params(4, 12)]
    public int Members { get; set; }

    /// <summary>Packs the values and draws the members.</summary>
    [GlobalSetup]
    public void Setup()
    {
        Random random = new Random(229);
        int wordsPerBlock = FastLanes.BlockSize / 16 * BitWidth;
        _packed = new ushort[Blocks * wordsPerBlock];
        ushort[] block = new ushort[FastLanes.BlockSize];
        for (int b = 0; b < Blocks; b++)
        {
            for (int i = 0; i < block.Length; i++)
            {
                block[i] = (ushort)random.Next(1 << BitWidth);
            }

            FastLanes.PackBlock<ushort>(block, BitWidth, _packed.AsSpan(b * wordsPerBlock, wordsPerBlock));
        }

        _members = new ushort[Members];
        for (int m = 0; m < Members; m++)
        {
            _members[m] = (ushort)(m * 331 % (1 << BitWidth));
        }

        _words = new ulong[Blocks * FastLanes.BlockSize / 64];
    }

    /// <summary>The values that are members, a bit a row.</summary>
    [Benchmark(OperationsPerInvoke = Blocks * FastLanes.BlockSize)]
    public ulong AnyOf()
    {
        FastLanes.AnyOf<ushort>(_packed, BitWidth, _members, _words, Blocks);
        return _words[Blocks / 2];
    }
}
