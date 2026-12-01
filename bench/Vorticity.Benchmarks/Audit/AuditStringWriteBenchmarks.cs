// What a Parquet write pays a text column's values: staged in their PLAIN form, a length then the bytes, then walked by
// each stage that needs them: the page's bounds, its cuts, a Bloom filter, and the encodings priced against PLAIN.
//
// 262,144 distinct strings of 8 to 40 characters, uncompressed, the encoding the writer prices lowest, into a sink that
// keeps nothing; with and without a Bloom filter at 1 %.
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipelines;
using System.Threading;
using System.Threading.Tasks;

using BenchmarkDotNet.Attributes;

using Vorticity.Parquet;

namespace Vorticity.Benchmarks.Audit;

/// <summary>A text column written.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public partial class AuditStringWriteBenchmarks
{
    private const int Rows = 262_144;

    private Line[] _lines = [];

    /// <summary>Whether the column has a Bloom filter.</summary>
    [Params(false, true)]
    public bool Bloom { get; set; }

    /// <summary>A line of text.</summary>
    [VortexRecord]
    public partial record struct Line(string Text);

    /// <summary>Draws the strings.</summary>
    [GlobalSetup]
    public void Setup()
    {
        Random random = new Random(269);
        _lines = new Line[Rows];
        char[] chars = new char[40];
        for (int i = 0; i < Rows; i++)
        {
            int length = random.Next(8, 41);
            for (int c = 0; c < length; c++)
            {
                chars[c] = (char)('a' + random.Next(26));
            }

            _lines[i] = new Line(new string(chars, 0, length));
        }
    }

    /// <summary>The strings written: a row.</summary>
    [Benchmark(OperationsPerInvoke = Rows)]
    public async Task Write()
    {
        ParquetWriteOptions options = new ParquetWriteOptions
        {
            Compression = ParquetCompression.Uncompressed,
            BloomFilters = Bloom ? new Dictionary<string, double> { ["Text"] = 0.01 } : null,
        };
        await using ParquetFileWriter writer = VortexSession.Default.CreateParquetWriter(PipeWriter.Create(Stream.Null), Line.Schema, options);
        await writer.WriteAsync<Line>(_lines, CancellationToken.None).ConfigureAwait(false);
        await writer.CompleteAsync(CancellationToken.None).ConfigureAwait(false);
    }
}
