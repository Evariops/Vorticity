// What a comparison of two text columns costs a row, `a = b` or `a < b`, each row's two values compared.
//
// 65,536 rows of two columns of names drawn among fifty: of 6 to 12 bytes, inline in their views, or of 14 to 40 bytes,
// out of line in one heap each; a row's two names equal one time in fifty.
using System;
using System.Buffers.Binary;
using System.Text;

using BenchmarkDotNet.Attributes;

using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Compute;
using Vorticity.Expressions;
using Vorticity.Types;

namespace Vorticity.Benchmarks.Audit;

/// <summary>Two text columns compared.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public class AuditViewColumnsBenchmarks
{
    private const int Rows = 65_536;

    private readonly byte[] _states = new byte[Rows];
    private CanonicalArena _arena = null!;
    private int _left;
    private int _right;

    /// <summary>The names' longest: 12, inline, or 40, out of line.</summary>
    [Params(12, 40)]
    public int Longest { get; set; }

    /// <summary>Builds the two columns.</summary>
    [GlobalSetup]
    public void Setup()
    {
        Random random = new Random(197);
        string[] names = new string[50];
        for (int i = 0; i < names.Length; i++)
        {
            names[i] = Longest <= 12
                ? $"s{i:D2}-" + new string('x', random.Next(2, 8))
                : $"svc-{i:D2}-" + new string('x', random.Next(7, 34));
        }

        _arena = new CanonicalArena(64);
        DTypeArena types = new DTypeArena();
        DType utf8 = types.Utf8(Nullability.NonNullable);
        int[] columns = new int[2];
        for (int c = 0; c < columns.Length; c++)
        {
            VortexBuffer views = _arena.Allocate(Rows * 16, 16, out Span<byte> view);
            VortexBuffer heap = _arena.Allocate(Rows * 40, 16, out Span<byte> bytes);
            int at = 0;
            for (int row = 0; row < Rows; row++)
            {
                byte[] value = Encoding.ASCII.GetBytes(names[random.Next(names.Length)]);
                Span<byte> v = view.Slice(row * 16, 16);
                v.Clear();
                BinaryPrimitives.WriteInt32LittleEndian(v, value.Length);
                if (value.Length <= 12)
                {
                    value.CopyTo(v[4..]);
                }
                else
                {
                    value.AsSpan(0, 4).CopyTo(v[4..]);
                    BinaryPrimitives.WriteInt32LittleEndian(v[12..], at);
                    value.CopyTo(bytes[at..]);
                    at += value.Length;
                }
            }

            columns[c] = _arena.AddVarBinView(utf8, Rows, Validity.NonNullable, views, [heap]);
        }

        (_left, _right) = (columns[0], columns[1]);
        Console.WriteLine($"// {Longest}: {Count(ComparisonOp.Equal)} equal, {Count(ComparisonOp.Less)} less");
    }

    /// <summary><c>a = b</c>, a row.</summary>
    [Benchmark(OperationsPerInvoke = Rows)]
    public byte Equal()
    {
        ComparisonKernels.CompareColumns(_arena, _left, ComparisonOp.Equal, _right, _states);
        return _states[^1];
    }

    /// <summary><c>a &lt; b</c>, a row.</summary>
    [Benchmark(OperationsPerInvoke = Rows)]
    public byte Less()
    {
        ComparisonKernels.CompareColumns(_arena, _left, ComparisonOp.Less, _right, _states);
        return _states[^1];
    }

    private int Count(ComparisonOp op)
    {
        ComparisonKernels.CompareColumns(_arena, _left, op, _right, _states);
        return _states.AsSpan().Count(Trilean.True);
    }
}
