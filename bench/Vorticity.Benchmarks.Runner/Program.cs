using System;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

using Vorticity.Bench.Scenarios;
using Vorticity.Execution;

namespace Vorticity.Bench.Runner;

/// <summary>
/// One scenario of the published report, in this process, for the report to spawn and time. It
/// prints the rows it rendered and what the process cost, and nothing else: a parent parses it.
/// </summary>
/// <remarks>
/// With <c>--repeat</c> it runs the scenario that many times and prints a line per round before the
/// last one, which is how a profiler gets enough of a scenario out of one process: the first round
/// is the cold one the report times, with its page faults and the pools' first rents, and the
/// rounds after it are what a process that stays up pays.
/// </remarks>
internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        int threads;
        try
        {
            (args, threads) = ScenarioSet.TakeThreads(args);
        }
        catch (ArgumentException error)
        {
            Console.Error.WriteLine(error.Message);
            return 2;
        }

        // Before any session: what the scenarios open and write without one has as many lanes too.
        LaneBudget.Process = new LaneBudget(threads);

        int repeat = 1;
        if (args.Length < 4 || args[0] != "--scenario"
            || !long.TryParse(args[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out long rows)
            || (args.Length != 4 && (args.Length != 6 || args[4] != "--repeat"
                || !int.TryParse(args[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out repeat)
                || repeat < 1)))
        {
            Console.Error.WriteLine(
                "usage: Vorticity.Benchmarks.Runner --scenario <name> <file.vortex> <rows> [--repeat <n>] [--threads <n>|all]");
            return 2;
        }

        Func<string, Task<long>>? scenario;
        bool grouped = false;
        try
        {
            scenario = ScenarioSet.ForReport(args[1], rows);
            if (scenario is null && GroupScenarios.For(args[1]) is { } group)
            {
                scenario = group;
                grouped = true;
            }
        }
        catch (ArgumentException error)
        {
            Console.Error.WriteLine(error.Message);
            return 2;
        }

        if (scenario is null)
        {
            Console.Error.WriteLine($"no scenario named '{args[1]}'");
            return 2;
        }

        // A round maps its file anew, as the reference maps it at each call: the default session
        // would hand round two the mapping round one left, pages already mapped. The bench host
        // sets the same session in `Scenarios.OpenFilesCold`. A group by takes its lanes from the
        // session, as the queries bench gives them. VORTICITY_RUNNER_WARM=1 keeps the session's
        // default instead, 64 files mapped once and taken over by the next open: the file already in
        // memory, the base a comparison against a table loaded beforehand takes (bench/duckdb.sh).
        QueryMemoryBudget? budget = grouped && GroupScenarios.BudgetBytes is long bytes ? new QueryMemoryBudget(bytes) : null;
        bool warm = Environment.GetEnvironmentVariable("VORTICITY_RUNNER_WARM") == "1";
        ScenarioSet.Session = VortexSession.Create(options =>
        {
            options.MappedFileCacheCount = warm ? 64 : 0;
            options.MaxDegreeOfParallelism = threads;
            if (grouped)
            {
                options.MemoryBudget = budget;
            }
        });

        // The rounds are printed once they are all done, so that formatting a line is not an
        // allocation of the round after it.
        long[] delivered = new long[repeat];
        long[] workMicros = new long[repeat];
        long[] allocated = new long[repeat];
        ProcessCounters[] spent = new ProcessCounters[repeat];

        // The collections of each generation a round called, and the time they held every thread: the
        // stops a lane cannot work through.
        int[] collections = new int[repeat * 3];
        long[] pausedMicros = new long[repeat];
        long before = AllocatedSoFar();
        for (int round = 0; round < repeat; round++)
        {
            // The action is timed from inside the process, once it is up: what the report compares
            // is the work, and the process start is a property of the build that the parent times
            // apart. The processor's counters are read outside the timed span, on every thread of the
            // process: what the round cost the machine beside how long it took.
            int gen0 = GC.CollectionCount(0);
            int gen1 = GC.CollectionCount(1);
            int gen2 = GC.CollectionCount(2);
            TimeSpan paused = GC.GetTotalPauseDuration();
            ProcessCounters counted = ProcessCost.ReadCounters();
            long started = Stopwatch.GetTimestamp();
            delivered[round] = await scenario(args[2]).ConfigureAwait(false);
            workMicros[round] = (long)(Stopwatch.GetElapsedTime(started).TotalMilliseconds * 1000);
            spent[round] = ProcessCost.ReadCounters().Since(counted);
            pausedMicros[round] = (long)(GC.GetTotalPauseDuration() - paused).TotalMicroseconds;
            collections[(3 * round) + 0] = GC.CollectionCount(0) - gen0;
            collections[(3 * round) + 1] = GC.CollectionCount(1) - gen1;
            collections[(3 * round) + 2] = GC.CollectionCount(2) - gen2;
            long after = AllocatedSoFar();
            allocated[round] = after - before;
            before = after;
        }

        if (repeat > 1)
        {
            for (int round = 0; round < repeat; round++)
            {
                Console.WriteLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"round={round} rows={delivered[round]} work_us={workMicros[round]} allocated_bytes={allocated[round]} cpu_us={spent[round].CpuNanoseconds / 1000} instructions={spent[round].Instructions} cycles={spent[round].Cycles} gc={collections[3 * round]}/{collections[(3 * round) + 1]}/{collections[(3 * round) + 2]} gc_paused_us={pausedMicros[round]}"));
            }
        }

        if (grouped && GroupScenarios.Describe() is { } engine)
        {
            Console.WriteLine(engine);
        }

        if (budget is not null)
        {
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"budget_bytes={budget.CeilingBytes} budget_peak_bytes={budget.PeakBytes}"));
        }

        // What the scenarios bench/duckdb.sh compares read of their results, a round: DuckDB's outer query
        // answers the same sum.
        if (grouped && GroupScenarios.Checksum != 0)
        {
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"checksum={GroupScenarios.Checksum / repeat:R}"));
        }

        // What the scenario read of its batches over every round (Consume): the same on any
        // instruction set and at any lane count, and the evidence that the values were read.
        if (Consume.Read != 0)
        {
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"read_sum={Consume.Read}"));
        }

        (long cpuMs, long rssBytes) = ProcessCost.Read();
        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"rows={delivered[^1]} work_us={workMicros[^1]} cpu_ms={cpuMs} rss_bytes={rssBytes} threads={threads}"));
        return 0;
    }

    /// <summary>The bytes this process has allocated so far, on every thread.</summary>
    /// <remarks>
    /// Called once before the first round and once after each, and kept out of line so that it
    /// stays a symbol of its own: a debugger stopping on it knows where a round starts and ends.
    /// </remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long AllocatedSoFar() => GC.GetTotalAllocatedBytes(precise: true);
}
