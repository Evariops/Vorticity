// What a top of rows pays when every row beats its edge: 64 batches of 8,192 integers, each batch's values below every
// value before it, offered to a top of 100 rows of the least value. Each batch enters whole, and the top is trimmed back
// to its rows once a batch: the rows ranked, the best copied into a store of their own, the last of them set apart as the
// edge. The batch's values are copied into an arena emptied for each batch, on both sides of a comparison.
using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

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
    private DType _rows;

    /// <summary>Makes the column's type.</summary>
    [GlobalSetup]
    public void Setup()
    {
        DTypeArena types = new DTypeArena();
        _type = types.Primitive(PType.I64, Nullability.NonNullable);
        _rows = VortexTypes.ToDType(VortexSchema.Create([new VortexField("value", VortexType.Int64)]), types);
    }

    /// <summary>Every batch offered: a batch.</summary>
    [Benchmark(OperationsPerInvoke = Batches)]
    public async Task<long> Offer()
    {
        using Paging.Work work = QueryMemoryBudget.Process.Begin(VortexSession.Default);
        await using TopKeep top = new TopKeep(VortexSession.Default, VortexType.Int64, descending: false, keep: 100, work);
        RecordBatch? offered = null;
        for (int batch = 0; batch < Batches; batch++)
        {
            int node = Fill((long)(Batches - batch) * BatchRows);
            offered = RecordBatch.Over(_arena, _arena.AddStruct(_rows, BatchRows, Validity.NonNullable, [node]), (long)batch * BatchRows, offered);
            await top.AddAsync(offered, node, offered.StartRow, CancellationToken.None);
        }

        return (await top.PlacesAsync(CancellationToken.None))[0];
    }

    /// <summary>A batch of the values below <paramref name="first"/>, from the largest: their node.</summary>
    private int Fill(long first)
    {
        _arena.ResetKeepingBlocks();
        VortexBuffer buffer = _arena.AllocateUninitialized(BatchRows * sizeof(long), sizeof(long), out Span<byte> bytes);
        Span<long> values = MemoryMarshal.Cast<byte, long>(bytes);
        for (int row = 0; row < BatchRows; row++)
        {
            values[row] = first - row;
        }

        return _arena.AddPrimitive(_type, BatchRows, Validity.NonNullable, PType.I64, buffer);
    }
}
