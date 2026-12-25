using System;

namespace Vorticity.Codecs;

/// <summary>Which zstd and LZ4 this process runs.</summary>
/// <remarks>
/// ManagedCompressions' codecs refuse a 32-bit process: they compare pointers moved by lengths the input declares, and a
/// 32-bit address may wrap around. There, zstd is the runtime's libzstd (<see cref="RuntimeZstdDecoder"/>,
/// <see cref="RuntimeZstdEncoder"/>) and LZ4's blocks go through a codec that counts from the start of its spans
/// (<see cref="SpanLz4"/>). Every file one reads the other wrote; the frames and blocks are not the same bytes.
/// </remarks>
internal static class ManagedCodecs
{
    /// <summary>Whether ManagedCompressions' codecs run here: a constant to the JIT and to Native AOT, so the branch not taken costs nothing.</summary>
    internal static bool Run => IntPtr.Size == sizeof(long);
}
