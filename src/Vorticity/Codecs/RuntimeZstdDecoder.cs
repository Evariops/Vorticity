using System;
using System.Buffers;
using System.IO;
using System.IO.Compression;

namespace Vorticity.Codecs;

/// <summary>
/// Decompresses zstd frames with the runtime's decoder, libzstd, answering as ManagedCompressions' decompressor does: a frame
/// a call, a status rather than an exception for what it refuses.
/// </summary>
/// <remarks>
/// <para>
/// The runtime's decoder is a streaming one. A frame that declares its content's size and fits its destination is decoded
/// there directly; another, or the start of one, goes through a window of the frame's own size in native memory, which
/// libzstd holds to 128 MiB: a frame of a longer window (<c>zstd --long</c>) is refused then, where the managed one reads it.
/// </para>
/// <para>The native state is freed by its handle's finalizer when the decoder is let go of.</para>
/// </remarks>
internal sealed class RuntimeZstdDecoder
{
    private readonly ZstandardDecoder _plain = new ZstandardDecoder();

    // The decoder of the dictionary given last, and that dictionary, a copy: a node's frames are given the same one.
    private ZstandardDecoder? _withDictionary;
    private ZstandardDictionary? _dictionary;

    /// <summary>As <see cref="ZstdFrameDecoder.Decompress(ReadOnlySpan{byte}, Span{byte}, ReadOnlySpan{byte}, out int, out int)"/>.</summary>
    internal OperationStatus Decompress(
        ReadOnlySpan<byte> source, Span<byte> destination, ReadOnlySpan<byte> dictionary, out int bytesConsumed, out int bytesWritten)
    {
        // The runtime's decoder answers an empty destination without reading the frame, which may hold nothing.
        Span<byte> room = destination.IsEmpty ? stackalloc byte[1] : destination;
        OperationStatus status = Decode(source, room, dictionary, out bytesConsumed, out bytesWritten);
        if (status == OperationStatus.Done && bytesWritten > destination.Length)
        {
            status = OperationStatus.DestinationTooSmall;
        }

        if (status != OperationStatus.Done)
        {
            bytesConsumed = 0;
            bytesWritten = 0;
        }

        return status;
    }

    /// <summary>As <see cref="ZstdFrameDecoder.DecompressPrefix"/>.</summary>
    internal OperationStatus DecompressPrefix(ReadOnlySpan<byte> source, Span<byte> destination, ReadOnlySpan<byte> dictionary, out int bytesWritten)
    {
        if (destination.IsEmpty)
        {
            bytesWritten = 0;
            return OperationStatus.Done;
        }

        OperationStatus status = Decode(source, destination, dictionary, out _, out bytesWritten);
        if (status == OperationStatus.DestinationTooSmall && bytesWritten == destination.Length)
        {
            return OperationStatus.Done;
        }

        if (status != OperationStatus.Done)
        {
            bytesWritten = 0;
        }

        return status;
    }

    // One frame, or as much of it as the destination holds; the counts are what was read and written, whatever the status.
    private OperationStatus Decode(ReadOnlySpan<byte> source, Span<byte> destination, ReadOnlySpan<byte> dictionary, out int consumed, out int written)
    {
        consumed = 0;
        written = 0;
        ZstandardDecoder? decoder = null;
        try
        {
            decoder = dictionary.IsEmpty ? _plain : With(dictionary);
            return decoder.Decompress(source, destination, out consumed, out written);
        }
        catch (IOException)
        {
            // A dictionary of the zstd format whose tables are invalid, or a frame that streams through too long a window. Native
            // memory that is not granted is an OutOfMemoryException, which goes to the caller.
            return OperationStatus.InvalidData;
        }
        catch (InvalidDataException)
        {
            // A frame of another dictionary than the one given, or of one where none is.
            return OperationStatus.InvalidData;
        }
        finally
        {
            decoder?.Reset();
        }
    }

    private ZstandardDecoder With(ReadOnlySpan<byte> dictionary)
    {
        if (_withDictionary is { } kept && _dictionary!.Data.Span.SequenceEqual(dictionary))
        {
            return kept;
        }

        _withDictionary?.Dispose();
        _dictionary?.Dispose();
        _withDictionary = null;
        _dictionary = null;
        ZstandardDictionary loaded = ZstandardDictionary.Create(dictionary);
        _dictionary = loaded;
        return _withDictionary = new ZstandardDecoder(loaded);
    }
}
