// Every reference binary a gate is calibrated under has the canary's standard recorded under it, or the gate no longer
// judges the machine's state by its canary: it prints that no standard is recorded, and only the busiest other process
// can put the machine out of state.
//
// THE ORACLE IS THE BENCH'S OWN SOURCES: the fingerprints the gates name, and those Canary.Standards records.
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace Vorticity.Tests.Api;

public sealed class CanaryStandardsTests
{
    /// <summary>
    /// The fingerprints a gate is calibrated under that have no standard yet, each a gate whose canary reads without one.
    /// Only ever shortened: a standard is measured on the machine the tables were set on, `--canary 10` at different hours.
    /// </summary>
    private static readonly string[] Unmeasured =
    [
        // The binary built on Vortex 0.96.0, which both gates were carried to on 2026-12-06 without a standard.
        "e9964e980e60",
    ];

    private static readonly Regex Calibrated = new Regex(@"\bCalibratedShim\s*=\s*""([0-9a-f]+)""", RegexOptions.CultureInvariant);
    private static readonly Regex Standard = new Regex(@"^\s*\[""([0-9a-f]+)""\]\s*=\s*\(", RegexOptions.Multiline | RegexOptions.CultureInvariant);

    [Fact]
    public void EveryBinaryAGateIsCalibratedUnderHasTheCanarysStandard()
    {
        string bench = Path.Combine(ShapeTests.RepositoryRoot(), "bench", "Vorticity.Benchmarks");
        HashSet<string> calibrated = [];
        foreach (string gate in (string[])["RatioCheck.cs", "ThroughputCheck.cs"])
        {
            Match match = Calibrated.Match(System.IO.File.ReadAllText(Path.Combine(bench, gate)));
            Assert.True(match.Success, $"{gate} names no CalibratedShim.");
            calibrated.Add(match.Groups[1].Value);
        }

        HashSet<string> recorded = [.. Standard.Matches(System.IO.File.ReadAllText(Path.Combine(bench, "Canary.cs"))).Select(m => m.Groups[1].Value)];
        string[] missing = [.. calibrated.Where(fingerprint => !recorded.Contains(fingerprint)).Order(System.StringComparer.Ordinal)];
        Assert.True(
            missing.SequenceEqual(Unmeasured.Order(System.StringComparer.Ordinal)),
            $"Calibrated without a standard: {string.Join(", ", missing)}; named as such: {string.Join(", ", Unmeasured)}. " +
            "Record the standard measured with `--canary 10` in Canary.Standards, or shorten the list once it is.");
    }
}
