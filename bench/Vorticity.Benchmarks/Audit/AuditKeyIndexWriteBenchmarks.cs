// What a sorted-runs index costs a write: each row's key noted as it comes, then each chunk's keys sorted and their rows
// written as the index's runs.
//
// 1,048,576 rows of one 64-bit key, unique and scattered or in runs of 64 rows, written to memory in blocks of 64 rows,
// with no index or a sorted-runs index on the key.
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

using BenchmarkDotNet.Attributes;

using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Indexes;
using Vorticity.IO;
using Vorticity.Types;
using Vorticity.Writing;

namespace Vorticity.Benchmarks.Audit;

/// <summary>A write of one key column, with or without a sorted-runs index on it.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public class AuditKeyIndexWriteBenchmarks
{
    private const int Rows = 1 << 20;

    private CanonicalArena _arena = null!;
    private int _root;
    private DType _schema;
    private MemoryStream _stream = null!;

    /// <summary>How the keys lie: unique and scattered, or in runs of 64 rows.</summary>
    [Params("unique", "runs")]
    public string Keys { get; set; } = "unique";

    /// <summary>Whether the key carries a sorted-runs index.</summary>
    [Params(false, true)]
    public bool Indexed { get; set; }

    /// <summary>Builds the batch.</summary>
    [GlobalSetup]
    public void Setup()
    {
        DTypeArena types = new DTypeArena();
        _arena = new CanonicalArena();
        DType i64 = types.Primitive(PType.I64, Nullability.NonNullable);
        _schema = types.Struct(["key"], [i64], Nullability.NonNullable);
        VortexBuffer buffer = _arena.Allocate(Rows * sizeof(long), sizeof(long), out Span<byte> bytes);
        Span<long> values = MemoryMarshal.Cast<byte, long>(bytes);
        for (int row = 0; row < Rows; row++)
        {
            values[row] = Keys == "unique" ? (row * 2_654_435_761L) & 0xFFFF_FFFFL : row / 64;
        }

        int column = _arena.AddPrimitive(i64, Rows, Validity.NonNullable, PType.I64, buffer);
        _root = _arena.AddStruct(_schema, Rows, Validity.NonNullable, [column]);
        _stream = new MemoryStream(32 << 20);
        Console.WriteLine($"// {Keys}, indexed {Indexed}: {Write()} bytes");
    }

    /// <summary>The batch written.</summary>
    [Benchmark]
    public long Write() => WriteAsync().GetAwaiter().GetResult();

    private async Task<long> WriteAsync()
    {
        _stream.SetLength(0);
        VortexWriteOptions options = new VortexWriteOptions
        {
            RowBlockSize = 64,
            IndexBudgetPerMille = 1_000_000,
            WritePolicy = Indexed ? WritePolicy.None.For("key", IndexSpec.SortedRuns) : WritePolicy.None,
        };

        await using (VortexFileWriter writer = VortexFileWriter.Create(new StreamSegmentSink(_stream, ownsStream: false), _schema, options))
        {
            // Not disposed: the batch is the benchmark's, written again at every call.
            RecordBatch batch = new RecordBatch(_arena, _root, 0);
            await writer.WriteAsync(batch).ConfigureAwait(false);
            await writer.CompleteAsync().ConfigureAwait(false);
        }

        return _stream.Length;
    }
}
