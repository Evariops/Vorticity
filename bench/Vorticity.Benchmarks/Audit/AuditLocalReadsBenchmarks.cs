// What a local file's reader costs a segment it reads without a mapping: segments of 4 KiB at drawn places of a 64 MiB
// file the system cache holds, too far apart to be read as one, asked one at a time or 16 at once. The reader reads
// positionally throughout (Windows when the session keeps no mapping), or before a scan's plan has the file mapped.
using System;
using System.IO;
using System.Threading;

using BenchmarkDotNet.Attributes;

using Vorticity.IO;
using Vorticity.Serialization.Schemas;

namespace Vorticity.Benchmarks.Audit;

/// <summary>Segments read by a local file's reader without a mapping.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public class AuditLocalReadsBenchmarks
{
    private const int FileBytes = 64 << 20;
    private const int SegmentBytes = 4096;
    private const int Reads = 1_024;

    private string _path = "";
    private LocalFileSource _source = null!;
    private MappedFileCache? _mappings;
    private ulong[] _offsets = [];
    private readonly SegmentRequestSet _set = new SegmentRequestSet(16);

    /// <summary>How the reader reads: positionally throughout, or before the file is mapped.</summary>
    [Params("Positional", "Unmapped")]
    public string Mode { get; set; } = "Positional";

    /// <summary>Segments asked at once.</summary>
    [Params(1, 16)]
    public int Batch { get; set; }

    /// <summary>Writes the file, reads it once into the system cache, opens the reader and draws the segments.</summary>
    [GlobalSetup]
    public void Setup()
    {
        Random random = new Random(73);
        byte[] bytes = new byte[FileBytes];
        random.NextBytes(bytes);
        _path = Path.Combine(Path.GetTempPath(), $"vorticity-audit-local-reads-{Guid.NewGuid():N}.bin");
        System.IO.File.WriteAllBytes(_path, bytes);
        _ = System.IO.File.ReadAllBytes(_path);
        _mappings = Mode == "Positional" ? null : new MappedFileCache(4);
        _source = LocalFileSource.Open(_path, _mappings);
        _offsets = new ulong[Reads];
        for (int i = 0; i < Reads; i++)
        {
            _offsets[i] = (ulong)random.Next(FileBytes / SegmentBytes) * SegmentBytes;
        }

        Console.WriteLine($"// {Read()} bytes read, mapped: {_source.IsMapped}");
    }

    /// <summary>Closes the reader and deletes the file.</summary>
    [GlobalCleanup]
    public void Cleanup()
    {
        ((ISegmentReader)_source).DisposeAsync().AsTask().GetAwaiter().GetResult();
        _mappings?.Clear();
        _set.Dispose();
        System.IO.File.Delete(_path);
    }

    /// <summary>Every segment read, <see cref="Batch"/> at a time and awaited as a scan awaits them, by segment.</summary>
    [Benchmark(OperationsPerInvoke = Reads)]
    public long Read() => ReadAsync().GetAwaiter().GetResult();

    private async System.Threading.Tasks.Task<long> ReadAsync()
    {
        ISegmentReader reader = _source;
        long bytes = 0;
        for (int n = 0; n < Reads; n += Batch)
        {
            for (int s = 0; s < Batch; s++)
            {
                _set.Add(new SegmentSpec(_offsets[n + s], SegmentBytes, 6, 0, 0));
            }

            await reader.ReadManyAsync(_set, CancellationToken.None).ConfigureAwait(false);
            for (int s = 0; s < Batch; s++)
            {
                bytes += _set.GetBuffer(s).Length;
            }

            _set.Release();
        }

        return bytes;
    }
}
