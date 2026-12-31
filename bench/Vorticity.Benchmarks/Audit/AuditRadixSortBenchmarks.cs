// What a stable sort of positions by keys of 64 bits costs a position: 1,048,576 positions, their keys random over every byte
// or over the low three bytes only, sorted a pass a byte that differs. The positions are set back to their first order
// before each sort, on both sides of a comparison.
using System;
using System.Threading;

using BenchmarkDotNet.Attributes;

using Vorticity.Aggregating;
using Vorticity.Buffers;

namespace Vorticity.Benchmarks.Audit;

/// <summary>Positions sorted by radix over keys of 64 bits.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public class AuditRadixSortBenchmarks
{
    private const int Count = 1 << 20;

    private Block<long> _values;
    private Block<int> _positions;
    private ColumnOrder[] _orders = [];

    /// <summary>The bytes the keys differ in.</summary>
    [Params(3, 8)]
    public int Bytes { get; set; } = 8;

    /// <summary>Draws the keys.</summary>
    [GlobalSetup]
    public void Setup()
    {
        Random random = new Random(613);
        _values = Blocks.Allocate<long>(Count);
        for (int i = 0; i < Count; i++)
        {
            long value = random.NextInt64();
            _values[i] = Bytes == 8 ? value : value & 0xFF_FFFF;
        }

        _positions = Blocks.Allocate<int>(Count);
        _orders = [ValuesOrder.Over<long>(_values, Count, false, MemoryAccount.Kept)];
    }

    /// <summary>Every position, sorted: a position.</summary>
    [Benchmark(OperationsPerInvoke = Count)]
    public int Sort()
    {
        Span<int> positions = _positions.AsSpan(0, Count);
        for (int i = 0; i < positions.Length; i++)
        {
            positions[i] = i;
        }

        GroupSort.TrySortByKeys(_positions, Count, _orders, MemoryAccount.Kept, CancellationToken.None);
        return positions[0];
    }
}
