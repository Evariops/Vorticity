using System;
using System.Globalization;
using System.IO;

namespace Vorticity;

/// <summary>
/// What the container the process runs in says of its memory, read from its cgroup, v2 then v1: its limit, and its working
/// set, what it uses less what the kernel takes back by itself when the memory runs short: the clean file pages of the page
/// cache, and the entries it keeps of the files and directories it met.
/// Null outside Linux, outside a container, or when the limit is unbounded. .NET exposes no such reading: the collector's
/// own share of the limit is all <see cref="GC.GetGCMemoryInfo()"/> tells, and nothing of what the native allocator keeps.
/// </summary>
/// <remarks>
/// The kubelet's working set takes off the inactive file pages alone. Reckoned so, a host whose questions read a disk cache
/// on its NVMe counted 4.49 GiB of active page cache as its own beside 2.13 GiB of memory it held: the budget left its
/// questions no room and refused them (2026-11-29). The kernel reclaims the active file pages too, the inactive first; the
/// dirty ones and those being written back wait for the disk, and count.
/// </remarks>
/// <remarks>
/// The kernel charges the container for the entries of the files it lists and opens too, in its reclaimable slabs. A host
/// whose disk cache holds 5.1 million files lists them as it starts: 5.7 GiB of entries counted as its own beside the
/// 1.9 GiB of memory it held, and the budget refused every question. The kernel only takes them back at the limit, which a
/// host whose work is refused never reaches (2026-12-28).
/// </remarks>
/// <remarks>
/// Read once when the process's budget is made, then again by its slow timer (<see cref="QueryMemoryBudget"/>), never on
/// a thread that reserves: a read of three small files costs microseconds, which a reservation for each block a scan
/// reads would pay.
/// </remarks>
/// <param name="Limit">The container's limit in bytes.</param>
/// <param name="WorkingSet">What the container uses, less its clean file pages and its reclaimable slabs.</param>
internal sealed record ContainerMemory(long Limit, long WorkingSet)
{
    /// <summary>The files of a cgroup v2's memory: its limit, its usage, its statistics, their file pages and their reclaimable slabs.</summary>
    internal static readonly CgroupFiles V2 = new CgroupFiles(
        "/sys/fs/cgroup", "memory.max", "memory.current", "memory.stat", ["file"], ["file_dirty", "file_writeback"], ["slab_reclaimable"]);

    /// <summary>The files of a cgroup v1's memory controller, whose statistics do not name its slabs.</summary>
    internal static readonly CgroupFiles V1 = new CgroupFiles(
        "/sys/fs/cgroup/memory", "memory.limit_in_bytes", "memory.usage_in_bytes", "memory.stat",
        ["total_active_file", "total_inactive_file"], ["total_dirty", "total_writeback"], []);

    /// <summary>The container's memory now; null outside Linux, outside a container, or under no limit.</summary>
    internal static ContainerMemory? Read()
    {
        if (!OperatingSystem.IsLinux())
        {
            return null;
        }

        string? cgroups = ReadText("/proc/self/cgroup");
        return Read(V2, CgroupPath(cgroups, v2: true)) ?? Read(V1, CgroupPath(cgroups, v2: false));
    }

    /// <summary>
    /// The memory of the process's cgroup at <paramref name="path"/> under <paramref name="files"/>' mount: the least limit of
    /// its own and of the cgroups above it, which the kernel holds it to as well, and the usage of the cgroup whose limit
    /// that is. Read at the mount's root alone, a limit set on a parent, a pod's over a container of none, or the process's
    /// own outside a namespace of cgroups, whose root has no limit, went unseen.
    /// </summary>
    internal static ContainerMemory? Read(CgroupFiles files, string path)
    {
        try
        {
            long? limit = null;
            string? bound = null;
            string directory = Path.Join(files.Root, path.TrimStart('/'));
            while (true)
            {
                if (ReadText(Path.Join(directory, files.Limit)) is { } text && Bytes(text) is long found && (limit is null || found < limit))
                {
                    limit = found;
                    bound = directory;
                }

                if (directory.Length <= files.Root.Length || Path.GetDirectoryName(directory) is not { } parent || parent.Length < files.Root.Length)
                {
                    break;
                }

                directory = parent;
            }

            if (limit is not long held || bound is null)
            {
                return null;
            }

            long usage = (ReadText(Path.Join(bound, files.Usage)) is { } used ? Bytes(used) : null) ?? 0;
            return new ContainerMemory(held, WorkingSetOf(usage, ReadText(Path.Join(bound, files.Stat)) ?? string.Empty, files));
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

    /// <summary>
    /// The process's cgroup in <paramref name="cgroups"/>, its <c>/proc/self/cgroup</c>: the unified hierarchy's
    /// (<c>0::/path</c>) for v2, the memory controller's for v1; the root when the file says none, as in a namespace of
    /// cgroups, whose root is the container's own.
    /// </summary>
    internal static string CgroupPath(string? cgroups, bool v2)
    {
        foreach (ReadOnlySpan<char> line in (cgroups ?? string.Empty).AsSpan().EnumerateLines())
        {
            int first = line.IndexOf(':');
            int second = first < 0 ? -1 : line[(first + 1)..].IndexOf(':');
            if (second < 0)
            {
                continue;
            }

            ReadOnlySpan<char> controllers = line.Slice(first + 1, second);
            ReadOnlySpan<char> path = line[(first + second + 2)..];
            bool memory = false;
            foreach (Range controller in controllers.Split(','))
            {
                memory |= controllers[controller].SequenceEqual("memory");
            }

            if (v2 ? line[..first].SequenceEqual("0") && controllers.IsEmpty : memory)
            {
                return path.ToString();
            }
        }

        return "/";
    }

    /// <summary>The text of a file of the kernel's; null when it is not there or not readable.</summary>
    private static string? ReadText(string path)
    {
        try
        {
            return System.IO.File.ReadAllText(path);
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

    /// <summary>
    /// Where a hierarchy's memory files lie, and their names: its mount, its limit, its usage, its statistics, the counts of
    /// its file pages there, those of the file pages that are not clean (dirty, being written back), and those of the slabs
    /// the kernel can take back (the entries of files and directories).
    /// </summary>
    internal sealed record CgroupFiles(string Root, string Limit, string Usage, string Stat, string[] File, string[] Unclean, string[] Slabs);

    /// <summary>A count of bytes as a cgroup file gives it; null for <c>max</c>, an unbounded limit, or what does not parse.</summary>
    internal static long? Bytes(string text) =>
        long.TryParse(text.AsSpan().Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out long bytes) && bytes > 0 && bytes < long.MaxValue / 2
            ? bytes
            : null;

    /// <summary>
    /// <paramref name="usage"/> less what <paramref name="stat"/>, a cgroup's <c>memory.stat</c>, counts as the kernel's to
    /// take back: the file pages under <see cref="CgroupFiles.File"/> less those under <see cref="CgroupFiles.Unclean"/>, and
    /// the slabs under <see cref="CgroupFiles.Slabs"/>. What is left is what the kernel cannot take back without the process
    /// giving it. A stat that names no file page counts the usage whole.
    /// </summary>
    internal static long WorkingSetOf(long usage, string stat, CgroupFiles files)
    {
        ArgumentNullException.ThrowIfNull(files);
        long pages = 0;
        long waiting = 0;
        long slabs = 0;
        bool named = false;
        foreach (ReadOnlySpan<char> line in stat.AsSpan().EnumerateLines())
        {
            int space = line.IndexOf(' ');
            if (space <= 0 || !long.TryParse(line[(space + 1)..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out long bytes))
            {
                continue;
            }

            ReadOnlySpan<char> name = line[..space];
            if (Names(files.File, name))
            {
                pages += bytes;
                named = true;
            }
            else if (Names(files.Unclean, name))
            {
                waiting += bytes;
            }
            else if (Names(files.Slabs, name))
            {
                slabs += bytes;
            }
        }

        return named ? Math.Max(0, usage - Math.Max(0, pages - waiting) - slabs) : usage;
    }

    // Whether one of the names is the stat's line's name.
    private static bool Names(string[] names, ReadOnlySpan<char> name)
    {
        foreach (string candidate in names)
        {
            if (name.SequenceEqual(candidate))
            {
                return true;
            }
        }

        return false;
    }
}
