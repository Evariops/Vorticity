using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;

namespace Vorticity;

/// <summary>
/// What the machine says of its memory: what it has, and what a program could still take of it without the system writing
/// another's to its swap. Null where the system tells neither. Outside a container nothing but this tells the library that
/// another program took the memory its ceiling counts on: the collector names the machine's whole, and reads what is left of
/// it as it collects alone.
/// </summary>
/// <remarks>Read by the slow timer of the process's budget (<see cref="QueryMemoryBudget"/>), as a container's is, never by a thread that takes memory.</remarks>
/// <param name="Total">The machine's memory in bytes.</param>
/// <param name="Available">What of it a program could still take, the clean pages of the files the system keeps included.</param>
internal sealed partial record MachineMemory(long Total, long Available)
{
    /// <summary>The machine's memory now; null where the system does not tell it.</summary>
    internal static MachineMemory? Read()
    {
        if (OperatingSystem.IsLinux())
        {
            return ReadText("/proc/meminfo") is { } text ? Parse(text) : null;
        }

        if (OperatingSystem.IsWindows())
        {
            MemoryStatus status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
            return GlobalMemoryStatusEx(ref status) ? Of(status.TotalPhysical, status.AvailablePhysical) : null;
        }

        // The share of its memory the system counts free or quick to free, in hundredths: what the runtime's collector reads.
        return OperatingSystem.IsMacOS() && ReadControl("hw.memsize") is { } size && ReadControl("kern.memorystatus_level") is { } level and <= 100
            ? Of(size, size / 100 * level)
            : null;
    }

    /// <summary>The bytes the process holds of its own, as Linux tells them; null on another system.</summary>
    internal static long? ReadOwn() =>
        OperatingSystem.IsLinux() && ReadText("/proc/self/statm") is { } text ? ParseOwn(text, Environment.SystemPageSize) : null;

    /// <summary>
    /// What <paramref name="text"/>, Linux's <c>/proc/self/statm</c>, tells of the process, in pages of <paramref name="page"/>
    /// bytes: those it holds, its second count, less those of files and of memory it shares, its third. Null when a count lacks.
    /// </summary>
    internal static long? ParseOwn(string text, int page)
    {
        Span<Range> counts = stackalloc Range[4];
        return text.AsSpan().Split(counts, ' ') >= 3
            && long.TryParse(text.AsSpan()[counts[1]], NumberStyles.None, CultureInfo.InvariantCulture, out long resident)
            && long.TryParse(text.AsSpan()[counts[2]], NumberStyles.None, CultureInfo.InvariantCulture, out long shared)
            ? Math.Max(0, resident - shared) * page
            : null;
    }

    /// <summary>The memory <paramref name="text"/> tells, Linux's <c>/proc/meminfo</c>; null when a count lacks, as before Linux 3.14.</summary>
    internal static MachineMemory? Parse(string text)
    {
        ulong total = 0;
        ulong? available = null;
        foreach (ReadOnlySpan<char> line in text.AsSpan().EnumerateLines())
        {
            if (line.StartsWith("MemTotal:", StringComparison.Ordinal))
            {
                total = Kilobytes(line["MemTotal:".Length..]) ?? 0;
            }
            else if (line.StartsWith("MemAvailable:", StringComparison.Ordinal))
            {
                available = Kilobytes(line["MemAvailable:".Length..]);
                break;
            }
        }

        return available is { } left ? Of(total, left) : null;
    }

    private static MachineMemory? Of(ulong total, ulong available) =>
        total is > 0 and <= long.MaxValue / 2 ? new MachineMemory((long)total, (long)Math.Min(available, total)) : null;

    /// <summary>The bytes of a count in kilobytes, <c>64914064 kB</c>.</summary>
    private static ulong? Kilobytes(ReadOnlySpan<char> count)
    {
        count = count.Trim();
        int unit = count.IndexOf(' ');
        return ulong.TryParse(unit < 0 ? count : count[..unit], NumberStyles.None, CultureInfo.InvariantCulture, out ulong kilobytes)
            && kilobytes <= ulong.MaxValue >> 10
            ? kilobytes << 10
            : null;
    }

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

    /// <summary>A number the macOS kernel names, of four bytes or of eight; null when it names none so.</summary>
    private static ulong? ReadControl(string name)
    {
        ulong value = 0;
        nuint length = sizeof(ulong);
        return SystemControlByName(name, ref value, ref length, 0, 0) == 0 ? value : null;
    }

    [LibraryImport("kernel32.dll", SetLastError = false)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GlobalMemoryStatusEx(ref MemoryStatus status);

    [LibraryImport("libSystem.dylib", EntryPoint = "sysctlbyname", StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial int SystemControlByName(string name, ref ulong value, ref nuint length, nint newValue, nuint newLength);

    /// <summary>What Windows writes of its memory: <c>MEMORYSTATUSEX</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length;
        public uint Load;
        public ulong TotalPhysical;
        public ulong AvailablePhysical;
        public ulong TotalPageFile;
        public ulong AvailablePageFile;
        public ulong TotalVirtual;
        public ulong AvailableVirtual;
        public ulong AvailableExtendedVirtual;
    }
}
