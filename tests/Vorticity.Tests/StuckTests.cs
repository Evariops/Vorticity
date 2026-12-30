// A test that waits for what never comes holds its run until the job is cancelled, whose log names no test and whose report
// is never written: the ones that run for more than two minutes are named as they do, and one that runs for ten ends the
// process, which leaves its dump where the runner asks for one (.github/workflows/build.yml).
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Threading;
using Xunit.v3;

[assembly: Vorticity.Tests.StuckTests]

namespace Vorticity.Tests;

/// <summary>
/// Names, every minute, the tests that have run for more than two, started rather than queued for a thread, and ends the
/// process once one has run for ten: the longest takes under three on the slowest runner.
/// </summary>
[AttributeUsage(AttributeTargets.Assembly)]
internal sealed class StuckTestsAttribute : BeforeAfterTestAttribute
{
    private static readonly TimeSpan s_long =
        int.TryParse(Environment.GetEnvironmentVariable("VORTICITY_TESTS_LONG_SECONDS"), CultureInfo.InvariantCulture, out int seconds) ? TimeSpan.FromSeconds(seconds) : TimeSpan.FromMinutes(2);
    private static readonly TimeSpan s_stuck = TimeSpan.FromMinutes(10);
    private static readonly ConcurrentDictionary<string, (string Name, long Began)> s_running = new ConcurrentDictionary<string, (string, long)>(StringComparer.Ordinal);
    private static readonly Timer s_teller = new Timer(static _ => Tell(), null, s_long / 2, s_long / 2);

    public override void Before(MethodInfo methodUnderTest, IXunitTest test)
    {
        GC.KeepAlive(s_teller);
        s_running[test.UniqueID] = (test.TestDisplayName, Stopwatch.GetTimestamp());
    }

    public override void After(MethodInfo methodUnderTest, IXunitTest test) => s_running.TryRemove(test.UniqueID, out _);

    private static void Tell()
    {
        foreach ((string name, long began) in s_running.Values)
        {
            TimeSpan ran = Stopwatch.GetElapsedTime(began);
            if (ran > s_long)
            {
                Console.Out.WriteLine(string.Create(CultureInfo.InvariantCulture, $"STILL RUNNING after {ran.TotalSeconds:F0} s: {name}"));
            }

            if (ran > s_stuck && !Debugger.IsAttached)
            {
                Console.Out.Flush();
                Environment.FailFast($"The test {name} ran for {ran.TotalMinutes:F0} minutes.");
            }
        }
    }
}
