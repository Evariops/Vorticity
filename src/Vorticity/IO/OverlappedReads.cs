using System;
using System.Buffers;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using Vorticity.Execution;
using Vorticity.Writing;

namespace Vorticity.IO;

/// <summary>
/// The reads of a file opened for asynchronous reads on Windows, each an overlapped read the system's completion port
/// ends: no thread waits for the device, and a read allocates nothing of its own.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="RandomAccess.ReadAsync(SafeFileHandle, Memory{byte}, long, CancellationToken)"/> keeps one source of
/// completion a handle and makes another for every read in flight beside it: 271 bytes a read of 4 KiB in batches of 16.
/// Here the handle's reader binds it to the pool's completion port once (<see cref="Bind"/>), and each read takes a slot
/// the process keeps, its overlapped structure made with it, and awaits its <see cref="LaneSignal{T}"/>, whose waiter
/// resumes on the pool: the 33 bytes a read that ends through the port still costs are that resumption's.
/// </para>
/// <para>
/// The handle is told to queue no completion for a read the system ends in the call (a page its cache holds, where no
/// filter makes it pending): such a read returns its count at once, with no hop and nothing allocated. A read in flight is
/// not cancelled: the token is looked at before it starts, and a read of a local disk ends within the device's latency.
/// </para>
/// </remarks>
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal static unsafe class OverlappedReads
{
    // NtReadFile returns the read's status where ReadFile leaves an error code to ask for; the status block is the
    // overlapped structure's first two words, as ReadFile passes it.
    private static readonly delegate* unmanaged<IntPtr, IntPtr, IntPtr, IntPtr, NativeOverlapped*, byte*, uint, long*, uint*, int> NtReadFile =
        Environment.Is64BitProcess
            ? (delegate* unmanaged<IntPtr, IntPtr, IntPtr, IntPtr, NativeOverlapped*, byte*, uint, long*, uint*, int>)FileInode.Export(["ntdll.dll"], "NtReadFile")
            : null;

    private static readonly delegate* unmanaged<int, int> NtStatusToError =
        NtReadFile != null ? (delegate* unmanaged<int, int>)FileInode.Export(["ntdll.dll"], "RtlNtStatusToDosError") : null;

    private static readonly delegate* unmanaged<IntPtr, byte, int> SetCompletionModes =
        NtReadFile != null ? (delegate* unmanaged<IntPtr, byte, int>)FileInode.Export(["kernel32.dll"], "SetFileCompletionNotificationModes") : null;

    // FILE_SKIP_COMPLETION_PORT_ON_SUCCESS and FILE_SKIP_SET_EVENT_ON_HANDLE.
    private const byte SkipOnSuccess = 1 | 2;

    private const int StatusPending = 0x103;
    private const int StatusEndOfFile = unchecked((int)0xC0000011);
    private const uint ErrorHandleEof = 38;

    /// <summary>Whether the platform reads so: 64-bit Windows.</summary>
    internal static bool Available => NtReadFile != null && NtStatusToError != null;

    /// <summary>
    /// <paramref name="handle"/>, opened for asynchronous reads and bound to no port, bound to the pool's completion port;
    /// <paramref name="skips"/> whether a read the system ends in the call queues no completion. Throws
    /// <see cref="ArgumentException"/> for a handle bound already.
    /// </summary>
    internal static ThreadPoolBoundHandle Bind(SafeFileHandle handle, out bool skips)
    {
        ThreadPoolBoundHandle bound = ThreadPoolBoundHandle.BindHandle(handle);
        bool added = false;
        try
        {
            handle.DangerousAddRef(ref added);
            skips = SetCompletionModes != null && SetCompletionModes(handle.DangerousGetHandle(), SkipOnSuccess) != 0;
        }
        finally
        {
            if (added)
            {
                handle.DangerousRelease();
            }
        }

        return bound;
    }

    /// <summary>
    /// Reads into <paramref name="destination"/> from <paramref name="offset"/> of <paramref name="handle"/>, bound as
    /// <paramref name="bound"/>: the bytes read, fewer than asked at the end of the file. The memory stays the caller's,
    /// and must stay valid, until the read ends.
    /// </summary>
    [AsyncMethodBuilder(typeof(KeptAsyncMethodBuilder<>))]
    internal static async ValueTask<int> ReadAsync(
        SafeFileHandle handle, ThreadPoolBoundHandle bound, bool skips, Memory<byte> destination, long offset, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (destination.IsEmpty)
        {
            return 0;
        }

        Slot slot = SpareSlots<Slot>.Take() ?? new Slot();
        try
        {
            int read = slot.Start(handle, bound, skips, destination, offset);
            return read >= 0 ? read : await slot.Done.ResultAsync().ConfigureAwait(false);
        }
        finally
        {
            // The read ended: a slot past those kept lets its structure go now rather than to a finalizer.
            if (!SpareSlots<Slot>.Give(slot))
            {
                slot.Dispose();
            }
        }
    }

    /// <summary>The failure an error code stands for, as the framework throws it.</summary>
    private static IOException Failure(int error) =>
        new IOException(Marshal.GetPInvokeErrorMessage(error), new Win32Exception(error).HResult);

    /// <summary>
    /// One read in flight: its overlapped structure, made once with the slot, and the signal its end closes. Disposed once no
    /// read is in flight, as the spares let it go or past those kept.
    /// </summary>
    internal sealed class Slot : IDisposable
    {
        private static readonly IOCompletionCallback Completed = OnCompleted;

        private readonly PreAllocatedOverlapped _overlapped;
        private ThreadPoolBoundHandle? _bound;
        private NativeOverlapped* _native;
        private MemoryHandle _pin;

        internal Slot() => _overlapped = PreAllocatedOverlapped.UnsafeCreate(Completed, this, null);

        /// <summary>The signal the read's end closes, with its count.</summary>
        internal LaneSignal<int> Done { get; } = new LaneSignal<int>();

        /// <summary>Starts the read: its count when it ended in the call, -1 when it is in flight, and the signal closes.</summary>
        internal int Start(SafeFileHandle handle, ThreadPoolBoundHandle bound, bool skips, Memory<byte> destination, long offset)
        {
            Done.Reset();
            _pin = destination.Pin();
            try
            {
                _native = bound.AllocateNativeOverlapped(_overlapped);
            }
            catch
            {
                // No structure, no read: the pin goes with the failure.
                _pin.Dispose();
                _pin = default;
                throw;
            }

            _bound = bound;
            _native->OffsetLow = (int)offset;
            _native->OffsetHigh = (int)(offset >> 32);

            int status;
            bool added = false;
            try
            {
                handle.DangerousAddRef(ref added);
                status = NtReadFile(
                    handle.DangerousGetHandle(), IntPtr.Zero, IntPtr.Zero, (IntPtr)_native, _native,
                    (byte*)_pin.Pointer, (uint)destination.Length, &offset, null);
            }
            catch
            {
                End();
                throw;
            }
            finally
            {
                if (added)
                {
                    handle.DangerousRelease();
                }
            }

            if (status == StatusPending || (status >= 0 && !skips))
            {
                // The completion port ends it.
                return -1;
            }

            // Ended in the call, with no packet queued: past the end of the file there is nothing to read.
            int read = status >= 0 ? (int)_native->InternalHigh : 0;
            End();
            return status >= 0 || status == StatusEndOfFile ? read : throw Failure(NtStatusToError(status));
        }

        private static void OnCompleted(uint error, uint bytes, NativeOverlapped* native)
        {
            Slot slot = (Slot)ThreadPoolBoundHandle.GetNativeOverlappedState(native)!;
            slot.End();
            if (error == 0 || error == ErrorHandleEof)
            {
                slot.Done.Set(error == 0 ? (int)bytes : 0);
            }
            else
            {
                slot.Done.Fail(Failure((int)error));
            }
        }

        /// <summary>Lets the overlapped structure go, which no read uses any more.</summary>
        public void Dispose() => _overlapped.Dispose();

        /// <summary>Frees the structure the read was given and unpins its memory.</summary>
        private void End()
        {
            _bound!.FreeNativeOverlapped(_native);
            _native = null;
            _pin.Dispose();
            _bound = null;
        }
    }
}
