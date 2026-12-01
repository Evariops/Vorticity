// What a nullable page's values cost from their decode to their rows: the dense values written (a copy stands for the
// decoder) into a block of their own then spread over the page's rows, or written into the rows' last slots and spread
// there in place, with no block between.
//
// Pages of 8,192 and 131,072 rows of eight-byte values, one in ten null: the larger page's rows and block together pass
// a 1 MiB L2, its rows alone do not.
using System;

using BenchmarkDotNet.Attributes;

using Vorticity.Arrays.Decoders.Canonical;
using Vorticity.Arrays.Decoders.Compressed;

namespace Vorticity.Benchmarks.Audit;

/// <summary>A nullable page's values spread over its rows.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public class AuditSpreadTailBenchmarks
{
    private byte[] _decoded = [];
    private byte[] _block = [];
    private byte[] _rows = [];
    private byte[] _bits = [];
    private int _valid;

    /// <summary>The page's rows.</summary>
    [Params(8_192, 131_072)]
    public int Rows { get; set; }

    /// <summary>Draws the validity and the values.</summary>
    [GlobalSetup]
    public void Setup()
    {
        Random random = new Random(251);
        _bits = new byte[(Rows + 7) / 8];
        Span<byte> bitmap = _bits;
        for (int row = 0; row < Rows; row++)
        {
            if (random.Next(10) != 0)
            {
                bitmap[row >> 3] |= (byte)(1 << (row & 7));
                _valid++;
            }
        }

        _decoded = new byte[_valid * sizeof(long)];
        random.NextBytes(_decoded);
        _block = new byte[_decoded.Length];
        _rows = new byte[Rows * sizeof(long)];
    }

    /// <summary>Into a block, then spread over the rows.</summary>
    [Benchmark(Baseline = true)]
    public byte Block()
    {
        _decoded.CopyTo(_block, 0);
        ValidRows.SpreadOver(_block, _rows, ValidityMask.Bitmap(_bits, 0), Rows, sizeof(long), "bench");
        return _rows[Rows / 2 * sizeof(long)];
    }

    /// <summary>Into the rows' last slots, spread in place.</summary>
    [Benchmark]
    public byte InPlace()
    {
        _decoded.CopyTo(_rows, (Rows - _valid) * sizeof(long));
        ValidRows.SpreadFromTail(_rows, ValidityMask.Bitmap(_bits, 0), Rows, _valid, sizeof(long), "bench");
        return _rows[Rows / 2 * sizeof(long)];
    }
}
