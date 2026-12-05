using System;
using System.IO;

namespace Vorticity.IO;

/// <summary>
/// The deletes of the files and directories the library made for itself, which nothing waits on: a scratch run, a temporary
/// file, a job's inputs. One the system keeps, held open on a system that will not delete it or under a directory turned
/// read-only, is counted under <c>vortex.files.left_behind</c> by its site, and the caller goes on.
/// </summary>
internal static class Leftovers
{
    /// <summary>Deletes the file <paramref name="path"/>: true once it is gone, false when the system kept it, counted by <paramref name="site"/>.</summary>
    internal static bool TryDelete(string path, string site)
    {
        try
        {
            System.IO.File.Delete(path);
            return true;
        }
        catch (DirectoryNotFoundException)
        {
            // Its directory went first, with it.
            return true;
        }
        catch (Exception kept) when (kept is IOException or UnauthorizedAccessException)
        {
            VortexTelemetry.LeftBehind(kept, site);
            return false;
        }
    }

    /// <summary>
    /// Deletes the directory <paramref name="path"/> and all it holds: true once it is gone, false when the system kept some
    /// of it, counted by <paramref name="site"/>.
    /// </summary>
    internal static bool TryDeleteDirectory(string path, string site)
    {
        try
        {
            Directory.Delete(path, recursive: true);
            return true;
        }
        catch (DirectoryNotFoundException)
        {
            // Gone already.
            return true;
        }
        catch (Exception kept) when (kept is IOException or UnauthorizedAccessException)
        {
            VortexTelemetry.LeftBehind(kept, site);
            return false;
        }
    }
}
