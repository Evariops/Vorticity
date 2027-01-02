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
    /// <remarks>
    /// A frame whose level's tables the process has no memory for is compressed at a lower one: larger, and as readable. The
    /// tables of level 19 are tens of megabytes a lane, and a file written on eight lanes of a 32-bit process failed for them.
    /// </remarks>
    /// <exception cref="OutOfMemoryException">The process has not even the tables of <see cref="LeastLevel"/>.</exception>
    internal OperationStatus Compress(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesConsumed, out int bytesWritten)
    {
        if (_lower is null)
        {
            try
            {
                return CompressHere(source, destination, out bytesConsumed, out bytesWritten);
            }
            catch (OutOfMemoryException)
            {
                // What the process keeps for its next work goes first, the compressors kept among it.
                QueryMemoryBudget.Process.MakeRoom();
            }

            try
            {
                return CompressHere(source, destination, out bytesConsumed, out bytesWritten);
            }
            catch (OutOfMemoryException) when (Level > LeastLevel)
            {
                // And the next frames too: each would have the whole process collected, for tables it has no room for.
                _lower = new ZstdFrameEncoder(Level > DefaultLevel ? DefaultLevel : LeastLevel) { Allocates = Allocates };
            }
        }

        return _lower.Compress(source, destination, out bytesConsumed, out bytesWritten);
    }

    // The compressor that took over at a lower level, once there was no memory for this one's tables; null before.
    private ZstdFrameEncoder? _lower;

    /// <summary>Whether its frames are compressed at a lower level than its own: it serves the file it was rented for, and no other.</summary>
    internal bool IsLowered => _lower is not null;

    /// <summary>The level whose tables are among the smallest, which a frame is compressed at last.</summary>
    internal const int LeastLevel = 1;

    /// <summary>Told the level a frame is about to be compressed at: where a test has the memory refused. Null outside one.</summary>
    internal Action<int>? Allocates { get; init; }

    private OperationStatus CompressHere(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesConsumed, out int bytesWritten)
    {
        Allocates?.Invoke(Level);
        return ManagedCodecs.Run
            ? _managed!.Compress(source, destination, out bytesConsumed, out bytesWritten)
            : _runtime!.Compress(source, destination, out bytesConsumed, out bytesWritten);
    }
}
