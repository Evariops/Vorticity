// What a Parquet write pays a decimal column's values: each stored value read at its storage's width and written as the
// column's physical type wants it, a FIXED_LEN_BYTE_ARRAY's big-endian bytes for 28 digits (twelve of them out of a
// 128-bit storage), an INT64's for 18.
//
// 262,144 rows, all set or one in ten null, PLAIN, uncompressed, into a sink that keeps nothing.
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

/// <summary>A decimal column written.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public partial class AuditDecimalWriteBenchmarks
{
    private const int Rows = 262_144;

    private Wide[] _wide = [];
    private WideOrNone[] _wideOrNone = [];
    private NarrowOrNone[] _narrowOrNone = [];

    /// <summary>A price of 28 digits.</summary>
    [VortexRecord]
    public partial record struct Wide([property: VortexColumn(Precision = 28, Scale = 4)] decimal Price);

    /// <summary>A price of 28 digits or none.</summary>
    [VortexRecord]
    public partial record struct WideOrNone([property: VortexColumn(Precision = 28, Scale = 4)] decimal? Price);

    /// <summary>A price of 18 digits or none.</summary>
    [VortexRecord]
    public partial record struct NarrowOrNone([property: VortexColumn(Precision = 18, Scale = 4)] decimal? Price);

    /// <summary>Draws the prices.</summary>
    [GlobalSetup]
    public void Setup()
    {
        Random random = new Random(271);
        _wide = new Wide[Rows];
        _wideOrNone = new WideOrNone[Rows];
        _narrowOrNone = new NarrowOrNone[Rows];
        for (int i = 0; i < Rows; i++)
        {
            decimal price = random.NextInt64(-1_000_000_000_000, 1_000_000_000_000) / 10_000m;
            bool none = random.Next(10) == 0;
            _wide[i] = new Wide(price);
            _wideOrNone[i] = new WideOrNone(none ? null : price);
            _narrowOrNone[i] = new NarrowOrNone(none ? null : price);
        }
    }

    /// <summary>28 digits, every row set: a row.</summary>
    [Benchmark(OperationsPerInvoke = Rows)]
    public Task Wide28() => WriteAsync(_wide);

    /// <summary>28 digits, one row in ten null: a row.</summary>
    [Benchmark(OperationsPerInvoke = Rows)]
    public Task Wide28Nulls() => WriteAsync(_wideOrNone);

    /// <summary>18 digits, one row in ten null: a row.</summary>
    [Benchmark(OperationsPerInvoke = Rows)]
    public Task Narrow18Nulls() => WriteAsync(_narrowOrNone);

    private static async Task WriteAsync<TRecord>(TRecord[] rows)
        where TRecord : IVortexRecord<TRecord>
    {
        ParquetWriteOptions options = new ParquetWriteOptions
        {
            Compression = ParquetCompression.Uncompressed,
            Hints = new Dictionary<string, ParquetEncodingHint> { ["Price"] = ParquetEncodingHint.Plain },
        };
        await using ParquetFileWriter writer = VortexSession.Default.CreateParquetWriter(PipeWriter.Create(Stream.Null), TRecord.Schema, options);
        await writer.WriteAsync<TRecord>(rows, CancellationToken.None).ConfigureAwait(false);
        await writer.CompleteAsync(CancellationToken.None).ConfigureAwait(false);
    }
}
