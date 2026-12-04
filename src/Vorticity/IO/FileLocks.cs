using System;
using System.IO;

namespace Vorticity.IO;

/// <summary>What an open refused by a lock another handle holds looks like, apart from every other failure to open.</summary>
internal static class FileLocks
{
    /// <summary>The <c>HResult</c> of Windows' sharing violation.</summary>
    private const int SharingViolation = unchecked((int)0x80070020);

    /// <summary><c>EWOULDBLOCK</c> on Linux, which .NET's <see cref="FileShare.None"/> lock (<c>flock</c>) returns when another holds it.</summary>
    private const int LinuxWouldBlock = 11;

    /// <summary><c>EWOULDBLOCK</c> on macOS and the BSDs.</summary>
    private const int BsdWouldBlock = 35;

    /// <summary>Whether <paramref name="failure"/> is an open refused because another handle holds the file exclusively.</summary>
    internal static bool HeldByAnother(IOException failure) =>
        failure.HResult == (OperatingSystem.IsWindows() ? SharingViolation
            : OperatingSystem.IsLinux() || OperatingSystem.IsAndroid() ? LinuxWouldBlock : BsdWouldBlock);
}
