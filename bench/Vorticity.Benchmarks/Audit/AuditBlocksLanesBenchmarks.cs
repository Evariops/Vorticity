// What renting and giving back the working blocks of a batch costs a lane while other lanes do the same: a batch's
// states (8 KiB) and its positions (8 KiB of ints), the sizes every lane of every question asks of one class, each
// block touched at both ends between its rent and its return.
//
// The time is a lane's for one batch (two rents, two returns): flat as lanes are added when they wait for nothing.
using System;
using System.Threading;

using BenchmarkDotNet.Attributes;

using Vorticity.Buffers;

namespace Vorticity.Benchmarks.Audit;

/// <summary>Lanes renting and giving back a batch's blocks at once.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public class AuditBlocksLanesBenchmarks
{
    private const int Batches = 20_000;
    private const int Rows = 8_192;

    private Thread[] _lanes = null!;
    private Barrier _barrier = null!;
    private volatile bool _stop;
    private long _seen;

    /// <summary>The lanes renting at once.</summary>
    [Params(1, 8, 32)]
    public int Lanes { get; set; }

    /// <summary>Starts the lanes.</summary>
    [GlobalSetup]
    public void Setup()
    {
        _barrier = new Barrier(Lanes + 1);
        _lanes = new Thread[Lanes];
        for (int lane = 0; lane < Lanes; lane++)
        {
            _lanes[lane] = new Thread(Run) { IsBackground = true };
            _lanes[lane].Start();
        }
    }

    /// <summary>Stops the lanes.</summary>
    [GlobalCleanup]
    public void Cleanup()
    {
        _stop = true;
        _barrier.SignalAndWait();
        foreach (Thread lane in _lanes)
        {
            lane.Join();
        }
    }

    /// <summary>Every lane's batches, by batch of one lane.</summary>
    [Benchmark(OperationsPerInvoke = Batches)]
    public long Rent()
    {
        _barrier.SignalAndWait();
        _barrier.SignalAndWait();
        return Interlocked.Read(ref _seen);
    }

    /// <summary>One lane's batches on the bench's own thread, no other lane started meanwhile, by batch.</summary>
    [Benchmark(OperationsPerInvoke = Batches)]
    public long Alone() => Batches1();

    private void Run()
    {
        while (true)
        {
            _barrier.SignalAndWait();
            if (_stop)
            {
                return;
            }

            Interlocked.Add(ref _seen, Batches1());
            _barrier.SignalAndWait();
        }
    }

    private static long Batches1()
    {
        {
            long seen = 0;
            for (int b = 0; b < Batches; b++)
            {
                Block<byte> states = Blocks.Rent<byte>(Rows);
                Block<int> positions = Blocks.Rent<int>(Rows / 4);
                states[0] = 1;
                states[Rows - 1] = 2;
                positions[0] = b;
                positions[(Rows / 4) - 1] = b;
                seen += states[0] + positions[0];
                Blocks.Return(positions);
                Blocks.Return(states);
            }

            return seen;
        }
    }
}
