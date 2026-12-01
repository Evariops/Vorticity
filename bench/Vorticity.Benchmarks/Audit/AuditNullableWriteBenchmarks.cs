// What a Parquet write pays a nullable column's values: each page's values of the rows that hold one packed back to back
// in their PLAIN form, the null rows' left out. A UUID's sixteen bytes, and a boolean's bit.
//
// 262,144 rows, one in ten null, PLAIN, uncompressed, into a sink that keeps nothing.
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

    /// <summary>A UUID or none.</summary>
    [VortexRecord]
    public partial record struct Ident(Guid? Id);

    /// <summary>A boolean or none.</summary>
    [VortexRecord]
    public partial record struct Flag(bool? On);

    /// <summary>Draws the rows.</summary>
    [GlobalSetup]
    public void Setup()
    {
        Random random = new Random(257);
        _idents = new Ident[Rows];
        _flags = new Flag[Rows];
        byte[] bytes = new byte[16];
        for (int i = 0; i < Rows; i++)
        {
            bool none = random.Next(10) == 0;
            random.NextBytes(bytes);
            _idents[i] = new Ident(none ? null : new Guid(bytes));
            _flags[i] = new Flag(none ? null : random.Next(2) == 0);
        }
    }

    /// <summary>The UUIDs written: a row.</summary>
    [Benchmark(OperationsPerInvoke = Rows)]
    public Task Uuids() => WriteAsync(_idents, "Id");

    /// <summary>The booleans written: a row.</summary>
    [Benchmark(OperationsPerInvoke = Rows)]
    public Task Booleans() => WriteAsync(_flags, "On");

    /// <summary>The booleans written in the encoding the writer prices lower, RLE or PLAIN: a row.</summary>
    [Benchmark(OperationsPerInvoke = Rows)]
    public Task BooleansPriced() => WriteAsync(_flags, null);

    private static async Task WriteAsync<TRecord>(TRecord[] rows, string? column)
        where TRecord : IVortexRecord<TRecord>
    {
        ParquetWriteOptions options = new ParquetWriteOptions
        {
            Compression = ParquetCompression.Uncompressed,
            Hints = column is null ? null : new Dictionary<string, ParquetEncodingHint> { [column] = ParquetEncodingHint.Plain },
        };
        await using ParquetFileWriter writer = VortexSession.Default.CreateParquetWriter(PipeWriter.Create(Stream.Null), TRecord.Schema, options);
        await writer.WriteAsync<TRecord>(rows, CancellationToken.None).ConfigureAwait(false);
        await writer.CompleteAsync(CancellationToken.None).ConfigureAwait(false);
    }
}
