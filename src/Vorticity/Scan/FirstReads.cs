using System;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.IO;

namespace Vorticity.Scanning;

/// <summary>
/// The first segments a scan will ask of its file, read ahead of the lane that runs it into the session's cache, where the
/// scan then finds them (<see cref="ScanBuilder.FirstReadsAsync"/>).
/// </summary>
internal sealed class FirstReads : IDisposable
{
    private readonly ISegmentReader _reader;
    private readonly SegmentRequestSet _segments;

    internal FirstReads(ISegmentReader reader, SegmentRequestSet segments, long bytes)
    {
        _reader = reader;
        _segments = segments;
        Bytes = bytes;
    }

    /// <summary>The bytes the read asks of the store.</summary>
    internal long Bytes { get; }

    /// <summary>Reads the segments, which the cache keeps.</summary>
    internal ValueTask ReadAsync(CancellationToken cancellationToken) => _reader.ReadManyAsync(_segments, cancellationToken);

    /// <summary>Lets go of the segments: the cache holds those read.</summary>
    public void Dispose() => _segments.Dispose();
}
