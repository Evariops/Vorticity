using System;
using System.Buffers;
using ManagedCompressions.Zstd;

namespace Vorticity.Codecs;

/// <summary>
/// Compresses zstd frames at one level, one a call: with ManagedCompressions' compressor, or with the runtime's in the
/// processes that one refuses (<see cref="ManagedCodecs"/>). A frame does not depend on what was compressed before it, and its
/// header declares its content's size.
/// </summary>
internal sealed class ZstdFrameEncoder
{
    /// <summary>The level a writer that names none compresses at.</summary>
    internal const int DefaultLevel = ZstdCompressor.DefaultLevel;

    private readonly ZstdCompressor? _managed;
    private readonly RuntimeZstdEncoder? _runtime;

    /// <summary>An encoder at <paramref name="level"/>.</summary>
    /// <param name="level">A level between <see cref="ZstdCompressor.MinLevel"/> and <see cref="ZstdCompressor.MaxLevel"/>.</param>
    internal ZstdFrameEncoder(int level)
    {
        Level = level;
        if (ManagedCodecs.Run)
        {
            _managed = new ZstdCompressor(level);
        }
        else
        {
            _runtime = new RuntimeZstdEncoder(level);
        }
    }

    /// <summary>The level the frames are compressed at.</summary>
    internal int Level { get; }

    /// <summary>The most bytes a frame of <paramref name="length"/> bytes of content takes.</summary>
    internal static int GetMaxCompressedLength(int length) => ZstdCompressor.GetMaxCompressedLength(length);

    /// <summary>
    /// Compresses <paramref name="source"/> into one frame at the start of <paramref name="destination"/>;
    /// <see cref="OperationStatus.DestinationTooSmall"/>, and counts of 0, when it does not fit there.
    /// </summary>
    internal OperationStatus Compress(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesConsumed, out int bytesWritten) =>
        ManagedCodecs.Run
            ? _managed!.Compress(source, destination, out bytesConsumed, out bytesWritten)
            : _runtime!.Compress(source, destination, out bytesConsumed, out bytesWritten);
}
