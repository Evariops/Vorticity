using System;
using System.IO;

namespace Vorticity.Benchmarks.Queries;

/// <summary>The deletes of what a bench wrote for itself: one the system keeps is said on the error output, never thrown over the bench's numbers.</summary>
internal static class Leftover
{
    /// <summary>Deletes <paramref name="directory"/> and all it holds, or says what it kept.</summary>
    internal static void DeleteDirectory(string directory)
    {
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (Exception kept) when (kept is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Left {directory} behind: {kept.Message}");
        }
    }
}
