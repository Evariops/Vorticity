// What a region read from the session's disk cache costs handed over as its own owner (a lone read's form) and as the
// owner of the memory it lies in with its view (a request set's form).
//
// A cache in a temporary directory holds 4,096 regions of 1 KiB, 64 an object, written, flushed and mapped by a first
// pass. Each operation reads every region once, a hit, from one thread.
using System;
using System.IO;

using BenchmarkDotNet.Attributes;

using Vorticity.Buffers;
using Vorticity.Indexes;

namespace Vorticity.Benchmarks.Audit;

/// <summary>Hits of the disk cache, as a region's own owner and as a view.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public class AuditSynopsisViewsBenchmarks
{
    private const int RegionsPerObject = 64;
    private const int RegionBytes = 1_024;
    private const int Regions = 4_096;

    private string _directory = null!;
    private SynopsisCache _cache = null!;
    private (UInt128 Uid, IndexSegment Region)[] _regions = null!;

    /// <summary>Writes the regions, flushes and maps them.</summary>
    [GlobalSetup]
    public void Setup()
    {
        _directory = Path.Combine(Path.GetTempPath(), $"vorticity-audit-views-{Guid.NewGuid():N}");
        _cache = new SynopsisCache(_directory, 256L << 20);
        _regions = new (UInt128, IndexSegment)[Regions];
        byte[] bytes = new byte[RegionBytes];
        Random random = new Random(5);
        for (int o = 0; o < Regions / RegionsPerObject; o++)
        {
            UInt128 uid = new UInt128((ulong)random.NextInt64(), (ulong)random.NextInt64());
            for (int r = 0; r < RegionsPerObject; r++)
            {
                random.NextBytes(bytes);
                IndexSegment region = new IndexSegment((ulong)(r * RegionBytes * 4), RegionBytes, 6, System.IO.Hashing.XxHash3.HashToUInt64(bytes));
                _cache.Admit(uid, region, bytes);
                _regions[(o * RegionsPerObject) + r] = (uid, region);
            }
        }

        _cache.FlushAsync().AsTask().GetAwaiter().GetResult();
        Console.WriteLine($"// {Owners()} hits, {Views()} as views");
    }

    /// <summary>Drops the cache and its directory.</summary>
    [GlobalCleanup]
    public void Cleanup()
    {
        _cache.DisposeAsync().AsTask().GetAwaiter().GetResult();
        Directory.Delete(_directory, recursive: true);
    }

    /// <summary>Each region as an owner of its own, let go, by region.</summary>
    [Benchmark(OperationsPerInvoke = Regions)]
    public int Owners()
    {
        int hits = 0;
        foreach ((UInt128 uid, IndexSegment region) in _regions)
        {
            if (_cache.ReadAsync(uid, region).GetAwaiter().GetResult() is { } owner)
            {
                owner.Release();
                hits++;
            }
        }

        return hits;
    }

    /// <summary>Each region as the owner of its memory and its view, let go, by region.</summary>
    [Benchmark(OperationsPerInvoke = Regions)]
    public int Views()
    {
        int hits = 0;
        foreach ((UInt128 uid, IndexSegment region) in _regions)
        {
            if (_cache.ReadViewAsync(uid, region).GetAwaiter().GetResult() is { Owner: { } owner } view)
            {
                hits += view.Buffer.Length > 0 ? 1 : 0;
                owner.Release();
            }
        }

        return hits;
    }
}
