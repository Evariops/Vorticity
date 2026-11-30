// What a conjunction costs a batch when its left side decides most rows and its right side is evaluated over the rows
// left open alone: a cheap right side (an integer comparison) over 2 % of the rows, a costly one (a substring) over 30 %.
//
// A batch of 65,536 rows of an integer column and a text column of 50 service names held inline in their views.
using System;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;

using BenchmarkDotNet.Attributes;

using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Compute;
using Vorticity.Expressions;
using Vorticity.Types;

namespace Vorticity.Benchmarks.Audit;

/// <summary>A conjunction whose right side reads the open rows alone.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public class AuditOpenRowsBenchmarks
{
    private const int Rows = 65_536;

    private readonly byte[] _states = new byte[Rows];
    private CanonicalArena _source = null!;
    private CanonicalArena _arena = null!;
    private VortexBuffer _numbers;
    private VortexBuffer _views;
    private DType _i64;
    private DType _utf8;
    private DType _schema;
    private int _root;
    private FilterEvaluator _cheap = null!;
    private FilterEvaluator _costly = null!;

    /// <summary>Builds the batch and the filters.</summary>
    [GlobalSetup]
    public void Setup()
    {
        Random random = new Random(181);
        DTypeArena types = new DTypeArena();
        _source = new CanonicalArena(64);
        _arena = new CanonicalArena(64);
        VortexBuffer numbers = _source.Allocate(Rows * 8, 8, out Span<byte> bytes);
        Span<long> values = MemoryMarshal.Cast<byte, long>(bytes);
        for (int i = 0; i < Rows; i++)
        {
            values[i] = random.Next(1_000);
        }

        string[] names = new string[50];
        for (int i = 0; i < names.Length; i++)
        {
            names[i] = $"svc-{i:D2}-" + new string('x', random.Next(0, 6));
        }

        VortexBuffer views = _source.Allocate(Rows * 16, 16, out Span<byte> view);
        for (int row = 0; row < Rows; row++)
        {
            byte[] value = Encoding.ASCII.GetBytes(names[random.Next(names.Length)]);
            Span<byte> v = view.Slice(row * 16, 16);
            BinaryPrimitives.WriteInt32LittleEndian(v, value.Length);
            value.CopyTo(v[4..]);
        }

        (_numbers, _views) = (numbers, views);
        _i64 = types.Primitive(PType.I64, Nullability.NonNullable);
        _utf8 = types.Utf8(Nullability.NonNullable);
        _schema = types.Struct(["A", "S"], [_i64, _utf8], Nullability.NonNullable);

        _cheap = new FilterEvaluator(Expr.And(
            Expr.Lt(Expr.Field("A"), Expr.Literal(FilterLiteral.From(20L))),
            Expr.Ge(Expr.Field("A"), Expr.Literal(FilterLiteral.From(5L)))));
        _costly = new FilterEvaluator(Expr.And(
            Expr.Lt(Expr.Field("A"), Expr.Literal(FilterLiteral.From(300L))),
            Expr.Contains(Expr.Field("S"), FilterLiteral.From("-1"))));
    }

    /// <summary>An integer comparison over the 2 % of rows the left side left open, by row of the batch.</summary>
    [Benchmark(OperationsPerInvoke = Rows)]
    public byte Cheap()
    {
        Batch();
        _cheap.Evaluate(_arena, _root, Rows, _states);
        return _states[^1];
    }

    /// <summary>A substring over the 30 % of rows the left side left open, by row of the batch.</summary>
    [Benchmark(OperationsPerInvoke = Rows)]
    public byte Costly()
    {
        Batch();
        _costly.Evaluate(_arena, _root, Rows, _states);
        return _states[^1];
    }

    /// <summary>The batch laid again in an arena emptied of the last evaluation's nodes, as a scan's next batch is.</summary>
    private void Batch()
    {
        _arena.ResetKeepingBlocks();
        int a = _arena.AddPrimitive(_i64, Rows, Validity.NonNullable, PType.I64, _numbers);
        int s = _arena.AddVarBinView(_utf8, Rows, Validity.NonNullable, _views, []);
        _root = _arena.AddStruct(_schema, Rows, Validity.NonNullable, [a, s]);
    }
}
