// What a zstd text block of a nullable column costs to lay out once decompressed: the views of its valid rows built over
// its length-prefixed values, a null row's view left empty. 65,536 rows of 8 to 40 bytes, one in five null or one in
// fifty, their views written into zeroed rows.
using System;
using System.Buffers.Binary;

using BenchmarkDotNet.Attributes;

using Vorticity.Arrays.Decoders.Compressed;
using Vorticity.Arrays.Decoders.Canonical;

namespace Vorticity.Benchmarks.Audit;

/// <summary>The views of a nullable zstd text block.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public class AuditZstdViewsBenchmarks
{
    private const int Rows = 65_536;

    private byte[] _heap = [];
    private byte[] _bits = [];
    private byte[] _views = [];

    /// <summary>One row in this many is null.</summary>
    [Params(5, 50)]
    public int NullEvery { get; set; } = 5;

    /// <summary>Lays out the values and the validity.</summary>
    [GlobalSetup]
    public void Setup()
    {
        Random random = new Random(29);
        _bits = new byte[(Rows + 7) / 8];
        byte[] heap = new byte[Rows * 44];
        int at = 0;
        for (int row = 0; row < Rows; row++)
        {
            if (random.Next(NullEvery) == 0)
            {
                continue;
            }

            _bits[row >> 3] |= (byte)(1 << (row & 7));
            int length = random.Next(8, 41);
            BinaryPrimitives.WriteUInt32LittleEndian(heap.AsSpan(at), (uint)length);
            for (int b = 0; b < length; b++)
            {
                heap[at + 4 + b] = (byte)('a' + random.Next(26));
            }

            at += 4 + length;
        }

        _heap = heap[..at];
        _views = new byte[Rows * 16];
    }

    /// <summary>The views laid out: a row.</summary>
    [Benchmark(OperationsPerInvoke = Rows)]
    public int Place()
    {
        _views.AsSpan().Clear();
        ValidityMask mask = ValidityMask.Bitmap(_bits, 0);
        return ZstdDecoder.PlaceViews(_heap, _views, in mask, Rows, requireUtf8: false);
    }
}
