// What a writer pays to count a block's runs before it weighs run-end: each boundary between two values found and noted,
// the count given up past a quarter of the rows.
//
// 65,536 64-bit or 32-bit values: drawn at random (no run, the count given up at the ceiling), or in runs of 64.
using System;
using System.Runtime.InteropServices;

using BenchmarkDotNet.Attributes;

using Vorticity.Writing;

namespace Vorticity.Benchmarks.Audit;

/// <summary>A block's runs counted.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public class AuditTypedRunsBenchmarks
{
    private const int Rows = 65_536;
    private const int Ceiling = Rows / 4;

    private readonly byte[] _longs = new byte[Rows * 8];
    private readonly byte[] _ints = new byte[Rows * 4];
    private readonly int[] _starts = new int[Ceiling + 1];
    private readonly int[] _ends = new int[Ceiling + 1];

    /// <summary>The rows of a run: 1 for values drawn at random, 64 for runs.</summary>
    [Params(1, 64)]
    public int Run { get; set; }

    /// <summary>Draws the values.</summary>
    [GlobalSetup]
    public void Setup()
    {
        Random random = new Random(199);
        Span<long> longs = MemoryMarshal.Cast<byte, long>(_longs.AsSpan());
        Span<int> ints = MemoryMarshal.Cast<byte, int>(_ints.AsSpan());
        long value = 0;
        for (int i = 0; i < Rows; i++)
        {
            value = i % Run == 0 ? random.NextInt64() : value;
            longs[i] = value;
            ints[i] = (int)value;
        }

        Console.WriteLine($"// runs of {Run}: {Longs()} and {Ints()} runs");
    }

    /// <summary>The runs of 65,536 longs, a value.</summary>
    [Benchmark(OperationsPerInvoke = Rows)]
    public int Longs() => ColumnCompressor.TypedRuns<ulong>(_longs, Rows, Ceiling, _starts, _ends);

    /// <summary>The runs of 65,536 ints, a value.</summary>
    [Benchmark(OperationsPerInvoke = Rows)]
    public int Ints() => ColumnCompressor.TypedRuns<uint>(_ints, Rows, Ceiling, _starts, _ends);
}
