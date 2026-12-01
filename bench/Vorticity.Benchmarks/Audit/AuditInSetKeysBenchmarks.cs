// What an IN costs a row as its keys grow: past a few keys the set was a hashed table probed a row at a time, and a set
// of doubles always was.
//
// 65,536 rows of a column of longs, of ints or of doubles, a fifth of them in the set, the rest drawn far from it; sets of
// 8, 20, 32 and 64 keys.
using System;
using System.Runtime.InteropServices;

using BenchmarkDotNet.Attributes;

using Vorticity.Arrays.Decoders.Canonical;
using Vorticity.Compute;
using Vorticity.Expressions;
using Vorticity.Types;

namespace Vorticity.Benchmarks.Audit;

/// <summary>An IN over a column of numbers, by the set's size.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public class AuditInSetKeysBenchmarks
{
    private const int Rows = 65_536;

    private readonly byte[] _states = new byte[Rows];
    private byte[] _longs = null!;
    private byte[] _ints = null!;
    private byte[] _doubles = null!;
    private InSet _longSet = null!;
    private InSet _intSet = null!;
    private InSet _doubleSet = null!;

    /// <summary>The set's distinct keys.</summary>
    [Params(8, 20, 32, 64)]
    public int Keys { get; set; }

    /// <summary>Builds the columns and the sets.</summary>
    [GlobalSetup]
    public void Setup()
    {
        Random random = new Random(181);
        FilterLiteral[] longKeys = new FilterLiteral[Keys];
        FilterLiteral[] doubleKeys = new FilterLiteral[Keys];
        long[] keys = new long[Keys];
        for (int k = 0; k < Keys; k++)
        {
            keys[k] = 1_000 + (k * 7_919L);
            longKeys[k] = FilterLiteral.From(keys[k]);
            doubleKeys[k] = FilterLiteral.From(keys[k] * 0.25);
        }

        _longs = new byte[Rows * 8];
        _ints = new byte[Rows * 4];
        _doubles = new byte[Rows * 8];
        Span<long> longs = MemoryMarshal.Cast<byte, long>(_longs);
        Span<int> ints = MemoryMarshal.Cast<byte, int>(_ints);
        Span<double> doubles = MemoryMarshal.Cast<byte, double>(_doubles);
        for (int i = 0; i < Rows; i++)
        {
            long value = random.Next(5) == 0 ? keys[random.Next(Keys)] : 1_000_000 + random.Next(1_000_000);
            longs[i] = value;
            ints[i] = (int)value;
            doubles[i] = value * 0.25;
        }

        _longSet = InSet.TryBuild(longKeys, CandidateKind.Signed)!;
        _intSet = InSet.TryBuild(longKeys, CandidateKind.Signed)!;
        _doubleSet = InSet.TryBuild(doubleKeys, CandidateKind.Float)!;
        Console.WriteLine($"// {Keys} keys: {Longs()} {Ints()} {Doubles()}");
    }

    /// <summary>The longs' states, a row.</summary>
    [Benchmark(OperationsPerInvoke = Rows)]
    public byte Longs()
    {
        _longSet.Apply(PType.I64, _longs, ValidityMask.NonNullable, _states);
        return _states[^1];
    }

    /// <summary>The ints' states, a row.</summary>
    [Benchmark(OperationsPerInvoke = Rows)]
    public byte Ints()
    {
        _intSet.Apply(PType.I32, _ints, ValidityMask.NonNullable, _states);
        return _states[^1];
    }

    /// <summary>The doubles' states, a row.</summary>
    [Benchmark(OperationsPerInvoke = Rows)]
    public byte Doubles()
    {
        _doubleSet.Apply(PType.F64, _doubles, ValidityMask.NonNullable, _states);
        return _states[^1];
    }
}
