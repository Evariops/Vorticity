// What the pairs of an exact distinct count cost a row once they outgrow the caches: 4,194,304 pairs of 1,024 groups and
// 64-bit values, every pair new, added to an empty table that grows to hold them; then the same pairs added again, every
// one met before. A batch of 4,096 rows at a time, as a batch of a scan gives them.
using System;

using BenchmarkDotNet.Attributes;

using Vorticity.Aggregating;

namespace Vorticity.Benchmarks.Audit;

/// <summary>The pairs of a distinct count, many.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public class AuditDistinctPairsBenchmarks
{
    private const int Pairs = 1 << 22;
    private const int Groups = 1_024;
    private const int Batch = 4_096;

    private readonly int[] _groups = new int[Pairs];
    private readonly long[] _values = new long[Pairs];
    private readonly long[] _counts = new long[Groups];
    private DistinctPairs<long> _seen = null!;

    /// <summary>Draws the pairs, and fills a table with them once.</summary>
    [GlobalSetup]
    public void Setup()
    {
        Random random = new Random(97);
        for (int i = 0; i < Pairs; i++)
        {
            _groups[i] = random.Next(Groups);
            _values[i] = random.NextInt64();
        }

        _seen = new DistinctPairs<long>();
        _seen.EnsureGroups(Groups);
        Add(_seen);
    }

    /// <summary>Every pair new, into an empty table: a pair.</summary>
    [Benchmark(OperationsPerInvoke = Pairs)]
    public long New()
    {
        DistinctPairs<long> pairs = new DistinctPairs<long>();
        pairs.EnsureGroups(Groups);
        Add(pairs);
        long count = pairs.Count;
        pairs.Release();
        return count;
    }

    /// <summary>Every pair met before: a pair.</summary>
    [Benchmark(OperationsPerInvoke = Pairs)]
    public long Seen()
    {
        Add(_seen);
        return _seen.Count;
    }

    private void Add(DistinctPairs<long> pairs)
    {
        for (int start = 0; start < Pairs; start += Batch)
        {
            pairs.AddMany(_groups.AsSpan(start, Batch), _values.AsSpan(start, Batch), _counts);
        }
    }
}
