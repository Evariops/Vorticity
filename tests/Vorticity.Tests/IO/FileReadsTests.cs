using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using Vorticity.IO;
using Xunit;
using static Vorticity.Tests.IO.IoTestData;

namespace Vorticity.Tests.IO;

/// <summary>
/// A read of a whole destination, which no thread waits for, hands back the file's bytes, says when the file ends first, and throws
/// the system's failure, whichever thread served it.
/// </summary>
public sealed class FileReadsTests
{
    [Fact]
    public async Task AReadIsWholeOrSaysTheFileEndedFirst()
    {
        byte[] content = Pattern(10_240);
        using TempFile file = new TempFile(content);
        using SafeFileHandle handle = System.IO.File.OpenHandle(file.Path_, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);

        // Again and again, so that the kept reads serve one another.
        for (int round = 0; round < 8; round++)
        {
            byte[] read = new byte[4_096];
            Assert.True(await FileReads.ReadWholeAsync(handle, read, 1_000));
            Assert.Equal(content.AsSpan(1_000, 4_096).ToArray(), read);

            // 2 048 bytes are left past 8 192: the file ends first.
            Assert.False(await FileReads.ReadWholeAsync(handle, new byte[4_096], 8_192));
            Assert.True(await FileReads.ReadWholeAsync(handle, Memory<byte>.Empty, 0));
        }
    }

    [Fact]
    public async Task AFailureOfTheSystemIsThrown()
    {
        using TempFile file = new TempFile(Pattern(4_096));
        using SafeFileHandle writeOnly = System.IO.File.OpenHandle(file.Path_, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
        await Assert.ThrowsAnyAsync<Exception>(async () => await FileReads.ReadWholeAsync(writeOnly, new byte[1_024], 0));

        // The read that failed was given back, and the next one is served.
        using SafeFileHandle readable = System.IO.File.OpenHandle(file.Path_, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        Assert.True(await FileReads.ReadWholeAsync(readable, new byte[1_024], 0));
    }
}
