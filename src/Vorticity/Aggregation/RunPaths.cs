using System;
using System.Globalization;
using System.IO;
using Vorticity.IO;

namespace Vorticity.Aggregating;

/// <summary>
/// Where the runs of a sort, and the rows a result sets aside, are written: files of the session's scratch directory, never
/// one in memory, that leave a tenth of its free space.
/// </summary>
internal sealed class RunPaths(VortexSessionOptions options)
{
    /// <summary>What a run's file is named with, before the process and a guid: what a sweep looks for.</summary>
    private const string Prefix = "vorticity-sort-";

    /// <summary>The age past which a run left in the scratch directory is one's that ended without deleting it.</summary>
    private static readonly TimeSpan LeftFor = TimeSpan.FromDays(1);

    private string? _directory;

    /// <summary>
    /// What the files of a run of about <paramref name="bytes"/> are named by, before their extension. The first run looks in
    /// the directory for the runs left there a day ago or more, and deletes them.
    /// </summary>
    /// <exception cref="VortexMemoryException">The directory lies in memory, or keeps too little free space.</exception>
    internal string New(long bytes)
    {
        if (_directory is null)
        {
            string directory = ScratchDirectories.Of(options.ScratchDirectory);
            if (DiskSpace.InMemory(directory))
            {
                throw new VortexMemoryException(
                    $"The sort needs to write runs, and its scratch directory {directory} lies on a file system in memory, which would take the memory the runs give back. Give its session a ScratchDirectory on a disk.");
            }

            _directory = directory;
            SweepLeftovers(directory);
        }

        if (DiskSpace.Free(_directory) is long free && free - bytes < free / 10)
        {
            throw new VortexMemoryException($"The sort needs to write a run of {bytes:N0} bytes, and its scratch directory {_directory} keeps too little free space.");
        }

        return Path.Combine(_directory, string.Create(CultureInfo.InvariantCulture, $"{Prefix}{Environment.ProcessId}-{Guid.NewGuid():N}"));
    }

    /// <summary>
    /// Deletes the runs left in <paramref name="directory"/> a day ago or more: a process that died with its sorts, or a run the
    /// system kept, open on a system that will not delete an open file. A sort runs for minutes, never a day.
    /// </summary>
    private static void SweepLeftovers(string directory)
    {
        try
        {
            foreach (string left in System.IO.Directory.EnumerateFiles(directory, Prefix + "*.vortex"))
            {
                if (DateTime.UtcNow - System.IO.File.GetLastWriteTimeUtc(left) > LeftFor)
                {
                    Leftovers.TryDelete(left, "sort.sweep");
                }
            }
        }
        catch (Exception refused) when (refused is IOException or UnauthorizedAccessException)
        {
            VortexTelemetry.LeftBehind(refused, "sort.sweep");
        }
    }
}
