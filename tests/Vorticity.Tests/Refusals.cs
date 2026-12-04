using System;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Threading.Tasks;
using Xunit;

namespace Vorticity.Tests;

/// <summary>What a test of hostile or mutated input asks of a reader: that it reads, or refuses as it says it does, and nothing else.</summary>
internal static class Refusals
{
    /// <summary>
    /// Runs <paramref name="read"/>, which may read its input or refuse it with <typeparamref name="TRefusal"/>; anything else
    /// it throws fails the test. True when it read.
    /// </summary>
    internal static bool ReadOrRefused<TRefusal>(Action read)
        where TRefusal : Exception
    {
        Exception? thrown = Record.Exception(read);
        Assert.True(thrown is null or TRefusal, $"Only a {typeof(TRefusal).Name} may come out, and this came: {thrown}");
        return thrown is null;
    }

    /// <summary>The same for a read that may refuse in either of two ways, as a reader refuses a malformed input or an unsupported one.</summary>
    internal static bool ReadOrRefused<TRefusal, TOther>(Action read)
        where TRefusal : Exception
        where TOther : Exception
    {
        Exception? thrown = Record.Exception(read);
        Assert.True(thrown is null or TRefusal or TOther, $"Only a {typeof(TRefusal).Name} or a {typeof(TOther).Name} may come out, and this came: {thrown}");
        return thrown is null;
    }

    /// <summary>The same for a read that awaits.</summary>
    internal static async Task<bool> ReadOrRefusedAsync<TRefusal>(Func<Task> read)
        where TRefusal : Exception
    {
        Exception? thrown = await Record.ExceptionAsync(read);
        Assert.True(thrown is null or TRefusal, $"Only a {typeof(TRefusal).Name} may come out, and this came: {thrown}");
        return thrown is null;
    }

    /// <summary>
    /// Deletes a test's directory and all it holds. One the system keeps, a file a mapping still holds, is told in the test's
    /// output rather than fail a test whose own outcome matters more; any other failure goes on.
    /// </summary>
    internal static void DeleteDirectory(string directory)
    {
        Exception? kept = Record.Exception(() => Directory.Delete(directory, recursive: true));
        if (kept is null or DirectoryNotFoundException)
        {
            return;
        }

        if (kept is not (IOException or UnauthorizedAccessException))
        {
            ExceptionDispatchInfo.Throw(kept);
        }

        TestContext.Current.TestOutputHelper?.WriteLine($"Left {directory} behind: {kept.Message}");
    }

    /// <summary>The same for a test's file.</summary>
    internal static void DeleteFile(string path)
    {
        Exception? kept = Record.Exception(() => System.IO.File.Delete(path));
        if (kept is null)
        {
            return;
        }

        if (kept is not (IOException or UnauthorizedAccessException))
        {
            ExceptionDispatchInfo.Throw(kept);
        }

        TestContext.Current.TestOutputHelper?.WriteLine($"Left {path} behind: {kept.Message}");
    }
}
