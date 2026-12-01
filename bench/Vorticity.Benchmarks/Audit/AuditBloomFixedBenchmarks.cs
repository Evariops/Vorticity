// What a Bloom index pays a row of a fixed-width column as a writer feeds it: each valid value hashed and its hash
// gathered into its block's set.
//
// 65,536 64-bit integers drawn among 4,096 or 1,048,576, fed a block of 8,192 rows at a time, no null or one row in eight null.
using System;
using System.Runtime.InteropServices;

using BenchmarkDotNet.Attributes;

using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Indexes;
using Vorticity.Types;
using Vorticity.Writing;

namespace Vorticity.Benchmarks.Audit;

/// <summary>A Bloom builder fed a column of longs.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public class AuditBloomFixedBenchmarks
{
    private const int Rows = 65_536;
    private const int BlockRows = 8_192;

    private CanonicalArena _arena = null!;
    private int _node;

    /// <summary>The values drawn among: few, or about as many as rows.</summary>
    [Params(4_096, 1 << 20)]
    public int Distinct { get; set; } = 4_096;

    /// <summary>Whether one row in eight is null.</summary>
    [Params(false, true)]
    public bool Nulls { get; set; }

    /// <summary>Builds the column.</summary>
    [GlobalSetup]
    public void Setup()
    {
        Random random = new Random(211);
        _arena = new CanonicalArena();
        DTypeArena types = new DTypeArena();
        VortexBuffer buffer = _arena.Allocate(Rows * sizeof(long), sizeof(long), out Span<byte> bytes);
        Span<long> values = MemoryMarshal.Cast<byte, long>(bytes);
        for (int i = 0; i < Rows; i++)
        {
            values[i] = random.Next(Distinct) * 1_000_003L;
        }

        Validity validity = Validity.NonNullable;
        if (Nulls)
        {
            VortexBuffer bits = _arena.Allocate(Rows / 8, 8, out Span<byte> raw);
            raw.Fill(0xFF);
            for (int row = 0; row < Rows; row++)
            {
                if (random.Next(8) == 0)
                {
                    raw[row >> 3] &= (byte)~(1 << (row & 7));
                }
            }

            validity = Validity.Bitmap(_arena.AddBool(types.Bool(Nullability.NonNullable), Rows, Validity.NonNullable, bits, 0));
        }

        _node = _arena.AddPrimitive(types.Primitive(PType.I64, Nulls ? Nullability.Nullable : Nullability.NonNullable), Rows, validity, PType.I64, buffer);
    }

    /// <summary>The column fed a block at a time, a row.</summary>
    [Benchmark(OperationsPerInvoke = Rows)]
    public int Feed()
    {
        using BloomBuilder builder = new BloomBuilder(IndexSpec.Bloom()) { BlockRows = BlockRows };
        builder.Start(0, 0);
        for (int start = 0; start < Rows; start += BlockRows)
        {
            builder.Accumulate(_arena, _node, start, BlockRows);
            builder.CloseBlock();
        }

        return builder.Abandoned is null ? 1 : 0;
    }
}
