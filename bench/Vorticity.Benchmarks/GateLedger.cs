using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;

namespace Vorticity.Benchmarks;

/// <summary>
/// The register of the gates' runs, one line a run in <c>~/.cache/vorticity/gates/runs.tsv</c>: when, which gate and
/// mode, its exit, the commit and the tree of <c>src/</c> it measured, the reference binary, the load, the canary before
/// and after, then each line's ratio. A number read once is read again from here rather than measured again, and the
/// canary's tolerance is worked out from its rows.
/// </summary>
internal static partial class GateLedger
{
    /// <summary>The register.</summary>
    internal static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache", "vorticity", "gates", "runs.tsv");

    private const string Header =
        "utc\tgate\tmode\texit\tcommit\tsrc\tshim\tload\tcanary_before\tcanary_after\tratios";

    /// <summary>Appends one run. A register that cannot be written is said once and costs the gate nothing.</summary>
    /// <param name="gate">The gate: ratio, throughput, take or write.</param>
    /// <param name="mode">check, recalibrate or carry.</param>
    /// <param name="exit">The gate's exit.</param>
    /// <param name="before">The canary read before measuring.</param>
    /// <param name="after">The canary read after, or null when it was not read.</param>
    /// <param name="ratios">Each line's ratio: the run's median, or the largest of the passes, which a table takes.</param>
    internal static async Task AppendAsync(
        string gate, string mode, int exit, Canary.Reading before, Canary.Reading? after, IEnumerable<(string Name, double Ratio)> ratios)
    {
        string root = RepositoryRoot();
        string commit = await GitAsync(root, "rev-parse", "--short=12", "HEAD").ConfigureAwait(false) ?? "unknown";
        string dirty = string.IsNullOrEmpty(await GitAsync(root, "status", "--porcelain", "--", "src").ConfigureAwait(false)) ? string.Empty : "+dirty";
        string src = await GitAsync(root, "rev-parse", "--short=12", "HEAD:src").ConfigureAwait(false) ?? "unknown";

        StringBuilder line = new StringBuilder();
        line.Append(DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)).Append('\t')
            .Append(gate).Append('\t').Append(mode).Append('\t').Append(exit.ToString(CultureInfo.InvariantCulture)).Append('\t')
            .Append(commit).Append('\t').Append(src).Append(dirty).Append('\t')
            .Append(RustReader.Fingerprint ?? "none").Append('\t')
            .Append(Load() is { } load ? load.ToString("F2", CultureInfo.InvariantCulture) : "-").Append('\t')
            .Append(Ratio(before)).Append('\t').Append(after is { } read ? Ratio(read) : "-").Append('\t');
        bool first = true;
        foreach ((string name, double ratio) in ratios)
        {
            line.Append(first ? string.Empty : ";").Append(name).Append('=').Append(ratio.ToString("R", CultureInfo.InvariantCulture));
            first = false;
        }

        line.Append('\n');
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            bool fresh = !System.IO.File.Exists(FilePath);
            await System.IO.File.AppendAllTextAsync(FilePath, (fresh ? Header + "\n" : string.Empty) + line).ConfigureAwait(false);
            Console.Out.WriteLine($"  run registered in {FilePath}");
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"  run not registered: {failure.Message}");
        }
    }

    private static string Ratio(Canary.Reading reading) =>
        reading.Ratio is { } ratio ? ratio.ToString("F4", CultureInfo.InvariantCulture) : "-";

    /// <summary>The load average over the last minute, or null where the system does not give it.</summary>
    private static unsafe double? Load()
    {
        if (OperatingSystem.IsWindows())
        {
            return null;
        }

        double one;
        return GetLoadAverage(&one, 1) == 1 ? one : null;
    }

    [LibraryImport("libc", EntryPoint = "getloadavg")]
    private static unsafe partial int GetLoadAverage(double* loads, int count);

    /// <summary>The repository the gate runs from, found above its assembly as the corpus is.</summary>
    private static string RepositoryRoot()
    {
        DirectoryInfo? directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (Path.Exists(Path.Combine(directory.FullName, ".git")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        return Environment.CurrentDirectory;
    }

    /// <summary>What git prints for <paramref name="arguments"/> in <paramref name="root"/>, trimmed; null when it fails.</summary>
    private static async Task<string?> GitAsync(string root, params string[] arguments)
    {
        ProcessStartInfo start = new ProcessStartInfo("git")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add("-C");
        start.ArgumentList.Add(root);
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        try
        {
            using Process git = Process.Start(start) ?? throw new InvalidOperationException("git did not start.");
            Task<string> output = git.StandardOutput.ReadToEndAsync();
            Task<string> errors = git.StandardError.ReadToEndAsync();
            await git.WaitForExitAsync().ConfigureAwait(false);
            string printed = await output.ConfigureAwait(false);
            _ = await errors.ConfigureAwait(false);
            return git.ExitCode == 0 ? printed.Trim() : null;
        }
        catch (Exception failure) when (failure is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return null;
        }
    }
}
