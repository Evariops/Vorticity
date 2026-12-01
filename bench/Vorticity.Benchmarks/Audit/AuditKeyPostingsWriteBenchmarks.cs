// What a postings index costs a write a row: each row's key noted at its block as the rows come, hashed (the value's hash
// in its bucket at its unit of four blocks) or interned (the value's id, noted once a block).
//
// 1,048,576 rows of a 64-bit key, 4,096 distinct values drawn at random, in blocks of 8,192 rows.
using System;
using System.Runtime.InteropServices;

using BenchmarkDotNet.Attributes;

using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Indexes;
using Vorticity.Types;
using Vorticity.Writing;

namespace Vorticity.Benchmarks.Audit;

/// <summary>A postings index's keys noted as a write's rows come.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public class AuditKeyPostingsWriteBenchmarks
{
    private const int Rows = 1 << 20;
    private const int BlockRows = 8_192;

    private readonly CanonicalArena _arena = new CanonicalArena();
    private int _node;

    /// <summary>Whether the postings are hashed.</summary>
    [Params(true, false)]
    public bool Hashed { get; set; }

    /// <summary>Draws the keys.</summary>
    [GlobalSetup]
    public void Setup()
    {
        Random random = new Random(313);
        long[] keys = new long[Rows];
        for (int i = 0; i < Rows; i++)
        {
            keys[i] = random.Next(4_096) * 7_919L;
        }

        DType type = new DTypeArena().Primitive(PType.I64, Nullability.NonNullable);
        VortexBuffer values = _arena.Allocate(Rows * sizeof(long), sizeof(long), out Span<byte> bytes);
        MemoryMarshal.AsBytes(keys.AsSpan()).CopyTo(bytes);
        _node = _arena.AddPrimitive(type, Rows, Validity.NonNullable, PType.I64, values);
    }

    /// <summary>Every row noted: a row.</summary>
    [Benchmark(OperationsPerInvoke = Rows)]
    public int Note()
    {
        KeyLayout layout = new KeyLayout(KeyShape.Signed, sizeof(long), PType.I64);
        KeyIndexBuilder builder = Hashed
            ? KeyIndexBuilder.ForHashes(layout, KeyRunOptions.DefaultSegmentEntries, tap: null, unitBlocks: 4)
            : new KeyIndexBuilder(rows: false, layout, utf8: false);
        builder.Start(0, 0);
        for (int start = 0; start < Rows; start += BlockRows)
        {
            builder.Accumulate(_arena, _node, start, BlockRows);
            builder.CloseBlock();
        }

        return builder.UnitBlocks;
    }
}
