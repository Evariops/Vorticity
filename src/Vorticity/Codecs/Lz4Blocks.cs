using System;
using ManagedCompressions.Lz4;

namespace Vorticity.Codecs;

/// <summary>
/// LZ4's blocks, without a frame: with ManagedCompressions' codec, or with <see cref="SpanLz4"/> in the processes that one
/// refuses (<see cref="ManagedCodecs"/>).
/// </summary>
internal static class Lz4Blocks
{
    /// <summary>The most bytes a block of <paramref name="length"/> bytes of content takes.</summary>
    internal static int MaxCompressedLength(int length) => Lz4Block.MaxCompressedLength(length);

    /// <summary>Compresses <paramref name="source"/> into one block of <paramref name="destination"/>, which holds <see cref="MaxCompressedLength"/> bytes; its length.</summary>
    internal static int Compress(ReadOnlySpan<byte> source, Span<byte> destination) =>
        ManagedCodecs.Run ? Lz4Block.Compress(source, destination) : SpanLz4.Compress(source, destination);

    /// <summary>Decompresses block <paramref name="source"/>; false when it is corrupt, or its content does not fit <paramref name="destination"/>.</summary>
    internal static bool TryDecompress(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesWritten) =>
        ManagedCodecs.Run
            ? Lz4Block.TryDecompress(source, destination, out bytesWritten)
            : SpanLz4.TryDecompress(source, destination, out bytesWritten);
}
