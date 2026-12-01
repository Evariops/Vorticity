// What a walk of a file's keys in order costs through its sorted-runs index: a cursor stepped over every entry, the runs
// merged by a heap of their current keys.
//
// 1,048,576 rows of one 64-bit key, unique and scattered, written to memory under a sorted-runs index in one write or in
// four (an append each after the first, a run each), read from memory.
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

using BenchmarkDotNet.Attributes;

using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Indexes;
using Vorticity.IO;
using Vorticity.Keys;
using Vorticity.Types;
using Vorticity.Writing;

namespace Vorticity.Benchmarks.Audit;

/// <summary>A cursor's walk of every key of a file.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public class AuditRunsWalkBenchmarks
{
    private const int Rows = 1 << 20;

    private VortexFile _file = null!;

    /// <summary>The writes the file took: one, or a write and three appends, a run each.</summary>
    [Params(1, 4)]
    public int Writes { get; set; }

    /// <summary>Builds the file and opens it.</summary>
    [GlobalSetup]
    public void Setup()
    {
        DTypeArena types = new DTypeArena();
        CanonicalArena arena = new CanonicalArena();
        DType i64 = types.Primitive(PType.I64, Nullability.NonNullable);
        DType schema = types.Struct(["key"], [i64], Nullability.NonNullable);
        int piece = Rows / Writes;
        string path = Path.Combine(Path.GetTempPath(), $"vorticity-audit-runswalk-{Guid.NewGuid():N}.vortex");
        VortexWriteOptions options = new VortexWriteOptions
        {
            RowBlockSize = 64,
            IndexBudgetPerMille = 1_000_000,
            WritePolicy = WritePolicy.None.For("key", IndexSpec.SortedRuns),
        };

        try
        {
            for (int write = 0; write < Writes; write++)
            {
                VortexBuffer buffer = arena.Allocate(piece * sizeof(long), sizeof(long), out Span<byte> bytes);
                Span<long> values = MemoryMarshal.Cast<byte, long>(bytes);
                for (int i = 0; i < piece; i++)
                {
                    long row = ((long)write * piece) + i;
                    values[i] = (row * 2_654_435_761L) & 0xFFFF_FFFFL;
                }

                int column = arena.AddPrimitive(i64, piece, Validity.NonNullable, PType.I64, buffer);
                int root = arena.AddStruct(schema, piece, Validity.NonNullable, [column]);
                WriteAsync(path, write > 0, schema, options, new RecordBatch(arena, root, 0)).GetAwaiter().GetResult();
            }

            _file = VortexFile.OpenAsync(new MemorySegmentSource(System.IO.File.ReadAllBytes(path)), VortexOpenOptions.Default).AsTask().GetAwaiter().GetResult();
        }
        finally
        {
            System.IO.File.Delete(path);
        }

        IndexDirectory directory = _file.ReadIndexDirectoryAsync(default).AsTask().GetAwaiter().GetResult()!;
        int runs = 0;
        foreach (IndexEntry entry in directory.Entries)
        {
            runs += entry.Kind == IndexKinds.SortedRuns ? entry.Runs.Count : 0;
        }

        Console.WriteLine($"// {runs} runs, {Walk()} rows summed");
    }

    private static async Task WriteAsync(string path, bool append, DType schema, VortexWriteOptions options, RecordBatch batch)
    {
        await using VortexFileWriter writer = append
            ? await VortexFileWriter.AppendAsync(path).ConfigureAwait(false)
            : VortexFileWriter.Create(path, schema, options);
        await writer.WriteAsync(batch).ConfigureAwait(false);
        await writer.CompleteAsync().ConfigureAwait(false);
    }

    /// <summary>Closes the file.</summary>
    [GlobalCleanup]
    public void Cleanup() => _file.DisposeAsync().AsTask().GetAwaiter().GetResult();

    /// <summary>Every key stepped over, the rows summed.</summary>
    [Benchmark(OperationsPerInvoke = Rows)]
    public long Walk() => WalkAsync().GetAwaiter().GetResult();

    private async Task<long> WalkAsync()
    {
        await using KeyCursor cursor = await _file.Keys("key").OpenAsync(default).ConfigureAwait(false);
        long sum = 0;
        for (bool ok = await cursor.SeekFirstAsync(default).ConfigureAwait(false); ok; ok = await cursor.NextAsync(default).ConfigureAwait(false))
        {
            sum += cursor.Row;
        }

        return sum;
    }
}
