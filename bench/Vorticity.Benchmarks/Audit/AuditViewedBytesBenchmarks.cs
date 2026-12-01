// What sizing a text column's named bytes costs a view, as a batch's footprint is weighed: 65,536 views of 4 to 40 bytes,
// the lengths of those past their view's inline bytes summed. Run as it is (AVX-512 here) and under
// DOTNET_EnableAVX512=0 (AVX2).
using System;
using System.Buffers.Binary;

using BenchmarkDotNet.Attributes;

using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Types;

namespace Vorticity.Benchmarks.Audit;

/// <summary>The bytes a text column's views name.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public class AuditViewedBytesBenchmarks
{
    private const int Rows = 65_536;

    private readonly CanonicalArena _arena = new CanonicalArena();
    private int _node;

    /// <summary>Lays out the views over one heap.</summary>
    [GlobalSetup]
    public void Setup()
    {
        Random random = new Random(67);
        VortexBuffer heap = _arena.Allocate(Rows * 40, 1, out Span<byte> heapBytes);
        random.NextBytes(heapBytes);
        VortexBuffer views = _arena.Allocate(Rows * 16, 16, out Span<byte> viewBytes);
        int used = 0;
        for (int row = 0; row < Rows; row++)
        {
            int length = random.Next(4, 41);
            Span<byte> view = viewBytes.Slice(row * 16, 16);
            BinaryPrimitives.WriteInt32LittleEndian(view, length);
            if (length > 12)
            {
                heapBytes.Slice(used, 4).CopyTo(view[4..]);
                BinaryPrimitives.WriteInt32LittleEndian(view[12..], used);
                used += length;
            }
        }

        _node = _arena.AddVarBinView(new DTypeArena().Utf8(Nullability.NonNullable), Rows, Validity.NonNullable, views, [heap]);
    }

    /// <summary>The named bytes: a view.</summary>
    [Benchmark(OperationsPerInvoke = Rows)]
    public long Named() => _arena.NamedDataBytes(_node);
}
