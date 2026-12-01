// What a nested column's page pays its size statistics' level histogram: a count per level of the page's repetition or
// definition levels, a byte each. 8,192 levels of 2 or 4 values (a list's repetition and definition levels), runs of
// one level as a list's elements make them.
using System;
using System.Collections.Generic;

using BenchmarkDotNet.Attributes;

using Vorticity.Parquet.Writing;

namespace Vorticity.Benchmarks.Audit;

/// <summary>A page's levels counted by level.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public class AuditLevelHistogramBenchmarks
{
    private const int Count = 8_192;

    private readonly byte[] _levels = new byte[Count];
    private readonly List<long> _into = new List<long>(16);

    /// <summary>The levels a page counts.</summary>
    [Params(2, 4)]
    public int Levels { get; set; }

    /// <summary>Draws the levels: the top one mostly, in runs.</summary>
    [GlobalSetup]
    public void Setup()
    {
        Random random = new Random(293);
        for (int i = 0; i < Count; i++)
        {
            _levels[i] = (byte)(random.Next(4) == 0 ? random.Next(Levels) : Levels - 1);
        }
    }

    /// <summary>The page's histogram: a level.</summary>
    [Benchmark(OperationsPerInvoke = Count)]
    public int Histogram()
    {
        _into.Clear();
        SizeCollector.Histogram(_levels, Levels, _into);
        return _into.Count;
    }
}
