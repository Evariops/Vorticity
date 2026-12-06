using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace Vorticity.Benchmarks;

/// <summary>
/// Whether the machine is in the state the gates' tables were set in: our reader as it stood at one commit, published once
/// with its runtime and kept outside the tree, timed against the reference on one axis as a recalibration pass times it,
/// beside the ratio that same binary read when the machine was quiet.
/// </summary>
/// <remarks>
/// <para>
/// A machine slower as a whole, warm or throttled, slows both readers and leaves a ratio as it was: a canary that timed
/// the reference alone would watch what does not move a verdict. What a gate cannot tell from a regression is a state
/// that slows our side alone. After a restart on 2026-12-05, 43 of 61 take lines and 16 of 24 ratio axes read over their
/// references, on encodings no change had touched, and the tree from before the change suspected read its references
/// again a few hours later. A build of ours that does not change with the code under test, and runs on the machine as it
/// is, moves with that state and with nothing else.
/// </para>
/// <para>
/// The kept binary is asked what a recalibration pass is asked, one axis measured and printed without a verdict, so any
/// commit since that pass existed can be the canary, and it never refuses a reference binary its own tables do not name.
/// Its runtime is published with it: a binary that took the runtime installed would move with a patch of the SDK.
/// </para>
/// <para>
/// It reads before a gate judges, and once more after only when the verdict is red or a table is about to be printed. A
/// state that raised our ratios cannot make a red green, but nothing shows that no state lowers them, so the reading
/// before is never skipped. A reading out of its tolerance leaves the verdicts printed and exits with
/// <see cref="NotInState"/>; a table is not printed at all.
/// </para>
/// </remarks>
internal static class Canary
{
    /// <summary>The exit of a gate that measured on a machine not in the state its tables were set in.</summary>
    internal const int NotInState = 3;

    /// <summary>The commit the kept binary is published from: `bench/canary.sh build` publishes it.</summary>
    internal const string Commit = "0991a88f";

    /// <summary>The axis it times: the steadiest of the ratio gate, which no change of the last months moved.</summary>
    internal const string Axis = "full scan";

    /// <summary>
    /// The ratio the kept binary reads on <see cref="Axis"/> under each reference binary, the median of quiet processes run
    /// at different hours, and its tolerance, the largest share by which one of them strayed from that median:
    /// `--canary 10` measures both and prints this line.
    /// </summary>
    private static readonly Dictionary<string, (double Standard, double Tolerance)> Standards = new(StringComparer.Ordinal)
    {
    };

    /// <summary>Where the kept binary lives: outside the tree, where no clean of it reaches.</summary>
    internal static string Directory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share", "vorticity", "canary", Commit);

    /// <summary>The kept binary.</summary>
    internal static string Binary =>
        Path.Combine(Directory, OperatingSystem.IsWindows() ? "Vorticity.Benchmarks.exe" : "Vorticity.Benchmarks");

    /// <summary>What one reading found.</summary>
    /// <param name="Ratio">The ratio the kept binary read, or null when it could not read one.</param>
    /// <param name="Standard">The standard under the running reference binary, or null when none is recorded.</param>
    /// <param name="Tolerance">The share of the standard a reading may stray by.</param>
    /// <param name="Problem">Why no ratio was read, or null.</param>
    internal readonly record struct Reading(double? Ratio, double? Standard, double Tolerance, string? Problem)
    {
        /// <summary>Whether the reading says the machine is out of state: a ratio read, a standard recorded, and the ratio past its tolerance.</summary>
        internal bool OutOfState => Ratio is { } ratio && Standard is { } standard && Math.Abs((ratio / standard) - 1) > Tolerance;

        /// <summary>The reading as one line of a gate's output.</summary>
        internal string Line(string when) =>
            Problem is { } problem
                ? $"  canary {when}: none, {problem}"
                : Standard is not { } standard
                    ? string.Create(CultureInfo.InvariantCulture, $"  canary {when}: {Ratio:F3}, no standard recorded under this reference binary")
                    : string.Create(
                        CultureInfo.InvariantCulture,
                        $"  canary {when}: {Ratio:F3} against {standard:F3} ({((Ratio!.Value / standard) - 1) * 100:+0.0;-0.0}%, tolerance {Tolerance * 100:F1}%){(OutOfState ? ": MACHINE NOT IN STATE" : ": in state")}");
    }

    /// <summary>Reads the machine's state, timing <see cref="Axis"/> over <paramref name="file"/> with the kept binary.</summary>
    /// <param name="file">The ratio gate's file, which the kept binary is told of, living outside the tree.</param>
    internal static async Task<Reading> ReadAsync(string file)
    {
        (double Standard, double Tolerance)? standard =
            RustReader.Fingerprint is { } running && Standards.TryGetValue(running, out var known) ? known : null;
        if (!System.IO.File.Exists(Binary))
        {
            return new Reading(null, standard?.Standard, standard?.Tolerance ?? 0, $"no kept binary at {Binary}: bench/canary.sh build");
        }

        (double? ratio, string? problem) = await TimeAsync(file).ConfigureAwait(false);
        return new Reading(ratio, standard?.Standard, standard?.Tolerance ?? 0, problem);
    }

    /// <summary>
    /// Reads the canary <paramref name="count"/> times, one process each, and prints the standard and tolerance to record
    /// under the running reference binary. Run on a quiet machine, at different hours: the spread of one sitting is narrower
    /// than what a gate meets from one day to the next.
    /// </summary>
    internal static async Task<int> MeasureAsync(string file, int count)
    {
        if (!System.IO.File.Exists(Binary))
        {
            Console.Error.WriteLine($"No kept binary at {Binary}. Publish it with: bench/canary.sh build");
            return 2;
        }

        List<double> ratios = [];
        for (int i = 0; i < count; i++)
        {
            (double? ratio, string? problem) = await TimeAsync(file).ConfigureAwait(false);
            if (ratio is not { } read)
            {
                Console.Error.WriteLine($"Reading {i + 1} failed: {problem}");
                return 2;
            }

            ratios.Add(read);
            Console.Out.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  reading {i + 1} of {count}: {read:F4}"));
        }

        double[] sorted = [.. ratios.Order()];
        double median = sorted.Length % 2 == 1
            ? sorted[sorted.Length / 2]
            : (sorted[(sorted.Length / 2) - 1] + sorted[sorted.Length / 2]) / 2;
        double tolerance = ratios.Max(r => Math.Abs((r / median) - 1));
        Console.Out.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"canary {Commit} on \"{Axis}\": median {median:F4}, from {sorted[0]:F4} to {sorted[^1]:F4} over {count} processes, " +
            $"tolerance {tolerance * 100:F1}%. Record it in Canary.Standards, with the date and the load:"));
        Console.Out.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"        [\"{RustReader.Fingerprint ?? "unknown"}\"] = ({median:F4}, {tolerance:F4}),"));
        return 0;
    }

    /// <summary>One process of the kept binary, which measures <see cref="Axis"/> once and prints it as a pass does.</summary>
    private static async Task<(double? Ratio, string? Problem)> TimeAsync(string file)
    {
        ProcessStartInfo start = new ProcessStartInfo(Binary)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.Environment["VORTICITY_VXBENCH"] = RustReader.ExpectedPath;
        start.Environment["VORTICITY_BENCH_DATA"] = file;
        start.ArgumentList.Add("--ratio-check");
        start.ArgumentList.Add(Axis);
        start.ArgumentList.Add(RatioCheck.PassFlag);

        using Process child = Process.Start(start) ?? throw new InvalidOperationException("Could not start the canary.");
        Task<string> output = child.StandardOutput.ReadToEndAsync();
        Task<string> errors = child.StandardError.ReadToEndAsync();
        await child.WaitForExitAsync().ConfigureAwait(false);
        string printed = await output.ConfigureAwait(false);
        string failed = await errors.ConfigureAwait(false);
        if (child.ExitCode != 0)
        {
            return (null, $"the kept binary exited with {child.ExitCode}: {failed.Trim()}");
        }

        foreach (string line in printed.Split('\n'))
        {
            string[] parts = line.TrimEnd('\r').Split('\t');
            if (parts.Length == 4 && parts[0] == "PASS" && parts[1] == Axis &&
                double.TryParse(parts[2], CultureInfo.InvariantCulture, out double ratio))
            {
                return (ratio, null);
            }
        }

        return (null, "the kept binary printed no measure of its axis");
    }
}
