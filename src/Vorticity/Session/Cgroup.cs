using System;
using System.Collections.Generic;
using System.IO;

namespace Vorticity;

/// <summary>The group of processes Linux holds the process in, a container's most often, as its files tell it.</summary>
internal static class Cgroup
{
    /// <summary>The file that says which groups the process is in.</summary>
    internal const string OfProcess = "/proc/self/cgroup";

    /// <summary>
    /// The process's group in <paramref name="cgroups"/>, its <see cref="OfProcess"/>: for v2 the unified hierarchy's
    /// (<c>0::/path</c>), for v1 the one of <paramref name="controller"/>; the root when the file says none, as in a namespace of
    /// cgroups, whose root is the container's own.
    /// </summary>
    /// <param name="cgroups">The file's text; null for none.</param>
    /// <param name="controller">What holds the group in v1, <c>memory</c> or <c>cpu</c>; null for v2, whose hierarchy is one.</param>
    internal static string PathOf(string? cgroups, string? controller)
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
            bool isIt = controller is null && line[..first].SequenceEqual("0") && controllers.IsEmpty;
            foreach (Range name in controllers.Split(','))
            {
                isIt |= controller is not null && controllers[name].SequenceEqual(controller);
            }

            if (isIt)
            {
                return line[(first + second + 2)..].ToString();
            }
        }

        return "/";
    }

    /// <summary>
    /// The directory of the group at <paramref name="path"/> under the mount <paramref name="root"/>, then those of the groups
    /// above it, up to the root: the kernel holds the process to the limits of them all.
    /// </summary>
    internal static IEnumerable<string> Upwards(string root, string path)
    {
        string? directory = Path.Join(root, path.TrimStart('/'));
        while (directory is not null && directory.Length >= root.Length)
        {
            yield return directory;
            directory = directory.Length > root.Length ? Path.GetDirectoryName(directory) : null;
        }
    }

    /// <summary>The text of a file of the kernel's; null when it is not there or not readable.</summary>
    internal static string? ReadText(string path)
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
}
