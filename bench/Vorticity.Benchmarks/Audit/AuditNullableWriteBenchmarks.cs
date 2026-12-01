// What a Parquet write pays a nullable column's values: each page's values of the rows that hold one packed back to back
// in their PLAIN form, the null rows' left out, then encoded. A UUID's sixteen bytes and a boolean's bit, PLAIN, and a
// long's deltas, DELTA_BINARY_PACKED (timestamps of a second or so apart), a category's dictionary code, and bytes
// and shorts widened to INT32 (the bytes every row set).
//
// 262,144 rows, one in ten null, uncompressed, into a sink that keeps nothing.
#pragma warning disable VX0003 // The encoding hints are experimental.
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipelines;
using System.Threading;
using System.Threading.Tasks;

using BenchmarkDotNet.Attributes;

using Vorticity.Parquet;

namespace Vorticity.Benchmarks.Audit;

/// <summary>A nullable column written.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public partial class AuditNullableWriteBenchmarks
{
    private const int Rows = 262_144;

    private Ident[] _idents = [];
    private Flag[] _flags = [];
    private Stamp[] _stamps = [];
    private Category[] _categories = [];
    private Tiny[] _tinies = [];
    private Small[] _smalls = [];

    /// <summary>A UUID or none.</summary>
    [VortexRecord]
    public partial record struct Ident(Guid? Id);

    /// <summary>A boolean or none.</summary>
    [VortexRecord]
    public partial record struct Flag(bool? On);

    /// <summary>A count of microseconds or none.</summary>
    [VortexRecord]
    public partial record struct Stamp(long? At);

    /// <summary>One of a hundred categories or none.</summary>
    [VortexRecord]
    public partial record struct Category(int? Of);

    /// <summary>A byte-wide count.</summary>
    [VortexRecord]
    public partial record struct Tiny(sbyte Count);

    /// <summary>A short count or none.</summary>
    [VortexRecord]
    public partial record struct Small(short? Count);

    /// <summary>Draws the rows.</summary>
    [GlobalSetup]
    public void Setup()
    {
        Random random = new Random(257);
        _idents = new Ident[Rows];
        _flags = new Flag[Rows];
        _stamps = new Stamp[Rows];
        _categories = new Category[Rows];
        _tinies = new Tiny[Rows];
        _smalls = new Small[Rows];
        byte[] bytes = new byte[16];
        long at = 1_700_000_000_000_000;
        for (int i = 0; i < Rows; i++)
        {
            bool none = random.Next(10) == 0;
            random.NextBytes(bytes);
            at += random.Next(2_000_000);
            _idents[i] = new Ident(none ? null : new Guid(bytes));
            _flags[i] = new Flag(none ? null : random.Next(2) == 0);
            _stamps[i] = new Stamp(none ? null : at);
            _categories[i] = new Category(none ? null : random.Next(100));
            _tinies[i] = new Tiny((sbyte)random.Next(-128, 128));
            _smalls[i] = new Small(none ? null : (short)random.Next(-30_000, 30_000));
        }
    }

    /// <summary>The UUIDs written: a row.</summary>
    [Benchmark(OperationsPerInvoke = Rows)]
    public Task Uuids() => WriteAsync(_idents, "Id", ParquetEncodingHint.Plain);

    /// <summary>The booleans written: a row.</summary>
    [Benchmark(OperationsPerInvoke = Rows)]
    public Task Booleans() => WriteAsync(_flags, "On", ParquetEncodingHint.Plain);

    /// <summary>The booleans written in the encoding the writer prices lower, RLE or PLAIN: a row.</summary>
    [Benchmark(OperationsPerInvoke = Rows)]
    public Task BooleansPriced() => WriteAsync(_flags, null, ParquetEncodingHint.Auto);

    /// <summary>The longs written as their deltas: a row.</summary>
    [Benchmark(OperationsPerInvoke = Rows)]
    public Task LongDeltas() => WriteAsync(_stamps, "At", ParquetEncodingHint.DeltaBinaryPacked);

    /// <summary>The categories written as a dictionary's codes: a row.</summary>
    [Benchmark(OperationsPerInvoke = Rows)]
    public Task Codes() => WriteAsync(_categories, "Of", ParquetEncodingHint.Dictionary);

    /// <summary>Bytes widened to INT32, every row set: a row.</summary>
    [Benchmark(OperationsPerInvoke = Rows)]
    public Task Bytes() => WriteAsync(_tinies, "Count", ParquetEncodingHint.Plain);

    /// <summary>Shorts widened to INT32, one row in ten null: a row.</summary>
    [Benchmark(OperationsPerInvoke = Rows)]
    public Task Shorts() => WriteAsync(_smalls, "Count", ParquetEncodingHint.Plain);

    private static async Task WriteAsync<TRecord>(TRecord[] rows, string? column, ParquetEncodingHint hint)
        where TRecord : IVortexRecord<TRecord>
    {
        ParquetWriteOptions options = new ParquetWriteOptions
        {
            Compression = ParquetCompression.Uncompressed,
            Hints = column is null ? null : new Dictionary<string, ParquetEncodingHint> { [column] = hint },
        };
        await using ParquetFileWriter writer = VortexSession.Default.CreateParquetWriter(PipeWriter.Create(Stream.Null), TRecord.Schema, options);
        await writer.WriteAsync<TRecord>(rows, CancellationToken.None).ConfigureAwait(false);
        await writer.CompleteAsync(CancellationToken.None).ConfigureAwait(false);
    }
}
