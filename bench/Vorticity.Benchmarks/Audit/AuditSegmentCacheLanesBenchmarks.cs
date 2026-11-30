// What a warm split's lookup in the process's segment cache costs a lane while other lanes look up theirs: each lane
// fills sets of 16 segments the cache holds, then lets the set go, as a scan does for each split. The lanes read files
// of their own, or all one file (its dictionaries and zone maps, which every question shares).
//
// Each file holds 64 segments of 4 KiB in the cache. The time is a lane's for one segment found: flat as lanes are added
// when they share nothing, rising when they wait for each other.
using System;
using System.Threading;

using BenchmarkDotNet.Attributes;

using Vorticity.Buffers;
using Vorticity.IO;
using Vorticity.Serialization.Schemas;

namespace Vorticity.Benchmarks.Audit;

/// <summary>Lanes filling their sets from one segment cache.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public class AuditSegmentCacheLanesBenchmarks
{
    private const int Segments = 64;
    private const int PerSet = 16;
    private const int Sets = 500;

    private SegmentCache _cache = null!;
    private object[] _sources = null!;
    private Thread[] _lanes = null!;
    private Barrier _barrier = null!;
    private volatile bool _stop;
    private long _found;

    /// <summary>The lanes looking up at once.</summary>
    [Params(1, 8, 32)]
    public int Lanes { get; set; }

    /// <summary>Whether every lane reads the same file.</summary>
    [Params(false, true)]
    public bool Shared { get; set; }

    /// <summary>Fills the cache and starts the lanes.</summary>
    [GlobalSetup]
    public void Setup()
    {
        _cache = new SegmentCache(long.MaxValue);
        _sources = new object[Lanes];
        for (int s = 0; s < _sources.Length; s++)
        {
            _sources[s] = new object();
            for (int i = 0; i < Segments; i++)
            {
                BlockOwner owner = MemoryAccount.Caller.Rent(4_096, 64);
                _cache.Add(_sources[s], (long)i * 4_096, owner, owner.Buffer);
                owner.Release();
            }
        }

        _barrier = new Barrier(Lanes + 1);
        _lanes = new Thread[Lanes];
        for (int lane = 0; lane < Lanes; lane++)
        {
            int own = lane;
            _lanes[lane] = new Thread(() => Run(own)) { IsBackground = true };
            _lanes[lane].Start();
        }
    }

    /// <summary>Stops the lanes and empties the cache.</summary>
    [GlobalCleanup]
    public void Cleanup()
    {
        _stop = true;
        _barrier.SignalAndWait();
        foreach (Thread lane in _lanes)
        {
            lane.Join();
        }

        _cache.Clear();
    }

    /// <summary>Every lane's sets, by segment found by one lane.</summary>
    [Benchmark(OperationsPerInvoke = Sets * PerSet)]
    public long Fill()
    {
        _barrier.SignalAndWait();
        _barrier.SignalAndWait();
        return Interlocked.Read(ref _found);
    }

    private void Run(int lane)
    {
        object source = _sources[Shared ? 0 : lane];
        using SegmentRequestSet set = new SegmentRequestSet(PerSet);
        Random random = new Random(lane);
        while (true)
        {
            _barrier.SignalAndWait();
            if (_stop)
            {
                return;
            }

            long found = 0;
            for (int s = 0; s < Sets; s++)
            {
                int first = random.Next(Segments - PerSet);
                for (int i = 0; i < PerSet; i++)
                {
                    set.Add(new SegmentSpec((ulong)((first + i) * 4_096), 4_096, 6, 0, 0));
                }

                if (_cache.Fill(source, set))
                {
                    set.Complete();
                    found += PerSet;
                }

                set.Release();
            }

            Interlocked.Add(ref _found, found);
            _barrier.SignalAndWait();
        }
    }
}
