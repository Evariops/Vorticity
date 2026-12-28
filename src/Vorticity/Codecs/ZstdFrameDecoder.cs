using System;
using System.Buffers;
using ManagedCompressions.Zstd;

namespace Vorticity.Codecs;

/// <summary>
/// Decompresses zstd frames, one a call: with ManagedCompressions' decompressor, or with the runtime's in the processes that
/// one refuses (<see cref="ManagedCodecs"/>).
/// </summary>
internal sealed class ZstdFrameDecoder
{
    private readonly ZstdDecompressor? _managed;
    private readonly RuntimeZstdDecoder? _runtime;

    internal ZstdFrameDecoder()
    {
        if (ManagedCodecs.Run)
        {
            _managed = new ZstdDecompressor();
        }
        else
        {
            _runtime = new RuntimeZstdDecoder();
        }
    }

    /// <summary>The content size the header of the frame that starts <paramref name="source"/> declares; false when it declares none, or is no header.</summary>
    internal static bool TryGetFrameContentSize(ReadOnlySpan<byte> source, out ulong size) => ZstdDecompressor.TryGetFrameContentSize(source, out size);

    /// <summary>
    /// Decompresses the frame that starts <paramref name="source"/> into the start of <paramref name="destination"/>; what
    /// follows the frame is left alone. The counts are 0 unless the frame is decoded.
    /// </summary>
    internal OperationStatus Decompress(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesConsumed, out int bytesWritten) =>
        ManagedCodecs.Run
            ? _managed!.Decompress(source, destination, out bytesConsumed, out bytesWritten)
            : _runtime!.Decompress(source, destination, default, out bytesConsumed, out bytesWritten);

    /// <summary>
    /// As <see cref="Decompress(ReadOnlySpan{byte}, Span{byte}, out int, out int)"/>, with <paramref name="dictionary"/>: one in the
    /// zstd format, or any other bytes as raw content; empty for none. What is built from it serves the next calls that give the same.
    /// </summary>
    internal OperationStatus Decompress(
        ReadOnlySpan<byte> source, Span<byte> destination, ReadOnlySpan<byte> dictionary, out int bytesConsumed, out int bytesWritten) =>
        ManagedCodecs.Run
            ? _managed!.Decompress(source, destination, dictionary, out bytesConsumed, out bytesWritten)
            : _runtime!.Decompress(source, destination, dictionary, out bytesConsumed, out bytesWritten);

    /// <summary>
    /// Decompresses the start of the frame that starts <paramref name="source"/>: as much of its content as
    /// <paramref name="destination"/> holds, or all of it when it is shorter. Nothing past that is checked.
    /// </summary>
    internal OperationStatus DecompressPrefix(ReadOnlySpan<byte> source, Span<byte> destination, ReadOnlySpan<byte> dictionary, out int bytesWritten) =>
        ManagedCodecs.Run
            ? _managed!.DecompressPrefix(source, destination, dictionary, out bytesWritten)
            : _runtime!.DecompressPrefix(source, destination, dictionary, out bytesWritten);
}
