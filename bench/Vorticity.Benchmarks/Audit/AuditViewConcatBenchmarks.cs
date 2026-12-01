// What joining a chunk of text views onto the views before it costs a view: 8,192 views of 4 to 40 bytes over the
// chunk's two data buffers, each out-of-line view's buffer index moved past the buffers before, every row valid or one
// in eight null. Run as it is (AVX-512 here) and under DOTNET_EnableAVX512=0 (AVX2).
using System;
using System.Buffers.Binary;

using BenchmarkDotNet.Attributes;

using Vorticity.Arrays.Decoders.Canonical;
using Vorticity.Arrays.Kernels;

namespace Vorticity.Benchmarks.Audit;

/// <summary>A chunk's views joined onto others.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public class AuditViewConcatBenchmarks
{
    private const int Rows = 8_192;

    private readonly byte[] _source = new byte[Rows * 16];
    // The views written 1,088 bytes past the start of their array: a destination at the source's offset modulo 4 KiB had every
    // store alias the loads after it.
    private readonly byte[] _into = new byte[(Rows * 16) + 1_088];
    private readonly byte[] _bits = new byte[Rows / 8];

    /// <summary>Whether one row in eight is null.</summary>
    [Params(false, true)]
    public bool Nulls { get; set; }

    /// <summary>Lays out the views.</summary>
    [GlobalSetup]
    public void Setup()
    {
        Random random = new Random(73);
        for (int row = 0; row < Rows; row++)
        {
            int length = random.Next(4, 41);
            Span<byte> view = _source.AsSpan(row * 16, 16);
            BinaryPrimitives.WriteInt32LittleEndian(view, length);
            if (length > 12)
            {
                BinaryPrimitives.WriteInt32LittleEndian(view[8..], random.Next(2));
                BinaryPrimitives.WriteInt32LittleEndian(view[12..], random.Next(1 << 20));
            }

            if (!Nulls || random.Next(8) != 0)
            {
                _bits[row >> 3] |= (byte)(1 << (row & 7));
            }
        }
    }

    /// <summary>The chunk's views joined: a view.</summary>
    [Benchmark(OperationsPerInvoke = Rows)]
    public int Join()
    {
        int row = 0;
        if (Nulls)
        {
            _into.AsSpan(1_088).Clear();
            ValidityMask mask = ValidityMask.Bitmap(_bits, 0);
            CanonicalConcat.ConcatViewsMasked(in mask, Rows, 2, _source, _into.AsSpan(1_088), ref row, 3, 0);
        }
        else
        {
            CanonicalConcat.RebaseInto(_source, _into.AsSpan(1_088), Rows, 3, 2, 0);
            row = Rows;
        }

        return row;
    }
}
