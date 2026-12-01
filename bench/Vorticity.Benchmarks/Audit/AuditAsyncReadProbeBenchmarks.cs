// What a positional read of a local file costs synchronously and through the system's completion port: reads of 4 KiB
// at drawn offsets of a 64 MiB file the system cache holds, one at a time or 16 started together and awaited after.
// A probe for the design of asynchronous local reads, not a bench of the library: the framework's own calls.
using System;
using System.IO;
using System.Threading.Tasks;

using BenchmarkDotNet.Attributes;

using Microsoft.Win32.SafeHandles;

namespace Vorticity.Benchmarks.Audit;

/// <summary>Positional reads of a cached file, synchronous and overlapped.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public class AuditAsyncReadProbeBenchmarks
{
    private const int FileBytes = 64 << 20;
    private const int ReadBytes = 4096;
    private const int Reads = 1_024;

    private string _path = "";
    private SafeFileHandle _sync = null!;
    private SafeFileHandle _async = null!;
    private long[] _offsets = [];
    private byte[] _buffers = [];
    private readonly ValueTask<int>[] _pending = new ValueTask<int>[16];

    /// <summary>Reads started together before the first is awaited.</summary>
    [Params(1, 16)]
    public int Batch { get; set; }

    /// <summary>Writes the file, reads it once into the system cache and draws the offsets.</summary>
    [GlobalSetup]
    public void Setup()
    {
        Random random = new Random(71);
        byte[] bytes = new byte[FileBytes];
        random.NextBytes(bytes);
        _path = Path.Combine(Path.GetTempPath(), $"vorticity-audit-async-read-{Guid.NewGuid():N}.bin");
        System.IO.File.WriteAllBytes(_path, bytes);
        _sync = System.IO.File.OpenHandle(_path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.RandomAccess);
        _async = System.IO.File.OpenHandle(_path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.RandomAccess | FileOptions.Asynchronous);
        RandomAccess.Read(_sync, bytes, 0);
        _offsets = new long[Reads];
        for (int i = 0; i < Reads; i++)
        {
            _offsets[i] = (long)random.Next(FileBytes / ReadBytes) * ReadBytes;
        }

        _buffers = GC.AllocateUninitializedArray<byte>(16 * ReadBytes, pinned: true);

        // How many overlapped reads of a cached file end within the call.
        int inline = 0;
        for (int i = 0; i < Reads; i++)
        {
            ValueTask<int> read = RandomAccess.ReadAsync(_async, _buffers.AsMemory(0, ReadBytes), _offsets[i]);
            inline += read.IsCompleted ? 1 : 0;
            read.AsTask().GetAwaiter().GetResult();
        }

        Console.WriteLine($"// overlapped reads ended within the call: {inline} of {Reads}");
        _lane = new ProbeLane(this);
    }

    /// <summary>Closes and deletes the file.</summary>
    [GlobalCleanup]
    public void Cleanup()
    {
        _lane.Dispose();
        _sync.Dispose();
        _async.Dispose();
        System.IO.File.Delete(_path);
    }

    /// <summary>Each read through the synchronous handle, by read.</summary>
    [Benchmark(OperationsPerInvoke = Reads)]
    public int Synchronous()
    {
        int total = 0;
        for (int i = 0; i < Reads; i++)
        {
            total += RandomAccess.Read(_sync, _buffers.AsSpan((i % 16) * ReadBytes, ReadBytes), _offsets[i]);
        }

        return total;
    }

    /// <summary>
    /// Reads through the synchronous handle on a thread of the probe's own, outside the pool, <see cref="Batch"/> at a time,
    /// the caller awaiting each batch: what an I/O lane costs, a hop a batch.
    /// </summary>
    [Benchmark(OperationsPerInvoke = Reads)]
    public int Lane() => LaneAsync().GetAwaiter().GetResult();

    private async Task<int> LaneAsync()
    {
        int total = 0;
        for (int i = 0; i < Reads; i += Batch)
        {
            total += await _lane.ReadAsync(i, Batch).ConfigureAwait(false);
        }

        return total;
    }

    private ProbeLane _lane = null!;

    /// <summary>A thread of its own that reads a batch synchronously when asked, and completes what the caller awaits.</summary>
    private sealed class ProbeLane : IDisposable
    {
        private readonly AuditAsyncReadProbeBenchmarks _owner;
        private readonly System.Threading.Thread _thread;
        private readonly System.Threading.SemaphoreSlim _asked = new System.Threading.SemaphoreSlim(0);
        private System.Threading.Tasks.Sources.ManualResetValueTaskSourceCore<int> _done = new() { RunContinuationsAsynchronously = true };
        private readonly Source _source;
        private int _first;
        private int _count;
        private volatile bool _stop;

        internal ProbeLane(AuditAsyncReadProbeBenchmarks owner)
        {
            _owner = owner;
            _source = new Source(this);
            _thread = new System.Threading.Thread(Run) { IsBackground = true, Name = "probe I/O lane" };
            _thread.Start();
        }

        internal ValueTask<int> ReadAsync(int first, int count)
        {
            _first = first;
            _count = count;
            _done.Reset();
            _asked.Release();
            return new ValueTask<int>(_source, _done.Version);
        }

        private void Run()
        {
            while (true)
            {
                _asked.Wait();
                if (_stop)
                {
                    return;
                }

                int total = 0;
                for (int b = 0; b < _count; b++)
                {
                    total += RandomAccess.Read(_owner._sync, _owner._buffers.AsSpan(b * ReadBytes, ReadBytes), _owner._offsets[_first + b]);
                }

                _done.SetResult(total);
            }
        }

        public void Dispose()
        {
            _stop = true;
            _asked.Release();
            _thread.Join();
        }

        private sealed class Source(ProbeLane lane) : System.Threading.Tasks.Sources.IValueTaskSource<int>
        {
            public int GetResult(short token) => lane._done.GetResult(token);

            public System.Threading.Tasks.Sources.ValueTaskSourceStatus GetStatus(short token) => lane._done.GetStatus(token);

            public void OnCompleted(Action<object?> continuation, object? state, short token, System.Threading.Tasks.Sources.ValueTaskSourceOnCompletedFlags flags) =>
                lane._done.OnCompleted(continuation, state, token, flags);
        }
    }

    /// <summary>Reads through the overlapped handle, <see cref="Batch"/> started together then awaited, by read.</summary>
    [Benchmark(OperationsPerInvoke = Reads)]
    public int Overlapped() => OverlappedAsync().GetAwaiter().GetResult();

    private async Task<int> OverlappedAsync()
    {
        int total = 0;
        for (int i = 0; i < Reads; i += Batch)
        {
            for (int b = 0; b < Batch; b++)
            {
                _pending[b] = RandomAccess.ReadAsync(_async, _buffers.AsMemory(b * ReadBytes, ReadBytes), _offsets[i + b]);
            }

            for (int b = 0; b < Batch; b++)
            {
                total += await _pending[b].ConfigureAwait(false);
            }
        }

        return total;
    }
}
