// What a split read under a take pays to turn the take's rows inside the split into the split's own indices: the rows
// found, rebased to the split's start and narrowed to 32 bits, then moved into the file's row space. A take of 1 row
// in 4 over 1,048,576 rows, a split of 65,536.
using System;
using System.Linq;

using BenchmarkDotNet.Attributes;

using Vorticity.Scanning;

namespace Vorticity.Benchmarks.Audit;

/// <summary>A take's rows inside a split, as the split's indices.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public class AuditLocalIndicesBenchmarks
{
    private RowSelection _take = null!;
    private readonly int[] _into = new int[65_536];

    /// <summary>Draws the take.</summary>
    [GlobalSetup]
    public void Setup()
    {
        Random random = new Random(349);
        long[] take = Enumerable.Range(0, 1 << 20).Where(_ => random.Next(4) == 0).Select(row => (long)row).ToArray();
        _take = RowSelection.Create(take, 1 << 20);
    }

    /// <summary>The split's indices.</summary>
    [Benchmark]
    public int Indices() => _take.LocalIndices(new RowRange(327_680, 393_216), _into);

    /// <summary>The split's indices moved into the file's row space, as a split read under a take moves them.</summary>
    [Benchmark]
    public long FileSpace() => SplitExecution.FileSpace(_into, 16_384, new RowRange(327_680, 393_216));
}
