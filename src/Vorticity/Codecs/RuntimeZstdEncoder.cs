using System;
using System.Buffers;
using System.IO.Compression;

namespace Vorticity.Codecs;

/// <summary>
/// Compresses zstd frames with the runtime's encoder, libzstd, answering as ManagedCompressions' compressor does: a whole frame
/// a call, its content's size in its header.
/// </summary>
/// <remarks>The native state is freed by its handle's finalizer when the encoder is let go of.</remarks>
internal sealed class RuntimeZstdEncoder(int level)
{
    private readonly ZstandardEncoder _encoder = new ZstandardEncoder(level);

    /// <summary>As <see cref="ZstdFrameEncoder.Compress"/>.</summary>
    internal OperationStatus Compress(ReadOnlySpan<byte> source, Span<byte> destination, out int bytesConsumed, out int bytesWritten)
    {
        try
        {
            // The only block of the frame, and its last: libzstd takes the content's size from it.
            OperationStatus status = _encoder.Compress(source, destination, out bytesConsumed, out bytesWritten, isFinalBlock: true);
            if (status != OperationStatus.Done)
            {
                bytesConsumed = 0;
                bytesWritten = 0;
            }

            return status;
        }
        finally
        {
            _encoder.Reset();
        }
    }
}
