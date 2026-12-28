using System;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using Vorticity.Buffers;
using Vorticity.Execution;

namespace Vorticity.IO;

/// <summary>
/// The system calls a read of a local file makes, called directly where the framework makes more
/// of them: an open under a shared lock, and a mapping.
/// </summary>
/// <remarks>
/// <para>
/// <c>File.OpenHandle</c> on Unix opens the file, asks <c>fstat</c> whether it is a directory and
/// takes with <c>flock</c> the shared lock its <see cref="FileShare"/> stands for, which it drops
/// with another <c>flock</c> before it closes the file; the reader then asks the file's length with
/// another <c>fstat</c>. Here the lock is taken the same way and <c>close</c> drops it, so a writer
/// that opens the file without sharing it is kept out all the same, and one <c>fstat</c> answers both
/// questions: two system calls fewer, a microsecond and a half of an open and a close on macOS.
/// The lock is not taken by <c>open</c> itself, O_SHLOCK, which would have to be told not to wait
/// for it with O_NONBLOCK: the framework takes a descriptor that has it for a pipe, and reads it
/// without its offsets.
/// </para>
/// <para>
/// A mapping through <c>MemoryMappedFile</c> asks the length once more and allocates five objects,
/// two of them finalizable; <c>mmap</c> and <c>munmap</c> called directly do neither. A positional
/// read through <c>RandomAccess</c> of a handle the framework did not open first asks whether it
/// seeks, <c>lseek</c>, and whether it blocks, <c>fcntl</c>; <c>pread</c> called directly does not.
/// </para>
/// <para>
/// Every failure, and every platform without these calls, falls back to the framework's, which
/// then fails as it always has, with the exception it always threw.
/// </para>
/// </remarks>
internal static unsafe class NativeFile
{
    // open's flags on macOS: read-only (0) and close-on-exec (O_CLOEXEC).
    private const int ReadFlags = 0x1000000;

    // flock's: a shared lock (LOCK_SH), refused rather than waited for (LOCK_NB).
    private const int SharedLockNow = 1 | 4;
    private const int ProtRead = 1;
    private const int MapShared = 1;

    // The bytes of a path encoded on the stack; a longer one is rented.
    private const int StackName = 512;

    // open is variadic, and reads its third argument, the mode, only under O_CREAT: a call that
    // passes the first two alone is the call C makes. The arm64 calling convention is the one this
    // code is tested on.
    private static readonly delegate* unmanaged<byte*, int, int> Open =
        OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64
            ? (delegate* unmanaged<byte*, int, int>)FileInode.Export(["/usr/lib/libSystem.B.dylib"], "open")
            : null;

    private static readonly delegate* unmanaged<int, int, int> Flock =
        Open != null ? (delegate* unmanaged<int, int, int>)FileInode.Export(["/usr/lib/libSystem.B.dylib"], "flock") : null;

    private static readonly delegate* unmanaged<void*, nuint, int, int, int, long, void*> Mmap =
        (delegate* unmanaged<void*, nuint, int, int, int, long, void*>)Unix("mmap");

    private static readonly delegate* unmanaged<void*, nuint, int> Munmap =
        (delegate* unmanaged<void*, nuint, int>)Unix("munmap");

    private static readonly delegate* unmanaged<int, byte*, nuint, long, nint> Pread =
        (delegate* unmanaged<int, byte*, nuint, long, nint>)Unix("pread");

    // Linux's preadv2 and its RWF_NOWAIT, which serves what the page cache holds and fails with EAGAIN rather than wait
    // for the device: a read tried on the caller's thread before the asynchronous read takes it. Cleared by the first
    // call to a kernel that knows no preadv2 (ENOSYS), and every read then goes to the asynchronous read; a file system
    // that refuses the flag (EOPNOTSUPP: some volumes over the network, some in memory) refuses it for its files alone.
    private const int NoWait = 8;
    private const int ErrorNotSupported = 95;
    private const int ErrorNoSystemCall = 38;

    private static delegate* unmanaged<int, IoVector*, int, long, int, nint> _preadNoWait =
        OperatingSystem.IsLinux() ? (delegate* unmanaged<int, IoVector*, int, long, int, nint>)Unix("preadv2") : null;

    // Linux's madvise and its MADV_DONTFORK, which keeps a mapping out of a forked child, as
    // MemoryMappedFile asks of every mapping it makes there; macOS has no such advice.
    private const int DontFork = 10;

    private static readonly delegate* unmanaged<void*, nuint, int, int> Madvise =
        OperatingSystem.IsLinux() ? (delegate* unmanaged<void*, nuint, int, int>)Unix("madvise") : null;

    // Windows' CreateFileW, which opens a file for overlapped reads without binding it to a completion port: the
    // framework's open of a handle for asynchronous I/O binds it to the pool's at once, and a handle is bound once, where
    // the reader binds it itself (OverlappedReads). Read access; the sharing File.OpenHandle asks for with FileShare.Read
    // and FileShare.Delete; FILE_FLAG_OVERLAPPED with FILE_FLAG_RANDOM_ACCESS, FileOptions.RandomAccess.
    private static readonly delegate* unmanaged<char*, uint, uint, IntPtr, uint, uint, IntPtr, IntPtr> CreateFile =
        OperatingSystem.IsWindows() && Environment.Is64BitProcess
            ? (delegate* unmanaged<char*, uint, uint, IntPtr, uint, uint, IntPtr, IntPtr>)FileInode.Export(["kernel32.dll"], "CreateFileW")
            : null;

    private const uint GenericRead = 0x80000000;
    private const uint ShareReadDelete = 1 | 4;
    private const uint OpenExisting = 3;
    private const uint FlagOverlapped = 0x40000000;
    private const uint FlagRandomAccess = 0x10000000;
    private const int MaxPath = 260;

    /// <summary>
    /// <paramref name="path"/> opened for overlapped reads, bound to no completion port, on Windows; null elsewhere and
    /// where the open fails, which the framework's open then meets and throws as it always has.
    /// </summary>
    private static SafeFileHandle? TryOpenOverlapped(string path)
    {
        if (CreateFile == null)
        {
            return null;
        }

        // The name File.OpenHandle opens, and past MAX_PATH the prefix that lifts it.
        string full = Path.GetFullPath(path);
        if (full.Length >= MaxPath && !full.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            full = full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full[2..] : @"\\?\" + full;
        }

        IntPtr opened;
        fixed (char* name = full)
        {
            opened = CreateFile(name, GenericRead, ShareReadDelete, IntPtr.Zero, OpenExisting, FlagOverlapped | FlagRandomAccess, IntPtr.Zero);
        }

        return opened == -1 || opened == 0 ? null : new SafeFileHandle(opened, ownsHandle: true);
    }

    /// <summary>
    /// <paramref name="path"/> opened to be read, as <c>File.OpenHandle</c> opens it for reading with
    /// <see cref="FileShare.Read"/> and <see cref="FileShare.Delete"/>, and its length.
    /// </summary>
    /// <param name="path">A local file path.</param>
    /// <param name="length">The file's length.</param>
    /// <exception cref="IOException">The file could not be opened.</exception>
    internal static SafeFileHandle OpenRead(string path, out long length)
    {
        if (Open != null && Flock != null && TryOpenLocked(path, out SafeFileHandle? locked, out length))
        {
            return locked;
        }

        // System.IO.File spelled out: this library has a `Vorticity.File` namespace of its own.
        // FileShare.Delete gives Windows what Unix has without asking: a file being read can be
        // deleted or replaced under its name, the reader keeping the bytes it opened. Windows runs the
        // reads of a handle that is not asynchronous one at a time.
        SafeFileHandle handle = TryOpenOverlapped(path) ?? System.IO.File.OpenHandle(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read | FileShare.Delete,
            OperatingSystem.IsWindows() ? FileOptions.RandomAccess | FileOptions.Asynchronous : FileOptions.RandomAccess);
        try
        {
            length = RandomAccess.GetLength(handle);
        }
        catch
        {
            handle.Dispose();
            throw;
        }

        return handle;
    }

    /// <summary>
    /// Reads into <paramref name="destination"/> from <paramref name="offset"/> of the file behind
    /// <paramref name="handle"/>, as <see cref="RandomAccess.Read(SafeFileHandle, Span{byte}, long)"/>
    /// does, which reads again when the platform's call failed, and throws what it finds.
    /// </summary>
    /// <param name="handle">A readable file handle.</param>
    /// <param name="destination">Where the bytes go.</param>
    /// <param name="offset">The file offset of the first byte.</param>
    /// <returns>The bytes read, fewer than asked at the end of the file.</returns>
    internal static int Read(SafeFileHandle handle, Span<byte> destination, long offset)
    {
        if (Pread != null)
        {
            bool added = false;
            nint read;
            try
            {
                handle.DangerousAddRef(ref added);
                fixed (byte* bytes = destination)
                {
                    read = Pread((int)handle.DangerousGetHandle(), bytes, (nuint)destination.Length, offset);
                }
            }
            finally
            {
                if (added)
                {
                    handle.DangerousRelease();
                }
            }

            if (read >= 0)
            {
                return (int)read;
            }
        }

        return RandomAccess.Read(handle, destination, offset);
    }

    /// <summary>
    /// The system's asynchronous read into <paramref name="destination"/> from <paramref name="offset"/> of the file behind
    /// <paramref name="handle"/>, which leaves the caller's thread: the bytes read, fewer than asked at the end of the file.
    /// </summary>
    /// <remarks>
    /// The framework's, but on macOS. There the framework's is a <c>pread</c> on a thread of the pool, through a source of
    /// completion it makes for each handle at the handle's first such read, 144 bytes, which a file opened for one read pays
    /// at every open; this is the same <c>pread</c> on a thread of the pool (<see cref="Waits.LeaveForDisk"/>), from a frame
    /// the process keeps. Linux keeps the framework's, which serves only what <see cref="TryReadWithoutWaiting"/> left, and
    /// Windows' readers that bind their handle read through <see cref="OverlappedReads"/>.
    /// </remarks>
    /// <param name="handle">A readable file handle, which must stay open until the read ends.</param>
    /// <param name="destination">Where the bytes go, which must stay valid until the read ends.</param>
    /// <param name="offset">The file offset of the first byte.</param>
    /// <param name="cancellationToken">Cancels the read until it starts.</param>
    internal static ValueTask<int> ReadAsync(SafeFileHandle handle, Memory<byte> destination, long offset, CancellationToken cancellationToken) =>
        OperatingSystem.IsMacOS()
            ? ReadOnPoolAsync(handle, destination, offset, cancellationToken)
            : RandomAccess.ReadAsync(handle, destination, offset, cancellationToken);

    /// <summary>A <c>pread</c> on a thread of the pool, as the framework's asynchronous read on Unix is: cancelled until it starts.</summary>
    [AsyncMethodBuilder(typeof(KeptAsyncMethodBuilder<>))]
    private static async ValueTask<int> ReadOnPoolAsync(SafeFileHandle handle, Memory<byte> destination, long offset, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await Waits.LeaveForDisk();
        cancellationToken.ThrowIfCancellationRequested();
        return Read(handle, destination.Span, offset);
    }

    /// <summary>Whether the platform serves a read of its cache without waiting for the device: Linux, unless its kernel knows no such read.</summary>
    internal static bool ReadsWithoutWaiting => _preadNoWait != null;

    /// <summary>What <see cref="TryReadWithoutWaiting"/> answers for a read it could not serve now: the device must be waited for.</summary>
    internal const int MustWait = -1;

    /// <summary>What <see cref="TryReadWithoutWaiting"/> answers for a file whose system serves no read without waiting, nor ever will.</summary>
    internal const int NeverWithoutWaiting = -2;

    /// <summary>
    /// Reads into <paramref name="destination"/> from <paramref name="offset"/> what the system cache holds, without waiting
    /// for the device: the bytes read, as few as none; <see cref="MustWait"/> where it holds none of them or the read failed;
    /// <see cref="NeverWithoutWaiting"/> where the platform or the file's system has no such read.
    /// </summary>
    /// <param name="handle">A readable file handle.</param>
    /// <param name="destination">Where the bytes go.</param>
    /// <param name="offset">The file offset of the first byte.</param>
    internal static int TryReadWithoutWaiting(SafeFileHandle handle, Span<byte> destination, long offset)
    {
        delegate* unmanaged<int, IoVector*, int, long, int, nint> preadNoWait = _preadNoWait;
        if (preadNoWait == null)
        {
            return NeverWithoutWaiting;
        }

        if (destination.IsEmpty)
        {
            return MustWait;
        }

        bool added = false;
        nint read;
        try
        {
            handle.DangerousAddRef(ref added);
            fixed (byte* bytes = destination)
            {
                IoVector vector = new IoVector { Base = bytes, Length = (nuint)destination.Length };
                read = preadNoWait((int)handle.DangerousGetHandle(), &vector, 1, offset, NoWait);
            }
        }
        finally
        {
            if (added)
            {
                handle.DangerousRelease();
            }
        }

        if (read >= 0)
        {
            return (int)read;
        }

        // EAGAIN: the bytes are not in the cache, and the asynchronous read reads them; any other failure that read meets
        // again and reports. A kernel that knows no such read refuses it to every call, asked no more; a file system that
        // refuses the flag, to every read of its files.
        switch (Marshal.GetLastSystemError())
        {
            case ErrorNoSystemCall:
                _preadNoWait = null;
                return NeverWithoutWaiting;
            case ErrorNotSupported:
                return NeverWithoutWaiting;
            default:
                return MustWait;
        }
    }

    /// <summary>struct iovec: a buffer's address and its length.</summary>
    private struct IoVector
    {
        public byte* Base;
        public nuint Length;
    }

    /// <summary>
    /// The first <paramref name="length"/> bytes of the file behind <paramref name="handle"/>,
    /// mapped read-only and shared; false where the platform's call is not at hand, or failed.
    /// </summary>
    /// <param name="handle">A readable file handle.</param>
    /// <param name="length">The bytes to map; positive, and no more than the file holds.</param>
    /// <param name="mapped">The mapping's first byte, when this returns true; <see cref="Unmap"/> takes it back.</param>
    internal static bool TryMap(SafeFileHandle handle, long length, out byte* mapped)
    {
        mapped = null;
        if (Mmap == null || Munmap == null || length <= 0)
        {
            return false;
        }

        bool added = false;
        try
        {
            handle.DangerousAddRef(ref added);
            void* address = Mmap(null, (nuint)length, ProtRead, MapShared, (int)handle.DangerousGetHandle(), 0);

            // MAP_FAILED is all ones.
            if (address == (void*)-1 || address == null)
            {
                return false;
            }

            // Advice, which a kernel may refuse: the mapping stands either way.
            if (Madvise != null)
            {
                _ = Madvise(address, (nuint)length, DontFork);
            }

            mapped = (byte*)address;
            return true;
        }
        finally
        {
            if (added)
            {
                handle.DangerousRelease();
            }
        }
    }

    /// <summary>Unmaps what <see cref="TryMap"/> mapped.</summary>
    /// <param name="mapped">The mapping's first byte.</param>
    /// <param name="length">The length it was mapped with.</param>
    internal static void Unmap(byte* mapped, long length) => Munmap(mapped, (nuint)length);

    private static bool TryOpenLocked(string path, [NotNullWhen(true)] out SafeFileHandle? handle, out long length)
    {
        handle = null;
        length = 0;

        // The name File.OpenHandle opens: against the current directory when relative, its dots
        // removed by name rather than through the links they cross, a doubled separator collapsed.
        // A malformed one throws here what File.OpenHandle throws. A rooted name with none of these
        // is its own full name.
        string full = Path.IsPathFullyQualified(path)
            && !path.Contains("/.", StringComparison.Ordinal)
            && !path.Contains("//", StringComparison.Ordinal)
            && !path.Contains('\0')
                ? path
                : Path.GetFullPath(path);
        int most = Encoding.UTF8.GetMaxByteCount(full.Length) + 1;
        Block<byte> rented = most > StackName ? Blocks.Rent<byte>(most) : default;
        Span<byte> name = rented.IsDefault ? stackalloc byte[StackName] : rented;
        int descriptor;
        try
        {
            name[Encoding.UTF8.GetBytes(full, name)] = 0;
            fixed (byte* bytes = name)
            {
                descriptor = Open(bytes, ReadFlags);
            }
        }
        finally
        {
            Blocks.Return(rented);
        }

        // A missing file, an interrupted call: the framework's open tries again, and throws what it
        // finds.
        if (descriptor < 0)
        {
            return false;
        }

        SafeFileHandle opened = new SafeFileHandle(descriptor, ownsHandle: true);
        if (Flock(descriptor, SharedLockNow) != 0 || !FileInode.TryGetRegularLength(descriptor, out length))
        {
            // A lock held exclusively, which File.OpenHandle refuses as a sharing violation; a
            // directory, which it refuses where open does not; another file that is not regular,
            // which it opens its own way.
            opened.Dispose();
            return false;
        }

        handle = opened;
        return true;
    }

    private static IntPtr Unix(string symbol) =>
        !Environment.Is64BitProcess ? IntPtr.Zero
        : OperatingSystem.IsMacOS() ? FileInode.Export(["/usr/lib/libSystem.B.dylib"], symbol)
        : OperatingSystem.IsLinux() ? FileInode.Export(["libc.so.6", "libc.musl-x86_64.so.1", "libc.musl-aarch64.so.1"], symbol)
        : IntPtr.Zero;
}
