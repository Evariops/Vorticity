// What ALP's encoding of a float column costs a value, on the vector widths a machine has.
//
// 65,536 doubles of two decimals (prices): the exponents chosen over their samples, then the values encoded. Run as it
// is (AVX-512 here), and under DOTNET_EnableAVX512=0 (AVX2: the 128-bit tier, the encoder having no 256-bit one, and its
// sampling scalar).
using System;

using BenchmarkDotNet.Attributes;

using Vorticity.Writing;

namespace Vorticity.Benchmarks.Audit;

/// <summary>ALP's choice of exponents and its encoding, per value.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public class AuditAlpEncodeBenchmarks
{
    private const int Values = 65_536;

    private readonly double[] _values = new double[Values];
    private readonly long[] _encoded = new long[Values];
    private readonly int[] _indices = new int[Values];
    private readonly double[] _patches = new double[Values];
    private int _e;
    private int _f;
    private readonly Arrays.CanonicalArena _arena = new Arrays.CanonicalArena();
    private int _node;

    /// <summary>One value in how many is not a price but random bits, a patch: none, or one in ten.</summary>
    [Params(0, 10)]
    public int PatchEvery { get; set; }

    /// <summary>Draws the prices and chooses their exponents.</summary>
    [GlobalSetup]
    public void Setup()
    {
        Random random = new Random(7);
        for (int i = 0; i < Values; i++)
        {
            _values[i] = PatchEvery > 0 && i % PatchEvery == 0 ? BitConverter.Int64BitsToDouble(random.NextInt64() >> 2) : Math.Round(random.NextDouble() * 10_000, 2);
        }

        (_e, _f) = AlpPlan.BestExponents(_values);
        Buffers.VortexBuffer buffer = _arena.Allocate(Values * sizeof(double), sizeof(double), out Span<byte> bytes);
        _values.CopyTo(System.Runtime.InteropServices.MemoryMarshal.Cast<byte, double>(bytes));
        Types.DTypeArena types = new Types.DTypeArena();
        _node = _arena.AddPrimitive(types.Primitive(Types.PType.F64, Types.Nullability.NonNullable), Values, Arrays.Validity.NonNullable, Types.PType.F64, buffer);
        Console.WriteLine($"// exponents {_e}, {_f}; {Encode()} patches");
    }

    /// <summary>The exponents chosen over the values' samples.</summary>
    [Benchmark(OperationsPerInvoke = Values)]
    public int Choose()
    {
        (int e, int f) = AlpPlan.BestExponents(_values);
        return e + f;
    }

    /// <summary>A column of the values weighed for ALP: its exponents chosen, its values encoded, its size estimated.</summary>
    [Benchmark(OperationsPerInvoke = Values)]
    public long Build()
    {
        AlpPlan? plan = AlpPlan.TryBuild(_arena, _node, Values * sizeof(double));
        plan?.Release();
        return plan is null ? 0 : 1;
    }

    /// <summary>The values encoded at the chosen exponents.</summary>
    [Benchmark(OperationsPerInvoke = Values)]
    public int Encode() => AlpPlan.Encode(_values, _e, _f, _encoded, _indices, _patches);
}
