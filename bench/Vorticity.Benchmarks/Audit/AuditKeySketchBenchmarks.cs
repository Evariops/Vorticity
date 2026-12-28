// What a lane pays to sketch its keys before its table is let go under pressure: the hashes of 262,144 keys of 64 bits,
// taken into a sketch of their count.
using System;
using System.Runtime.InteropServices;

using BenchmarkDotNet.Attributes;

using Vorticity.Aggregating;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Expressions;
using Vorticity.Layouts;
using Vorticity.Types;

namespace Vorticity.Benchmarks.Audit;

/// <summary>A lane's keys sketched.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public class AuditKeySketchBenchmarks
{
    private const int Keys = 1 << 18;

    private GroupKeys _keys = null!;

    /// <summary>Fills a table of keys.</summary>
    [GlobalSetup]
    public void Setup()
    {
        _keys = new FixedKeys<long>(new ColumnShape(new ColumnSym(Expr.Field("k"), VortexType.Int64, null, null, -1, [])), sorted: false);
        CanonicalArena arena = new CanonicalArena();
        VortexBuffer buffer = arena.Allocate(Keys * sizeof(long), sizeof(long), out Span<byte> bytes);
        Span<long> values = MemoryMarshal.Cast<byte, long>(bytes);
        Random random = new Random(19);
        for (int i = 0; i < Keys; i++)
        {
            values[i] = random.NextInt64();
        }

        int node = arena.AddPrimitive(new DTypeArena().Primitive(PType.I64, Nullability.NonNullable), Keys, Validity.NonNullable, PType.I64, buffer);
        Block<int> groups = Blocks.Allocate<int>(Keys);
        ulong[] selection = new ulong[Keys / 64];
        Array.Fill(selection, ulong.MaxValue);
        _keys.Assign(arena, [node], Keys, selection, groups, new GroupRanges());
    }

    /// <summary>The keys sketched: a key.</summary>
    [Benchmark(OperationsPerInvoke = Keys)]
    public double Sketch() => KeySketch.Of(_keys, memory: null)!.Estimate();
}
