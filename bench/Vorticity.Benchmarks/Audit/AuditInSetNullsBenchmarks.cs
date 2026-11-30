// What an IN costs a row of a nullable column, the rows probed and the nulls marked unknown: a set of 20 integers
// (probed in a table, past the few-keys vectors), of 20 doubles, of five texts held inline in their views, and of five
// uuids. Each without nulls and with a null in eight.
//
// 65,536 rows; a fifth of them in the set.
using System;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;

using BenchmarkDotNet.Attributes;

using Vorticity.Arrays;
using Vorticity.Arrays.Decoders.Canonical;
using Vorticity.Buffers;
using Vorticity.Compute;
using Vorticity.Expressions;
using Vorticity.Types;

namespace Vorticity.Benchmarks.Audit;

/// <summary>An IN over a nullable column.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public class AuditInSetNullsBenchmarks
{
    private const int Rows = 65_536;

    private readonly byte[] _states = new byte[Rows];
    private readonly byte[] _validity = new byte[Rows / 8];
    private byte[] _longs = null!;
    private byte[] _doubles = null!;
    private byte[] _uuids = null!;
    private InSet _longSet = null!;
    private InSet _doubleSet = null!;
    private BytesInSet _textSet = null!;
    private BytesInSet _uuidSet = null!;
    private CanonicalArena _arena = null!;
    private int _texts;

    /// <summary>Whether a row in eight is null.</summary>
    [Params(false, true)]
    public bool Nulls { get; set; }

    /// <summary>Builds the columns and the sets.</summary>
    [GlobalSetup]
    public void Setup()
    {
        Random random = new Random(173);
        for (int i = 0; i < Rows; i++)
        {
            if (!Nulls || random.Next(8) != 0)
            {
                _validity[i >> 3] |= (byte)(1 << (i & 7));
            }
        }

        FilterLiteral[] longKeys = new FilterLiteral[20];
        FilterLiteral[] doubleKeys = new FilterLiteral[20];
        for (int k = 0; k < 20; k++)
        {
            longKeys[k] = FilterLiteral.From((long)(k * 7));
            doubleKeys[k] = FilterLiteral.From(k * 0.5);
        }

        _longs = new byte[Rows * 8];
        _doubles = new byte[Rows * 8];
        Span<long> longs = MemoryMarshal.Cast<byte, long>(_longs);
        Span<double> doubles = MemoryMarshal.Cast<byte, double>(_doubles);
        for (int i = 0; i < Rows; i++)
        {
            longs[i] = random.Next(5) == 0 ? random.Next(20) * 7 : random.Next(1_000_000);
            doubles[i] = random.Next(5) == 0 ? random.Next(20) * 0.5 : random.NextDouble() * 1_000;
        }

        _longSet = InSet.TryBuild(longKeys, CandidateKind.Signed)!;
        _doubleSet = InSet.TryBuild(doubleKeys, CandidateKind.Float)!;

        string[] names = new string[50];
        for (int i = 0; i < names.Length; i++)
        {
            names[i] = $"svc-{i:D2}-" + new string('x', random.Next(0, 6));
        }

        _arena = new CanonicalArena(64);
        VortexBuffer views = _arena.Allocate(Rows * 16, 16, out Span<byte> view);
        for (int row = 0; row < Rows; row++)
        {
            byte[] value = Encoding.ASCII.GetBytes(names[random.Next(names.Length)]);
            Span<byte> v = view.Slice(row * 16, 16);
            BinaryPrimitives.WriteInt32LittleEndian(v, value.Length);
            value.CopyTo(v[4..]);
        }

        _texts = _arena.AddVarBinView(new DTypeArena().Utf8(Nullability.Nullable), Rows, Validity.NonNullable, views, []);
        _textSet = BytesInSet.TryBuild([FilterLiteral.From(names[3]), FilterLiteral.From(names[11]), FilterLiteral.From(names[19]), FilterLiteral.From(names[27]), FilterLiteral.From(names[42])], CandidateKind.Bytes)!;

        byte[][] uuids = new byte[50][];
        for (int i = 0; i < uuids.Length; i++)
        {
            uuids[i] = Guid.NewGuid().ToByteArray();
        }

        _uuids = new byte[Rows * 16];
        for (int row = 0; row < Rows; row++)
        {
            uuids[random.Next(uuids.Length)].CopyTo(_uuids, row * 16);
        }

        _uuidSet = BytesInSet.TryBuild([FilterLiteral.From(uuids[3]), FilterLiteral.From(uuids[11]), FilterLiteral.From(uuids[19]), FilterLiteral.From(uuids[27]), FilterLiteral.From(uuids[42])], CandidateKind.Bytes)!;
    }

    private ValidityMask Mask => Nulls ? ValidityMask.Bitmap(_validity, 0) : ValidityMask.NonNullable;

    /// <summary>Twenty integers, by row.</summary>
    [Benchmark(OperationsPerInvoke = Rows)]
    public byte Longs()
    {
        _longSet.Apply(PType.I64, _longs, Mask, _states);
        return _states[^1];
    }

    /// <summary>Twenty doubles, by row.</summary>
    [Benchmark(OperationsPerInvoke = Rows)]
    public byte Doubles()
    {
        _doubleSet.Apply(PType.F64, _doubles, Mask, _states);
        return _states[^1];
    }

    /// <summary>Five texts inline in their views, by row.</summary>
    [Benchmark(OperationsPerInvoke = Rows)]
    public byte Texts()
    {
        _textSet.Apply(_arena.GetNode(_texts), Mask, _states);
        return _states[^1];
    }

    /// <summary>Five uuids, by row.</summary>
    [Benchmark(OperationsPerInvoke = Rows)]
    public byte Uuids()
    {
        _uuidSet.Apply(_uuids, 16, Mask, _states);
        return _states[^1];
    }
}
