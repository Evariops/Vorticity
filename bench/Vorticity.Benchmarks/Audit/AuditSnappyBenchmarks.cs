// What Snappy costs a Parquet page as a write compresses it: 1 MiB of a page's bytes, log-like text (words from a small
// vocabulary, many short literals between matches) or PLAIN doubles of two decimals.
using System;
using System.Runtime.InteropServices;
using System.Text;

using BenchmarkDotNet.Attributes;

using Vorticity.Parquet.Codecs;

namespace Vorticity.Benchmarks.Audit;

/// <summary>A page compressed by Snappy.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public class AuditSnappyBenchmarks
{
    private const int Bytes = 1 << 20;

    private byte[] _page = [];
    private byte[] _into = [];

    /// <summary>What the page holds.</summary>
    [Params("text", "doubles")]
    public string Content { get; set; } = "text";

    /// <summary>Draws the page.</summary>
    [GlobalSetup]
    public void Setup()
    {
        Random random = new Random(307);
        if (Content == "text")
        {
            string[] words = ["GET", "POST", "/api/v1/items", "/health", "200", "404", "user", "session", "ms", "ok", "error", "timeout"];
            StringBuilder text = new StringBuilder(Bytes + 64);
            while (text.Length < Bytes)
            {
                text.Append(words[random.Next(words.Length)]).Append(' ').Append(random.Next(100_000)).Append(' ');
            }

            _page = Encoding.ASCII.GetBytes(text.ToString(0, Bytes));
        }
        else
        {
            double[] values = new double[Bytes / sizeof(double)];
            for (int i = 0; i < values.Length; i++)
            {
                values[i] = Math.Round(random.NextDouble() * 1_000, 2);
            }

            _page = MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
        }

        _into = new byte[Snappy.MaxCompressedLength(Bytes)];
    }

    /// <summary>The page compressed: a byte.</summary>
    [Benchmark(OperationsPerInvoke = Bytes)]
    public int Compress() => Snappy.Compress(_page, _into);
}
