// What a hashed index pays to sort a bucket's pairs as it closes it: a stable radix sort of their hashes' low bits, eleven
// a pass, each block moved alongside its hash.
//
// A bucket of 262,144 or 4,194,304 pairs, hashes drawn at random; sorted by their low 44 bits (four passes) or 64 bits
// (six passes): the hashes a bucket of a few or of no top bits keeps.
using System;

using BenchmarkDotNet.Attributes;

using Vorticity.Compute;

namespace Vorticity.Benchmarks.Audit;

/// <summary>A bucket's pairs sorted by their hashes' low bits.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public class AuditRadixSortBenchmarks
{
    private ulong[] _hashes = [];
    private uint[] _blocks = [];
    private ulong[] _keys = [];
    private uint[] _values = [];
    private ulong[] _spareKeys = [];
    private uint[] _spareValues = [];
    private readonly int[] _counts = new int[RadixSort.Counts * 6];

    /// <summary>The bucket's pairs.</summary>
    [Params(262_144, 4_194_304)]
    public int Pairs { get; set; }

    /// <summary>The low bits sorted by.</summary>
    [Params(44, 64)]
    public int Bits { get; set; }

    /// <summary>Draws the pairs.</summary>
    [GlobalSetup]
    public void Setup()
    {
        Random random = new Random(193);
        _hashes = new ulong[Pairs];
        _blocks = new uint[Pairs];
        for (int i = 0; i < Pairs; i++)
        {
            _hashes[i] = (ulong)random.NextInt64() ^ ((ulong)random.Next() << 63);
            _blocks[i] = (uint)i;
        }

        _keys = new ulong[Pairs];
        _values = new uint[Pairs];
        _spareKeys = new ulong[Pairs];
        _spareValues = new uint[Pairs];
    }

    /// <summary>The pairs copied and sorted, a pair.</summary>
    [Benchmark]
    public bool Sort()
    {
        _hashes.CopyTo(_keys, 0);
        _blocks.CopyTo(_values, 0);
        return RadixSort.Sort<uint>(_keys, _values, _spareKeys, _spareValues, Bits, _counts);
    }
}
