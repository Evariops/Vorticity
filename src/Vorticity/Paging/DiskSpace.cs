using System;
using System.IO;
using Vorticity.Execution;

namespace Vorticity.Paging;

/// <summary>
/// The bytes every spill of the process wrote to its scratch, the core's and the lanes': past a tenth
/// of the free space their directories leave, a spill fails rather than fill the disk.
/// </summary>
internal static class DiskSpace
{
    private static long s_spilled;

    /// <summary>
    /// Counts <paramref name="bytes"/> more written to <paramref name="directory"/>; false, nothing
    /// counted, when the free space left would fall under a tenth of what it and the spills make together.
    /// </summary>
    internal static bool TryClaim(string directory, long bytes) => TryClaim(Free(directory), bytes);

    /// <summary>As <see cref="TryClaim(string, long)"/>, the directory's free space read already, or null when the system does not tell.</summary>
    internal static bool TryClaim(long? free, long bytes)
    {
        long spilled = Atomic.Add(ref s_spilled, bytes);
        if (free is long left && left - bytes < (left + spilled) / 10)
        {
            Atomic.Add(ref s_spilled, -bytes);
            return false;
        }

        return true;
    }

    /// <summary>Gives back <paramref name="bytes"/> a spill counted: its file is gone.</summary>
    internal static void Release(long bytes) => Atomic.Add(ref s_spilled, -bytes);

    /// <summary>The bytes free where <paramref name="directory"/> lies, or null when the system does not tell.</summary>
    internal static long? Free(string directory)
    {
        try
        {
            string? full = Path.GetFullPath(directory);
            if (OperatingSystem.IsWindows())
            {
                // A drive's letter alone names a drive there: a share's root names none.
                return Path.GetPathRoot(full) is [_, ':', ..] root ? new DriveInfo(root).AvailableFreeSpace : null;
            }

            // The system tells of any directory it is asked, so of the first of its parents when it is not made yet. Looked for
            // among the mounts instead, 26 of them listed at each call, a plan of a compaction took 61 us and 21 KB a partition
            // due, where the directory asked takes 1.3 us (2026-12-24).
            while (full is not null && !Directory.Exists(full))
            {
                full = Path.GetDirectoryName(full);
            }

            return full is null ? null : new DriveInfo(full).AvailableFreeSpace;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Whether <paramref name="directory"/> lies on a file system in memory, <c>tmpfs</c> or <c>ramfs</c>, as Linux's mounts say.</summary>
    internal static bool InMemory(string directory)
    {
        if (!OperatingSystem.IsLinux())
        {
            return false;
        }

        try
        {
            string full = Path.GetFullPath(directory);
            string? type = null;
            int longest = -1;
            foreach (string line in System.IO.File.ReadLines("/proc/mounts"))
            {
                string[] fields = line.Split(' ');
                if (fields.Length >= 3 && full.StartsWith(fields[1], StringComparison.Ordinal) && fields[1].Length > longest
                    && (full.Length == fields[1].Length || fields[1] == "/" || full[fields[1].Length] == '/'))
                {
                    longest = fields[1].Length;
                    type = fields[2];
                }
            }

            return type is "tmpfs" or "ramfs";
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }
}

/// <summary>
/// One writer's claims on its directory's free space (<see cref="DiskSpace"/>), the space read again once the writer has
/// written a 64th of it since, 64 MiB at least: a read asks the system twice, 1.3 µs, which a writer of pages of 64 KiB
/// need not pay at each one. The writer appends one page at a time.
/// </summary>
internal struct SpaceClaims
{
    private long? _free;
    private long _freeAt;
    private long _claimed;
    private bool _read;

    /// <summary>Counts <paramref name="bytes"/> more written to <paramref name="directory"/>; false, nothing counted, as <see cref="DiskSpace.TryClaim(string, long)"/>.</summary>
    internal bool TryClaim(string directory, long bytes)
    {
        if (!_read || _claimed - _freeAt > Math.Max(64L << 20, (_free ?? 0) / 64))
        {
            _free = DiskSpace.Free(directory);
            _freeAt = _claimed;
            _read = true;
        }

        if (!DiskSpace.TryClaim(_free - (_claimed - _freeAt), bytes))
        {
            return false;
        }

        _claimed += bytes;
        return true;
    }

    /// <summary>Gives back <paramref name="bytes"/> just claimed, which another budget refused.</summary>
    internal void Release(long bytes)
    {
        DiskSpace.Release(bytes);
        _claimed -= bytes;
    }

    /// <summary>Gives back every byte claimed, the writer's file gone; how many they were.</summary>
    internal long ReleaseAll()
    {
        long claimed = _claimed;
        DiskSpace.Release(claimed);
        _claimed = 0;
        _read = false;
        return claimed;
    }
}
