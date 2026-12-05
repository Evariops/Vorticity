// What the device gives reads the system cache does not hold, by the way they are made. Reads of 4 KiB or 64 KiB at drawn
// places of an 8 GiB file of random bytes, without the system cache (unbuffered), so that every one goes to the device,
// with 16, 64 or 256 in flight. Own: the library's overlapped reads (OverlappedReads), each a slot the process keeps,
// ended by the completion port. Port: the framework's asynchronous read of a handle opened for asynchronous I/O. Pool: a
// synchronous read in place on a thread of the pool, of the same handle. Serial: the same, of a handle opened for
// synchronous I/O, whose reads Windows runs one at a time. Windows only. The file lies where VORTICITY_COLD_FILE says,
// E:/ab/lane/cold.bin by default, made once and kept.
using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;

using BenchmarkDotNet.Attributes;

using Microsoft.Win32.SafeHandles;

using Vorticity.IO;

namespace Vorticity.Benchmarks.Audit;

/// <summary>Reads of a cold file with many in flight: the library's overlapped reads, the framework's, the pool in place.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
[SupportedOSPlatform("windows")]
public partial class AuditColdReadDepthBenchmarks
{
    private const long FileBytes = 8L << 30;
    private const int Reads = 8_192;
    private const int Sector = 4096;

    // FILE_FLAG_NO_BUFFERING: reads that bypass the system cache.
    private const FileOptions NoBuffering = (FileOptions)0x20000000;

    private SafeFileHandle _sync = null!;
    private SafeFileHandle _overlapped = null!;
    private SafeFileHandle _own = null!;
    private ThreadPoolBoundHandle _bound = null!;
    private bool _skips;
    private byte[][] _arrays = [];
    private Memory<byte>[] _buffers = [];
    private long[] _offsets = [];
    private int _next;

    /// <summary>How the reads are made.</summary>
    [Params("Own", "Port", "Pool", "Serial")]
    public string Mode { get; set; } = "Own";

    /// <summary>The reads in flight at once.</summary>
    [Params(16, 64, 256)]
    public int InFlight { get; set; }

    /// <summary>The bytes a read reads.</summary>
    [Params(4096, 65536)]
    public int Size { get; set; }

    /// <summary>Makes the file if it is missing, opens it without the cache three ways, and draws the places.</summary>
    [GlobalSetup]
    public void Setup()
    {
        string path = Environment.GetEnvironmentVariable("VORTICITY_COLD_FILE") ?? "E:/ab/lane/cold.bin";
        Make(path);
        _sync = System.IO.File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, NoBuffering);
        _overlapped = System.IO.File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, NoBuffering | FileOptions.Asynchronous);
        _own = OpenUnbound(path);
        _bound = OverlappedReads.Bind(_own, out _skips);

        // Each reader's buffer at a sector's boundary, as a read without the cache asks.
        _arrays = new byte[InFlight][];
        _buffers = new Memory<byte>[InFlight];
        for (int c = 0; c < InFlight; c++)
        {
            _arrays[c] = GC.AllocateArray<byte>(Size + Sector, pinned: true);
            int skew = (int)((Sector - (AddressOf(_arrays[c]) % Sector)) % Sector);
            _buffers[c] = _arrays[c].AsMemory(skew, Size);
        }

        Random random = new Random(97);
        _offsets = new long[Reads];
        for (int i = 0; i < Reads; i++)
        {
            _offsets[i] = random.NextInt64(FileBytes / Size) * Size;
        }
    }

    /// <summary>Closes the handles.</summary>
    [GlobalCleanup]
    public void Cleanup()
    {
        _bound.Dispose();
        _own.Dispose();
        _sync.Dispose();
        _overlapped.Dispose();
    }

    /// <summary>Every read, <see cref="InFlight"/> at once, each reader taking the next as it ends one; by read.</summary>
    [Benchmark(OperationsPerInvoke = Reads)]
    public void Read()
    {
        _next = 0;
        Task[] readers = new Task[InFlight];
        for (int c = 0; c < InFlight; c++)
        {
            int reader = c;
            readers[c] = Mode switch
            {
                "Pool" => Task.Run(() => InPlace(_overlapped, reader)),
                "Serial" => Task.Run(() => InPlace(_sync, reader)),
                "Port" => PortAsync(reader),
                _ => OwnAsync(reader),
            };
        }

        Task.WhenAll(readers).GetAwaiter().GetResult();
    }

    private async Task OwnAsync(int reader)
    {
        for (int i = Interlocked.Increment(ref _next) - 1; i < Reads; i = Interlocked.Increment(ref _next) - 1)
        {
            if (await OverlappedReads.ReadAsync(_own, _bound, _skips, _buffers[reader], _offsets[i], CancellationToken.None).ConfigureAwait(false) != Size)
            {
                throw new InvalidOperationException("A read ended short.");
            }
        }
    }

    private async Task PortAsync(int reader)
    {
        for (int i = Interlocked.Increment(ref _next) - 1; i < Reads; i = Interlocked.Increment(ref _next) - 1)
        {
            if (await RandomAccess.ReadAsync(_overlapped, _buffers[reader], _offsets[i]).ConfigureAwait(false) != Size)
            {
                throw new InvalidOperationException("A read ended short.");
            }
        }
    }

    private void InPlace(SafeFileHandle handle, int reader)
    {
        for (int i = Interlocked.Increment(ref _next) - 1; i < Reads; i = Interlocked.Increment(ref _next) - 1)
        {
            if (RandomAccess.Read(handle, _buffers[reader].Span, _offsets[i]) != Size)
            {
                throw new InvalidOperationException("A read ended short.");
            }
        }
    }

    /// <summary>The file opened for overlapped reads without the cache, bound to no completion port.</summary>
    private static unsafe SafeFileHandle OpenUnbound(string path)
    {
        const uint GenericRead = 0x80000000;
        const uint ShareReadWrite = 1 | 2;
        const uint OpenExisting = 3;
        const uint Overlapped = 0x40000000;
        const uint Unbuffered = 0x20000000;
        SafeFileHandle handle = CreateFile(Path.GetFullPath(path), GenericRead, ShareReadWrite, IntPtr.Zero, OpenExisting, Overlapped | Unbuffered, IntPtr.Zero);
        return handle.IsInvalid ? throw new IOException($"CreateFileW failed: {Marshal.GetLastPInvokeError()}") : handle;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    /// <summary>Writes the file of random bytes once: bytes never written may be served without the device reading them.</summary>
    private static void Make(string path)
    {
        if (System.IO.File.Exists(path) && new FileInfo(path).Length == FileBytes)
        {
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        byte[] chunk = new byte[16 << 20];
        Random random = new Random(89);
        using FileStream stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 0);
        for (long written = 0; written < FileBytes; written += chunk.Length)
        {
            random.NextBytes(chunk);
            stream.Write(chunk);
        }
    }

    private static unsafe nuint AddressOf(byte[] array) => (nuint)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(array));
}
