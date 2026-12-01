// What a terminal count under a take pays once an index covers the filter exactly: the cover's rows, a batch of them in
// file order, counted among the take's rows. 8,192 cover rows and a take of 65,536 rows, both over 1,048,576 rows.
using System;
using System.Linq;

using BenchmarkDotNet.Attributes;

using Vorticity.Scanning;

namespace Vorticity.Benchmarks.Audit;

/// <summary>An exact cover's rows counted among a take's.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public class AuditTakeAmongBenchmarks
{
    private const long FileRows = 1 << 20;

    private RowSelection _take = null!;
    private long[] _cover = [];

    /// <summary>Draws the take and the cover.</summary>
    [GlobalSetup]
    public void Setup()
    {
        Random random = new Random(337);
        long[] take = Enumerable.Range(0, 65_536).Select(_ => random.NextInt64(FileRows)).Distinct().Order().ToArray();
        _take = RowSelection.Create(take, FileRows);
        _cover = Enumerable.Range(0, 8_192).Select(_ => random.NextInt64(FileRows)).Distinct().Order().ToArray();
        Console.WriteLine($"// {Count()} of {_cover.Length} cover rows taken");
    }

    /// <summary>The cover's rows that the take holds.</summary>
    [Benchmark]
    public long Count() => _take.CountAmong(_cover);
}
