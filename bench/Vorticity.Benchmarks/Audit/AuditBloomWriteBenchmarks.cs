// What a Parquet write pays a column's Bloom filter: each value of each page hashed by xxHash64 and inserted into a filter
// sized for the row group's rows, 1 MiB here, which a 1 MiB L2 does not hold beside the rest.
//
// 262,144 rows of unique longs, or of distinct strings of 8 to 40 characters, PLAIN, uncompressed, a filter at 1 %, into a
// sink that keeps nothing.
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

/// <summary>A column written with its Bloom filter.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public partial class AuditBloomWriteBenchmarks
{
    private const int Rows = 262_144;

    private Key[] _keys = [];
    private Word[] _words = [];

    /// <summary>A key.</summary>
    [VortexRecord]
    public partial record struct Key(long Id);

    /// <summary>A word.</summary>
    [VortexRecord]
    public partial record struct Word(string Text);

    /// <summary>Draws the rows.</summary>
    [GlobalSetup]
    public void Setup()
    {
        Random random = new Random(281);
        _keys = new Key[Rows];
        _words = new Word[Rows];
        char[] chars = new char[40];
        for (int i = 0; i < Rows; i++)
        {
            _keys[i] = new Key(random.NextInt64());
            int length = random.Next(8, 41);
            for (int c = 0; c < length; c++)
            {
                chars[c] = (char)('a' + random.Next(26));
            }

            _words[i] = new Word(new string(chars, 0, length));
        }
    }

    /// <summary>The longs written: a row.</summary>
    [Benchmark(OperationsPerInvoke = Rows)]
    public Task Longs() => WriteAsync(_keys, "Id");

    /// <summary>The strings written: a row.</summary>
    [Benchmark(OperationsPerInvoke = Rows)]
    public Task Texts() => WriteAsync(_words, "Text");

    private static async Task WriteAsync<TRecord>(TRecord[] rows, string column)
        where TRecord : IVortexRecord<TRecord>
    {
        ParquetWriteOptions options = new ParquetWriteOptions
        {
            Compression = ParquetCompression.Uncompressed,
            Hints = new Dictionary<string, ParquetEncodingHint> { [column] = ParquetEncodingHint.Plain },
            BloomFilters = new Dictionary<string, double> { [column] = 0.01 },
        };
        await using ParquetFileWriter writer = VortexSession.Default.CreateParquetWriter(PipeWriter.Create(Stream.Null), TRecord.Schema, options);
        await writer.WriteAsync<TRecord>(rows, CancellationToken.None).ConfigureAwait(false);
        await writer.CompleteAsync(CancellationToken.None).ConfigureAwait(false);
    }
}
