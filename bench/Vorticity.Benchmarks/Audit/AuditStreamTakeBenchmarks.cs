// What a stream read under a take pays a batch: the batch's rows the take does not ask for left out, their filter states
// set false. A batch of 8,192 rows, one row in sixteen taken or one in two.
using System;
using System.Linq;

using BenchmarkDotNet.Attributes;

namespace Vorticity.Benchmarks.Audit;

/// <summary>A batch's untaken rows left out.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public class AuditStreamTakeBenchmarks
{
    private const int Rows = 8_192;
    private const long Start = 1_000_000;

    private readonly byte[] _states = new byte[Rows];
    private long[] _taken = [];

    /// <summary>One row in this many taken.</summary>
    [Params(2, 16)]
    public int Every { get; set; }

    /// <summary>Draws the take.</summary>
    [GlobalSetup]
    public void Setup()
    {
        Random random = new Random(359);
        _taken = Enumerable.Range(0, Rows).Where(_ => random.Next(Every) == 0).Select(row => Start + row).ToArray();
    }

    /// <summary>The batch's states, every row selected, then the untaken left out.</summary>
    [Benchmark]
    public int LeaveOut()
    {
        _states.AsSpan().Fill(1);
        StreamScanSource.LeaveOutUntaken(_states, _taken, Start);
        return _states[Rows / 2];
    }
}
