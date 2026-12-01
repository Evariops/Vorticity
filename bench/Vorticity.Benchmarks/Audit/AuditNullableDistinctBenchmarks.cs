// What the writer's distinct table pays for a nullable fixed-width column: a column with a validity bitmap took every row
// one at a time, where a column without one takes its rows through a compare with few values and a hash that skips runs.
//
// Eight columns of 65,536 64-bit integers drawn among 16, 4,096 or 65,536 values of their own, in runs of 32 rows or none, one row
// in eight null or none; probed a block of 8,192 rows at a time, as the writer probes them.
using System;
using System.Runtime.InteropServices;

using BenchmarkDotNet.Attributes;

using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Types;
using Vorticity.Writing;

namespace Vorticity.Benchmarks.Audit;

/// <summary>Nullable fixed-width columns probed into the writer's distinct table.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public class AuditNullableDistinctBenchmarks
{
    private const int Rows = 65_536;
    private const int BlockRows = 8_192;
    private const int Columns = 8;

    private readonly int[] _nodes = new int[Columns];
    private readonly DistinctTable[] _tables = new DistinctTable[Columns];
    private CanonicalArena _arena = null!;

    /// <summary>The distinct values of each column.</summary>
    [Params(16, 4_096, 65_536)]
    public int Distinct { get; set; }

    /// <summary>The rows of a run of one value: 1 for none.</summary>
    [Params(1, 32)]
    public int Run { get; set; }

    /// <summary>Whether one row in eight is null.</summary>
    [Params(false, true)]
    public bool Nulls { get; set; }

    /// <summary>Builds the columns and probes each once, so its table is rented at its size.</summary>
    [GlobalSetup]
    public void Setup()
    {
        _arena = new CanonicalArena();
        DTypeArena types = new DTypeArena();
        DType dtype = types.Primitive(PType.I64, Nulls ? Nullability.Nullable : Nullability.NonNullable);
        DType flags = types.Bool(Nullability.NonNullable);
        for (int c = 0; c < Columns; c++)
        {
            Random random = new Random(29 + c);
            ulong[] values = new ulong[Distinct];
            for (int i = 0; i < Distinct; i++)
            {
                values[i] = (ulong)random.NextInt64();
            }

            VortexBuffer buffer = _arena.Allocate(Rows * sizeof(ulong), sizeof(ulong), out Span<byte> bytes);
            Span<ulong> column = MemoryMarshal.Cast<byte, ulong>(bytes);
            ulong value = 0;
            for (int row = 0; row < Rows; row++)
            {
                value = row % Run == 0 ? values[random.Next(Distinct)] : value;
                column[row] = value;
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

                validity = Validity.Bitmap(_arena.AddBool(flags, Rows, Validity.NonNullable, bits, 0));
            }

            _nodes[c] = _arena.AddPrimitive(dtype, Rows, validity, PType.I64, buffer);
            _tables[c] = DistinctTable.For(_arena.GetNode(_nodes[c]))!;
        }

        Console.WriteLine($"// {Distinct} values, runs of {Run}, nulls {Nulls}: {Probe()} distinct");
    }

    /// <summary>Gives the arena's blocks back.</summary>
    [GlobalCleanup]
    public void Cleanup()
    {
        foreach (DistinctTable table in _tables)
        {
            table.Reset();
        }

        _arena.Reset();
    }

    /// <summary>Every column probed into its table a block at a time.</summary>
    [Benchmark(OperationsPerInvoke = Rows * Columns)]
    public int Probe()
    {
        int distinct = 0;
        for (int c = 0; c < Columns; c++)
        {
            DistinctTable table = _tables[c];
            table.Reset();
            for (int start = 0; start < Rows; start += BlockRows)
            {
                table.Probe(_arena, _arena.GetNode(_nodes[c]), start, BlockRows);
            }

            distinct += table.Distinct;
        }

        return distinct;
    }
}
