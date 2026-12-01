// What a top of rows pays when every row beats its edge: 64 batches of 8,192 integers, each batch's values below every
// value before it, offered to a top of 100 rows of the least value. Each batch enters whole, and the top is trimmed back
// to its rows once a batch: the rows ranked, the best copied into a store of their own, the last of them set apart as the
// edge. The batch's values are copied into an arena emptied for each batch, on both sides of a comparison.
using System;
using System.Runtime.InteropServices;
using System.Threading;

using BenchmarkDotNet.Attributes;

using Vorticity.Aggregating;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Types;

namespace Vorticity.Benchmarks.Audit;

/// <summary>A top of rows trimmed at each batch.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public class AuditTopTrimBenchmarks
{
    private const int Batches = 64;
    private const int BatchRows = 8_192;

    private readonly CanonicalArena _arena = new CanonicalArena();
    private DType _type;

    /// <summary>Makes the column's type.</summary>
    [GlobalSetup]
    public void Setup() => _type = new DTypeArena().Primitive(PType.I64, Nullability.NonNullable);

    /// <summary>Every batch offered: a batch.</summary>
    [Benchmark(OperationsPerInvoke = Batches)]
    public long Offer()
    {
        using TopKeep top = new TopKeep(VortexSession.Default, VortexType.Int64, descending: false, keep: 100, memory: null);
        for (int batch = 0; batch < Batches; batch++)
        {
            _arena.ResetKeepingBlocks();
            VortexBuffer buffer = _arena.AllocateUninitialized(BatchRows * sizeof(long), sizeof(long), out Span<byte> bytes);
            Span<long> values = MemoryMarshal.Cast<byte, long>(bytes);
            long first = (long)(Batches - batch) * BatchRows;
            for (int row = 0; row < BatchRows; row++)
            {
                values[row] = first - row;
            }

            int node = _arena.AddPrimitive(_type, BatchRows, Validity.NonNullable, PType.I64, buffer);
            top.Add(_arena, node, BatchRows, default, (long)batch * BatchRows, CancellationToken.None);
        }

        return top.Places(CancellationToken.None)[0];
    }
}
