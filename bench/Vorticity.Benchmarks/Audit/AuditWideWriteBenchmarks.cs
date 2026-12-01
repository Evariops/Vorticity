// What a write of a wide table costs on one lane and on eight: each block's columns laid out as a flight of items, which
// the lanes claim and hand back under the writer's lock.
//
// 65,536 rows of 512 64-bit columns, values drawn among a few thousand, written to memory in blocks of 8,192 rows.
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

using BenchmarkDotNet.Attributes;

using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.IO;
using Vorticity.Types;
using Vorticity.Writing;

namespace Vorticity.Benchmarks.Audit;

/// <summary>A wide table written on one lane or eight.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public class AuditWideWriteBenchmarks
{
    private const int Rows = 65_536;
    private const int Columns = 512;

    private CanonicalArena _arena = null!;
    private int _root;
    private DType _schema;
    private MemoryStream _stream = null!;

    /// <summary>The writer's lanes.</summary>
    [Params(1, 8)]
    public int Lanes { get; set; }

    /// <summary>Builds the batch.</summary>
    [GlobalSetup]
    public void Setup()
    {
        Random random = new Random(223);
        DTypeArena types = new DTypeArena();
        _arena = new CanonicalArena();
        DType i64 = types.Primitive(PType.I64, Nullability.NonNullable);
        string[] names = new string[Columns];
        DType[] fields = new DType[Columns];
        int[] nodes = new int[Columns];
        for (int c = 0; c < Columns; c++)
        {
            names[c] = $"c{c:D3}";
            fields[c] = i64;
            VortexBuffer buffer = _arena.Allocate(Rows * sizeof(long), sizeof(long), out Span<byte> bytes);
            Span<long> values = MemoryMarshal.Cast<byte, long>(bytes);
            int spread = 16 << (c % 8);
            for (int row = 0; row < Rows; row++)
            {
                values[row] = random.Next(spread);
            }

            nodes[c] = _arena.AddPrimitive(i64, Rows, Validity.NonNullable, PType.I64, buffer);
        }

        _schema = types.Struct(names, fields, Nullability.NonNullable);
        _root = _arena.AddStruct(_schema, Rows, Validity.NonNullable, nodes);
        _stream = new MemoryStream(64 << 20);
        Console.WriteLine($"// {Write()} bytes");
    }

    /// <summary>The batch written.</summary>
    [Benchmark]
    public long Write() => WriteAsync().GetAwaiter().GetResult();

    private async Task<long> WriteAsync()
    {
        _stream.SetLength(0);
        VortexWriteOptions options = new VortexWriteOptions { DegreeOfParallelism = Lanes, RowBlockSize = 8_192 };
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
