using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.IO;
using Vorticity.Parquet;
using Xunit;

namespace Vorticity.Tests;

/// <summary>What a test asks of the process it runs in, a 64-bit one or a 32-bit one.</summary>
internal static class HostProcess
{
    /// <summary>For a case about the mapping of a path: skipped in a 32-bit process, which reads every path positionally (<see cref="VortexSession.MapsFiles"/>).</summary>
    internal static void MapsFiles() => Assert.SkipUnless(VortexSession.Default.MapsFiles, "a 32-bit process maps no file it opens from a path");

    /// <summary>For a case over a record of <see langword="nint"/> members: skipped in a 32-bit process, which refuses them, their column being of 64-bit integers.</summary>
    internal static void HasNativeIntegersOf64Bits() => Assert.SkipUnless(Environment.Is64BitProcess, "a 32-bit process maps no nint to a column of 64-bit integers");

    /// <summary>
    /// The start of a process of its own for one test of this assembly, <paramref name="method"/> of <paramref name="type"/>, its
    /// output read: under <c>dotnet</c>, but for a 32-bit process, whose machine has a 64-bit one and which starts by its own host.
    /// </summary>
    internal static ProcessStartInfo Alone(Type type, string method)
    {
        ProcessStartInfo start = new ProcessStartInfo(Environment.Is64BitProcess ? "dotnet" : Environment.ProcessPath!)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        if (Environment.Is64BitProcess)
        {
            start.ArgumentList.Add("exec");
            start.ArgumentList.Add(type.Assembly.Location);
        }

        start.ArgumentList.Add("-method");
        start.ArgumentList.Add($"{type.FullName}.{method}");
        start.ArgumentList.Add("-noLogo");
        return start;
    }

    /// <summary>
    /// Opens the file at <paramref name="path"/> for a case that counts what a scan of a mapped file reads and holds, whichever the
    /// process: a 32-bit one maps no path, but reads from the mapping it is given as a 64-bit one does.
    /// </summary>
    internal static ValueTask<VortexFile> OpenMappedAsync(VortexSession session, string path, CancellationToken cancellationToken) =>
        session.MapsFiles
            ? session.OpenAsync(path, cancellationToken: cancellationToken)
            : session.OpenAsync(MemoryMappedSegmentSource.Open(path), cancellationToken: cancellationToken);

    /// <summary>As <see cref="OpenMappedAsync(VortexSession, string, CancellationToken)"/>, a Parquet file.</summary>
    internal static ValueTask<ParquetFile> OpenMappedAsync(VortexSession session, string path, ParquetOpenOptions options, CancellationToken cancellationToken) =>
        session.MapsFiles
            ? ParquetFile.OpenAsync(path, options, session, cancellationToken)
            : ParquetFile.OpenAsync(MemoryMappedSegmentSource.Open(path), options, session, cancellationToken);
}
