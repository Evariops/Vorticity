using System;
using System.Globalization;
using System.IO;

namespace Vorticity;

/// <summary>
/// The cores Linux lets the process compute on now: those it may run on, and the share of their time its container has, read
/// from its cgroup, v2 then v1. .NET counts them once, as the process starts (<see cref="Environment.ProcessorCount"/>): a
/// container given more cores, or fewer, while it runs would go unseen.
/// </summary>
/// <remarks>Read by the slow timer of the process's budget (<see cref="QueryMemoryBudget"/>), as the container's memory is.</remarks>
internal static class ContainerCores
{
    // What tells the runtime its count, whatever the container has.
    private static readonly bool s_isSet = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DOTNET_PROCESSOR_COUNT"));

    /// <summary>
    /// The cores of the process now, reckoned as .NET does as it starts; null outside Linux, when the system does not tell them,
    /// or when the host set their number itself.
    /// </summary>
    internal static int? Read()
    {
        if (!OperatingSystem.IsLinux() || s_isSet || Allowed(Cgroup.ReadText("/proc/self/status")) is not { } allowed)
        {
            return null;
        }

        string? cgroups = Cgroup.ReadText(Cgroup.OfProcess);
        double? share = ShareV2("/sys/fs/cgroup", Cgroup.PathOf(cgroups, controller: null)) ?? ShareV1("/sys/fs/cgroup/cpu", Cgroup.PathOf(cgroups, "cpu"));
        return Count(allowed, share);
    }

    /// <summary>The cores of a process that may run on <paramref name="allowed"/> of them, for as much time as <paramref name="share"/> of them have: whole ones, one at least.</summary>
    internal static int Count(int allowed, double? share) => share is { } cores ? (int)Math.Clamp(Math.Ceiling(cores), 1, allowed) : allowed;

    /// <summary>
    /// How many cores' time the group at <paramref name="path"/> has, the least of its own and of those above it, in the files of
    /// v2: <c>cpu.max</c>, a time and the period it is given for, or <c>max</c>. Null when none is held.
    /// </summary>
    internal static double? ShareV2(string root, string path)
    {
        double? least = null;
        foreach (string directory in Cgroup.Upwards(root, path))
        {
            if (Cgroup.ReadText(Path.Join(directory, "cpu.max")) is { } text && text.IndexOf(' ') is > 0 and int space)
            {
                least = Least(least, text.AsSpan(0, space), text.AsSpan(space));
            }
        }

        return least;
    }

    /// <summary><see cref="ShareV2"/> in the files of v1, a time of -1 for no limit.</summary>
    internal static double? ShareV1(string root, string path)
    {
        double? least = null;
        foreach (string directory in Cgroup.Upwards(root, path))
        {
            if (Cgroup.ReadText(Path.Join(directory, "cpu.cfs_quota_us")) is { } time && Cgroup.ReadText(Path.Join(directory, "cpu.cfs_period_us")) is { } period)
            {
                least = Least(least, time, period);
            }
        }

        return least;
    }

    private static double? Least(double? least, ReadOnlySpan<char> time, ReadOnlySpan<char> period) =>
        long.TryParse(time.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out long given)
        && long.TryParse(period.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out long each)
        && given > 0 && each > 0
            ? Math.Min(least ?? double.MaxValue, (double)given / each)
            : least;

    /// <summary>
    /// How many cores the process may run on, in <paramref name="status"/>, its <c>/proc/self/status</c>: ranges and single ones
    /// after <c>Cpus_allowed_list</c>. Null when it tells none.
    /// </summary>
    internal static int? Allowed(string? status)
    {
        const string Name = "Cpus_allowed_list:";
        foreach (ReadOnlySpan<char> line in (status ?? string.Empty).AsSpan().EnumerateLines())
        {
            if (!line.StartsWith(Name, StringComparison.Ordinal))
            {
                continue;
            }

            int count = 0;
            ReadOnlySpan<char> list = line[Name.Length..].Trim();
            foreach (Range part in list.Split(','))
            {
                ReadOnlySpan<char> range = list[part];
                int dash = range.IndexOf('-');
                if (!int.TryParse(dash < 0 ? range : range[..dash], NumberStyles.None, CultureInfo.InvariantCulture, out int first)
                    || !int.TryParse(range[(dash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out int last)
                    || last < first)
                {
                    return null;
                }

                count += last - first + 1;
            }

            return count > 0 ? count : null;
        }

        return null;
    }
}
