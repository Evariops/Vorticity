using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using Vorticity.Execution;

namespace Vorticity.IO;

/// <summary>
/// A read of a whole destination from a file handle at an offset, which no thread waits for: Linux serves on the caller's
/// thread what its page cache holds (<c>preadv2</c> with <c>RWF_NOWAIT</c>), and the rest is the system's asynchronous
/// read (<see cref="NativeFile.ReadAsync"/>): the completion port on Windows for a handle opened for asynchronous reads, the
/// framework's on Linux until io_uring serves it there, a <c>pread</c> on a thread of the pool from a frame the process keeps
/// on macOS. What reads files it opens itself, a cache's directory, a local object store, reads through it.
/// </summary>
internal static class FileReads
{
    /// <summary>
    /// Whether <paramref name="destination"/> was read whole from <paramref name="offset"/> of <paramref name="handle"/>:
    /// false when the file ended first. The handle and the memory stay the caller's, and must stay valid, until the read
    /// ends; a failure of the system's is thrown. Ends in the call when Linux's cache holds every byte.
    /// </summary>
    internal static ValueTask<bool> ReadWholeAsync(SafeFileHandle handle, Memory<byte> destination, long offset)
    {
        if (destination.IsEmpty)
        {
            return new ValueTask<bool>(true);
        }

        int read = NativeFile.TryReadWithoutWaiting(handle, destination.Span, offset);
        return read == destination.Length
            ? new ValueTask<bool>(true)
            : ReadRestAsync(handle, destination, offset, Math.Max(read, 0));
    }

    /// <summary>The destination's bytes from <paramref name="done"/> on, read by the system's asynchronous read: false when the file ends first.</summary>
    [AsyncMethodBuilder(typeof(KeptAsyncMethodBuilder<>))]
    private static async ValueTask<bool> ReadRestAsync(SafeFileHandle handle, Memory<byte> destination, long offset, int done)
    {
        while (done < destination.Length)
        {
            int read = await NativeFile.ReadAsync(handle, destination[done..], offset + done, CancellationToken.None).ConfigureAwait(false);
            if (read <= 0)
            {
                return false;
            }

            done += read;
        }

        return true;
    }
}
