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
/// The ratio does not see a machine shared, a build beside the gate slowing both readers alike, so a reading also names
/// the busiest other process, and one past <see cref="BusyCores"/> puts the machine out of state whatever the ratio says.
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
        // 2026-12-06, the M4 Pro: 20 processes in two sittings, 10 at 16:14 under a load of 4.5 to 6.4 and 10 at 17:15
        // under 2.8 to 3.0, from 0.4068 to 0.4384.
        ["ce29a58870e3"] = (0.4193, 0.0457),
    };

    /// <summary>Where the kept binary lives: outside the tree, where no clean of it reaches.</summary>
    internal static string Directory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share", "vorticity", "canary", Commit);

    /// <summary>The kept binary.</summary>
    internal static string Binary =>
        Path.Combine(Directory, OperatingSystem.IsWindows() ? "Vorticity.Benchmarks.exe" : "Vorticity.Benchmarks");

    /// <summary>
    /// The share of a core another process may take while the gate measures: more, and the machine is busy. A build beside a
    /// gate, at a load of 15 to 21, left the canary's ratio within 0.7 % of its standard while it pushed one axis 22 % over
    /// and pulled others 16 % under (2026-12-06): a ratio does not see a machine shared, a process list does.
    /// `bench/duckdb.sh` holds a row back on the same half core.
    /// </summary>
    private const double BusyCores = 0.5;

    /// <summary>What one reading found.</summary>
    /// <param name="Ratio">The ratio the kept binary read, or null when it could not read one.</param>
    /// <param name="Standard">The standard under the running reference binary, or null when none is recorded.</param>
    /// <param name="Tolerance">The share of the standard a reading may stray by.</param>
    /// <param name="Problem">Why no ratio was read, or null.</param>
    /// <param name="Busiest">The busiest other process as the reading ended, and the cores it took, or null when none was read.</param>
    internal readonly record struct Reading(double? Ratio, double? Standard, double Tolerance, string? Problem, (string Name, double Cores)? Busiest = null)
    {
        /// <summary>Whether another process took more than <see cref="BusyCores"/> as the reading ended.</summary>
        internal bool Busy => Busiest is { Cores: > BusyCores };

        /// <summary>
        /// Whether the reading says the machine is out of state: another process busy, or a ratio read under a recorded
        /// standard and past its tolerance.
        /// </summary>
        internal bool OutOfState => Busy || (Ratio is { } ratio && Standard is { } standard && Math.Abs((ratio / standard) - 1) > Tolerance);

        /// <summary>The reading as one line of a gate's output.</summary>
        internal string Line(string when)
        {
            string busy = Busiest is { } other
                ? string.Create(CultureInfo.InvariantCulture, $"; busiest other process {other.Name} at {other.Cores:F1} cores{(Busy ? ", busy" : string.Empty)}")
                : string.Empty;
            string verdict = OutOfState ? ": MACHINE NOT IN STATE" : ": in state";
            return Problem is { } problem
                ? $"  canary {when}: none, {problem}{busy}{(Busy ? verdict : string.Empty)}"
                : Standard is not { } standard
                    ? string.Create(CultureInfo.InvariantCulture, $"  canary {when}: {Ratio:F3}, no standard recorded under this reference binary{busy}{(Busy ? verdict : string.Empty)}")
                    : string.Create(
                        CultureInfo.InvariantCulture,
                        $"  canary {when}: {Ratio:F3} against {standard:F3} ({((Ratio!.Value / standard) - 1) * 100:+0.0;-0.0}%, tolerance {Tolerance * 100:F1}%){busy}{verdict}");
        }
    }

    /// <summary>Reads the machine's state, timing <see cref="Axis"/> over <paramref name="file"/> with the kept binary.</summary>
    /// <param name="file">The ratio gate's file, which the kept binary is told of, living outside the tree.</param>
    internal static async Task<Reading> ReadAsync(string file)
    {
        (double Standard, double Tolerance)? standard =
            RustReader.Fingerprint is { } running && Standards.TryGetValue(running, out var known) ? known : null;
        if (!System.IO.File.Exists(Binary))
        {
            return new Reading(
                null, standard?.Standard, standard?.Tolerance ?? 0, $"no kept binary at {Binary}: bench/canary.sh build",
                await BusiestAsync().ConfigureAwait(false));
        }

        (double? ratio, string? problem) = await TimeAsync(file).ConfigureAwait(false);
        return new Reading(ratio, standard?.Standard, standard?.Tolerance ?? 0, problem, await BusiestAsync().ConfigureAwait(false));
    }

    /// <summary>The busiest process other than this one, by the share of a core `ps` gives it; null where `ps` gives nothing.</summary>
    private static async Task<(string Name, double Cores)?> BusiestAsync()
    {
        if (OperatingSystem.IsWindows())
        {
            return null;
        }

        ProcessStartInfo start = new ProcessStartInfo("ps")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (string argument in (string[])["-Ao", "pid=,pcpu=,comm="])
        {
            start.ArgumentList.Add(argument);
        }

        string printed;
        try
        {
            using Process ps = Process.Start(start) ?? throw new InvalidOperationException("ps did not start.");
            Task<string> output = ps.StandardOutput.ReadToEndAsync();
            Task<string> errors = ps.StandardError.ReadToEndAsync();
            await ps.WaitForExitAsync().ConfigureAwait(false);
            printed = await output.ConfigureAwait(false);
            _ = await errors.ConfigureAwait(false);
        }
        catch (Exception failure) when (failure is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return null;
        }

        int self = Environment.ProcessId;
        (string Name, double Cores)? busiest = null;
        foreach (string line in printed.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string[] parts = line.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 3 && int.TryParse(parts[0], CultureInfo.InvariantCulture, out int pid) && pid != self &&
                double.TryParse(parts[1], CultureInfo.InvariantCulture, out double percent) && percent / 100 > (busiest?.Cores ?? 0))
            {
                busiest = (Path.GetFileName(parts[2]), percent / 100);
            }
        }

        return busiest;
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
