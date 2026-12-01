// What the dense kernels of a group-less aggregate cost a value: the sum of 8,192 32-bit integers, and the least and
// greatest of 8,192 doubles and of 8,192 64-bit integers.
using System;

using BenchmarkDotNet.Attributes;

using Vorticity.Aggregating;

namespace Vorticity.Benchmarks.Audit;

/// <summary>Sums and extremes of dense spans.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public class AuditDenseKernelsBenchmarks
{
    private const int Count = 8_192;

    private readonly int[] _ints = new int[Count];
    private readonly long[] _longs = new long[Count];
    private readonly double[] _doubles = new double[Count];

    /// <summary>Draws the values.</summary>
    [GlobalSetup]
    public void Setup()
    {
        Random random = new Random(71);
        for (int i = 0; i < Count; i++)
        {
            _ints[i] = random.Next();
            _longs[i] = random.NextInt64();
            _doubles[i] = random.NextDouble() - 0.5;
        }
    }

    /// <summary>The sum of the integers: a value.</summary>
    [Benchmark(OperationsPerInvoke = Count)]
    public Int128 SumInt32() => SumKernels.Signed<int>(_ints);

    /// <summary>The least and greatest double: a value.</summary>
    [Benchmark(OperationsPerInvoke = Count)]
    public double ExtremesDouble()
    {
        ExtremeKernels.TryMin<double>(_doubles, out double least);
        ExtremeKernels.TryMax<double>(_doubles, out double most);
        return least + most;
    }

    /// <summary>The least and greatest long: a value.</summary>
    [Benchmark(OperationsPerInvoke = Count)]
    public long ExtremesInt64()
    {
        ExtremeKernels.TryMin<long>(_longs, out long least);
        ExtremeKernels.TryMax<long>(_longs, out long most);
        return least ^ most;
    }
}
