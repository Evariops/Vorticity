using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Aggregating;
using Vorticity.Execution;
using Vorticity.Sealing;

namespace Vorticity.Paging;

/// <summary>Where the pages of a work go, and under what limits.</summary>
/// <param name="Directory">The directory of the file; null for the default one (<see cref="ScratchDirectories"/>).</param>
/// <param name="Seals">Whether the pages are sealed as they are written, under a key held in memory alone.</param>
/// <param name="Budget">The host's budget of scratch; null for none.</param>
internal sealed record PageFileOptions(string? Directory = null, bool Seals = false, ScratchBudget? Budget = null);

/// <summary>Where a page lies in its <see cref="PageFile"/>, and what opens it when the file is sealed.</summary>
/// <param name="Slot">The place in the file, in pages.</param>
/// <param name="Sequence">The number of the write among the file's: the nonce the page was sealed under.</param>
/// <param name="Tag">The tag that authenticates the page; 0 in a plain file.</param>
internal readonly record struct PageAddress(int Slot, long Sequence, UInt128 Tag);

/// <summary>
/// The pages of one work that went to disk: a file made at the first of them, gone with the work, its places used again as
/// the pages are read back.
/// </summary>
/// <remarks>
/// <para>
/// A sealed page is encrypted where it lies, in the memory it is about to leave, so that writing it takes no other: AES-256-GCM
/// under a key drawn for the file, the write's number for a nonce. A place is written many times and a number once, which is
/// why the nonce is not the place. The tag stays in memory with the page's address: after a crash nothing opens the file.
/// </para>
/// <para>Any number of flows write and read at once, each its own pages.</para>
/// </remarks>
internal sealed class PageFile : IDisposable
{
    private readonly Lock _gate = new Lock();
    private readonly PageFileOptions _options;
    private readonly int _pageBytes;

    // The places given back, and how many the file has.
    private readonly Stack<int> _free = new Stack<int>();
    private int _slots;

    // Made with the first page: most works never write one.
    private FileStream? _stream;
    private EpochCipher? _cipher;
    private string _directory = "";

    private long _writes;
    private long _written;
    private SpaceClaims _claims;

    // The reads and writes under way: the file closes with the last of them once the work ended.
    private int _busy;
    private bool _ended;

    /// <summary>The file of every work that ended with none: it takes no page.</summary>
    internal static PageFile Gone { get; } = new PageFile(new PageFileOptions(), MemoryEngine.SmallestPage) { _ended = true };

    /// <summary>The file of a work whose pages hold <paramref name="pageBytes"/>; nothing is created before the first page.</summary>
    internal PageFile(PageFileOptions options, int pageBytes)
    {
        _options = options;
        _pageBytes = pageBytes;
    }

    /// <summary>The bytes the file spans on disk; 0 while no page went there.</summary>
    internal long Length
    {
        get
        {
            lock (_gate)
            {
                return (long)_slots * _pageBytes;
            }
        }
    }

    /// <summary>The pages that lie in the file now.</summary>
    internal int Pages
    {
        get
        {
            lock (_gate)
            {
                return _slots - _free.Count;
            }
        }
    }

    /// <summary>The bytes of pages written since the work began.</summary>
    internal long WrittenBytes => Atomic.Read(in _written);

    /// <summary>Writes <paramref name="page"/>, whose bytes are the file's until it returns: sealed in place, they are read back by <see cref="ReadAsync"/> alone.</summary>
    /// <returns>Where it lies; null, and nothing written, once the work ended: nobody will read it.</returns>
    /// <exception cref="VortexMemoryException">The disk, or the host's budget of scratch, has no room for it. The page is as it was.</exception>
    /// <exception cref="IOException">The write failed. The page is as it was.</exception>
    internal async ValueTask<PageAddress?> WriteAsync(Memory<byte> page)
    {
        if (!TryBegin(out FileStream? stream, out PageAddress address))
        {
            return null;
        }

        bool isSealed = false;
        bool written = false;
        try
        {
            if (_cipher is not null)
            {
                address = address with { Tag = Seal(_cipher, address.Sequence, page.Span) };
                isSealed = true;
            }

            await HeldLane.AwaitAsync(RandomAccess.WriteAsync(stream.SafeFileHandle, page, Offset(address), CancellationToken.None)).ConfigureAwait(false);
            written = true;
            Atomic.Add(ref _written, page.Length);
            return address;
        }
        finally
        {
            if (isSealed && !written)
            {
                Open(_cipher!, address, page.Span);
            }

            End(written ? null : address.Slot);
        }
    }

    /// <summary>Reads the page at <paramref name="address"/> into <paramref name="page"/>, as many bytes as were written. The page keeps its place (<see cref="Free"/>).</summary>
    /// <exception cref="IOException">The read failed, or the file ended.</exception>
    /// <exception cref="VortexEncryptionException">The page is not the one that was written there.</exception>
    internal async ValueTask ReadAsync(PageAddress address, Memory<byte> page, CancellationToken cancellationToken)
    {
        FileStream stream = Enter();
        try
        {
            long at = Offset(address);
            Memory<byte> rest = page;
            while (!rest.IsEmpty)
            {
                int read = await HeldLane.AwaitAsync(RandomAccess.ReadAsync(stream.SafeFileHandle, rest, at, cancellationToken)).ConfigureAwait(false);
                if (read <= 0)
                {
                    throw new IOException(string.Create(CultureInfo.InvariantCulture, $"The file of a work's pages ended at {at}."));
                }

                rest = rest[read..];
                at += read;
            }

            if (_cipher is not null)
            {
                Open(_cipher, address, page.Span);
            }
        }
        finally
        {
            End(freed: null);
        }
    }

    /// <summary>Gives back the place of a page read back, or that nobody will read.</summary>
    internal void Free(PageAddress address)
    {
        lock (_gate)
        {
            _free.Push(address.Slot);
        }
    }

    /// <summary>Lets the file go, once the reads and writes under way have ended.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_ended)
            {
                return;
            }

            _ended = true;
            if (_busy != 0)
            {
                return;
            }
        }

        Close();
    }

    private static EpochCipher Cipher()
    {
        Span<byte> key = stackalloc byte[SealedFormat.KeyBytes];
        RandomNumberGenerator.Fill(key);
        EpochCipher cipher = new EpochCipher(key);
        CryptographicOperations.ZeroMemory(key);
        return cipher;
    }

    private static UInt128 Seal(EpochCipher cipher, long sequence, Span<byte> page)
    {
        Span<byte> tag = stackalloc byte[SealedFormat.TagBytes];
        AesGcm aes = cipher.Rent();
        try
        {
            EpochCipher.Seal(aes, sequence, final: false, page, page, tag);
        }
        finally
        {
            cipher.Return(aes);
        }

        return MemoryMarshal.Read<UInt128>(tag);
    }

    private void Open(EpochCipher cipher, PageAddress address, Span<byte> page)
    {
        Span<byte> tag = stackalloc byte[SealedFormat.TagBytes];
        MemoryMarshal.Write(tag, address.Tag);
        AesGcm aes = cipher.Rent();
        try
        {
            EpochCipher.Open(aes, address.Sequence, final: false, page, tag, page, Offset(address));
        }
        finally
        {
            cipher.Return(aes);
        }
    }

    private long Offset(PageAddress address) => (long)address.Slot * _pageBytes;

    /// <summary>A place for one more page, the file made for the first one.</summary>
    private bool TryBegin([NotNullWhen(true)] out FileStream? stream, out PageAddress address)
    {
        lock (_gate)
        {
            stream = null;
            address = default;
            if (_ended)
            {
                return false;
            }

            if (_stream is null)
            {
                _directory = ScratchDirectory();
                _stream = Create(_directory);
                _cipher = _options.Seals ? Cipher() : null;
            }

            if (!_free.TryPop(out int slot))
            {
                Claim();
                slot = _slots++;
            }

            _busy++;
            stream = _stream;
            address = new PageAddress(slot, _writes++, Tag: default);
            return true;
        }
    }

    /// <summary>Where the file goes: on a disk, or the pages would take the memory they are to give back.</summary>
    private string ScratchDirectory()
    {
        string directory = ScratchDirectories.Of(_options.Directory);
        return !DiskSpace.InMemory(directory)
            ? directory
            : throw new VortexMemoryException(
                $"The work needs to write what its memory has no room for, and its scratch directory {directory} lies on a file system in memory, which would take the memory writing gives back. Give its session a ScratchDirectory on a disk, or a larger QueryMemoryBudget.");
    }

    private FileStream Enter()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_ended || _stream is null, this);
            _busy++;
            return _stream;
        }
    }

    private void End(int? freed)
    {
        lock (_gate)
        {
            if (freed is int slot)
            {
                _free.Push(slot);
            }

            _busy--;
            if (!_ended || _busy != 0)
            {
                return;
            }
        }

        Close();
    }

    /// <summary>Counts one more page against the disk's free space and the host's budget.</summary>
    private void Claim()
    {
        if (!_claims.TryClaim(_directory, _pageBytes))
        {
            throw new VortexMemoryException(string.Create(
                CultureInfo.InvariantCulture,
                $"The pages a work's memory has no room for would leave the disk of '{_directory}' under a tenth of its free space."));
        }

        if (_options.Budget is { } budget && !budget.TryReserve(_pageBytes))
        {
            _claims.Release(_pageBytes);
            throw new VortexMemoryException(string.Create(
                CultureInfo.InvariantCulture,
                $"The pages a work's memory has no room for pass the scratch budget: {budget.ReservedBytes:N0} of {budget.CeilingBytes:N0} bytes are held."));
        }
    }

    /// <summary>
    /// A file of its owner's alone, which goes with the process however it ends: deleted on close on Windows, and as soon as it
    /// is open elsewhere, where a killed process never reaches the close.
    /// </summary>
    private static FileStream Create(string directory)
    {
        string path = Path.Combine(directory, $"vorticity-pages-{Guid.NewGuid():N}.tmp");
        FileStreamOptions options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None,
            Options = FileOptions.Asynchronous,
            BufferSize = 0,
        };
        if (OperatingSystem.IsWindows())
        {
            options.Options |= FileOptions.DeleteOnClose;
            return new FileStream(path, options);
        }

        options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        FileStream stream = new FileStream(path, options);
        try
        {
            System.IO.File.Delete(path);
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private void Close()
    {
        _stream?.Dispose();
        _cipher?.Dispose();
        long claimed = _claims.ReleaseAll();
        _options.Budget?.Release(claimed);
    }
}
