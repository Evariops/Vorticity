// What GZIP costs a Parquet page as a write compresses it, at zlib's level 6: a page of 64 KiB or 1 MiB of log-like text,
// the codec's state made for the page and given back after it.
using System;
using System.Text;

using BenchmarkDotNet.Attributes;

using Vorticity.Parquet.Codecs;
using Vorticity.Parquet.Metadata;

namespace Vorticity.Benchmarks.Audit;

/// <summary>A page compressed by GZIP.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public class AuditGzipPageBenchmarks
{
    private byte[] _page = [];
    private byte[] _into = [];

    /// <summary>The page's bytes.</summary>
    [Params(65_536, 1_048_576)]
    public int Bytes { get; set; }

    /// <summary>Draws the page.</summary>
    [GlobalSetup]
    public void Setup()
    {
        Random random = new Random(311);
        string[] words = ["GET", "POST", "/api/v1/items", "/health", "200", "404", "user", "session", "ms", "ok", "error", "timeout"];
        StringBuilder text = new StringBuilder(Bytes + 64);
        while (text.Length < Bytes)
        {
            text.Append(words[random.Next(words.Length)]).Append(' ').Append(random.Next(100_000)).Append(' ');
        }

        _page = Encoding.ASCII.GetBytes(text.ToString(0, Bytes));
        _into = new byte[PageCodecs.MaxCompressedLength(CompressionCodec.Gzip, Bytes)];
    }

    /// <summary>The page compressed: a byte.</summary>
    [Benchmark]
    public int Compress() => PageCodecs.Compress(CompressionCodec.Gzip, 6, _page, _into, null);
}
