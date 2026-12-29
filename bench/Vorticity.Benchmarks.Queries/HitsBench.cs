using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Vorticity.Benchmarks.Queries;

/// <summary>
/// <c>--micro hits</c>: nineteen questions of an analytic host over one file of hits, each in the situations a host puts
/// it in: alone on one lane, on four and on sixteen, then sixteen of it at once, four lanes each, in a session of sixteen.
/// </summary>
/// <remarks>
/// <para>
/// <c>--rows N</c> (20 million) sizes the file, written once and kept. <c>--situations LIST</c> replaces the four, each
/// <c>degree:together:session</c>: <c>4:50:4</c> is fifty questions at once, of degree four, in a session of four.
/// <c>--rounds N</c> times each. <c>--budget SIZE</c>, such as <c>256m</c>, holds the questions of a situation to one budget.
/// Words after it keep the questions whose name holds one of them.
/// </para>
/// <para>
/// A line a question and situation: the best time of a question; the 95th percentile of all of them, which only means
/// something of several at once; the cores used, the process's processor time over the time that went by; the most lanes held
/// beside the callers; the most memory their budget reserved. A question that answers differently in two situations ends the
/// bench. The times are read only on a machine that does nothing else: its load is printed first and last.
/// </para>
/// </remarks>
internal static class HitsBench
{
    private static readonly (int Degree, int Together, int Session)[] Usual = [(1, 1, 1), (4, 1, 4), (16, 1, 16), (4, 16, 16)];

    /// <summary>The situations <paramref name="text"/> names, or the usual ones.</summary>
    internal static (int Degree, int Together, int Session)[] Situations(string? text) => text is null
        ? Usual
        : [.. text.Split(',').Select(one => one.Split(':').Select(n => int.Parse(n, CultureInfo.InvariantCulture)).ToArray()).Select(n => (n[0], n[1], n[2]))];

    internal static async Task<int> RunAsync(int rows, int rounds, (int Degree, int Together, int Session)[] situations, long budget, string[] only)
    {
        string path = await Fixtures.HitsAsync(rows).ConfigureAwait(false);
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"hits: {rows} rows, {rounds} rounds, {Environment.ProcessorCount} cores, load {Load()}"));
        Console.WriteLine("question\tdegree\ttogether\tsession\tbest_ms\tp95_ms\tcores\tlanes\tpeak_MiB");
        foreach ((string name, Func<VortexFile, ScanOptions, Task<long>> ask) in Questions(rows))
        {
            if (only.Length > 0 && !only.Any(word => name.Contains(word, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            long? answer = null;
            foreach ((int degree, int together, int lanes) in situations)
            {
                QueryMemoryBudget held = new QueryMemoryBudget(budget > 0 ? budget : long.MaxValue);
                await using VortexSession session = VortexSession.Create(options =>
                {
                    options.MaxDegreeOfParallelism = lanes;
                    options.MemoryBudget = held;
                });
                await using VortexFile file = await session.OpenAsync(path).ConfigureAwait(false);
                ScanOptions scan = new ScanOptions { DegreeOfParallelism = degree };

                // Once unmeasured: its methods compiled, its file mapped, the pools full.
                long said = await ask(file, scan).ConfigureAwait(false);
                if (said != (answer ??= said))
                {
                    Console.Error.WriteLine($"hits: '{name}' answers {said} at {degree}:{together}:{lanes}, and {answer} before");
                    return 1;
                }

                session.Lanes.ResetPeak();
                TimeSpan processor = Environment.CpuUsage.TotalTime;
                Stopwatch clock = Stopwatch.StartNew();
                double[][] times = await Task.WhenAll(Enumerable.Range(0, together).Select(_ => Task.Run(() => AskAsync(ask, file, scan, rounds, said)))).ConfigureAwait(false);
                double elapsed = clock.Elapsed.TotalMilliseconds;
                double cores = (Environment.CpuUsage.TotalTime - processor).TotalMilliseconds / elapsed;
                double[] all = [.. times.SelectMany(one => one).Order()];
                Console.WriteLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"{name}\t{degree}\t{together}\t{lanes}\t{all[0]:F1}\t{all[Math.Max(0, (int)Math.Ceiling(all.Length * 0.95) - 1)]:F1}\t{cores:F1}\t{session.Lanes.PeakHeld}\t{held.PeakBytes >> 20}"));
            }
        }

        Console.WriteLine($"hits: load {Load()} at the end");
        return 0;
    }

    /// <summary>The question asked <paramref name="rounds"/> times in turn: what each took, in milliseconds.</summary>
    private static async Task<double[]> AskAsync(Func<VortexFile, ScanOptions, Task<long>> ask, VortexFile file, ScanOptions scan, int rounds, long answer)
    {
        double[] times = new double[rounds];
        for (int round = 0; round < rounds; round++)
        {
            long started = Stopwatch.GetTimestamp();
            long said = await ask(file, scan).ConfigureAwait(false);
            times[round] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            if (said != answer)
            {
                throw new InvalidOperationException($"A question answered {said}, and {answer} alone.");
            }
        }

        return times;
    }

    private static string Load() => OperatingSystem.IsLinux() ? System.IO.File.ReadAllText("/proc/loadavg").Split(' ')[0] : "unknown";

    /// <summary>The questions, each with a number that says its answer.</summary>
    private static IEnumerable<(string Name, Func<VortexFile, ScanOptions, Task<long>> Ask)> Questions(int rows)
    {
        long often = Math.Max(2, rows / 100_000);
        yield return ("top 10 of visitors", (file, o) => SumAsync(
            Hits(file, o).GroupBy(h => h.Visitor).OrderByDescending(g => g.Count()).Take(10).Select(g => (g.Key, g.Count())).As<NameCount>().ToRecordsAsync(), static r => r.Count));
        yield return ("top 10 of urls", (file, o) => SumAsync(
            Hits(file, o).GroupBy(h => h.Url).OrderByDescending(g => g.Count()).Take(10).Select(g => (g.Key, g.Count())).As<NameCount>().ToRecordsAsync(), static r => r.Count));
        yield return ("top 10 of phrases said", (file, o) => SumAsync(
            Hits(file, o).Where(h => h.Phrase != "").GroupBy(h => h.Phrase).OrderByDescending(g => g.Count()).Take(10).Select(g => (g.Key, g.Count())).As<NameCount>().ToRecordsAsync(), static r => r.Count));
        yield return ("top 10 of items", (file, o) => SumAsync(
            Hits(file, o).GroupBy(h => h.Item).OrderByDescending(g => g.Count()).Take(10).Select(g => (g.Key, g.Count())).As<KeyCount>().ToRecordsAsync(), static r => r.Count));
        yield return ("top 10 of (url, tenant)", (file, o) => SumAsync(
            Hits(file, o).GroupBy(h => (h.Url, h.Tenant)).OrderByDescending(g => g.Count()).Take(10).Select(g => (g.Key.Url, g.Key.Tenant, g.Count())).As<UrlSmallCount>().ToRecordsAsync(), static r => r.Count));
        yield return ("urls seen often", (file, o) => SumAsync(
            Hits(file, o).GroupBy(h => h.Url).Where(g => g.Count() > often).Select(g => (g.Key, g.Count())).As<NameCount>().ToRecordsAsync(), static r => r.Count));
        yield return ("distinct urls", (file, o) => Hits(file, o).CountDistinctAsync(h => h.Url).AsTask());
        yield return ("distinct visitors", (file, o) => Hits(file, o).CountDistinctAsync(h => h.Visitor).AsTask());
        yield return ("distinct items", (file, o) => Hits(file, o).CountDistinctAsync(h => h.Item).AsTask());
        yield return ("distinct items by tenant", (file, o) => SumAsync(
            Hits(file, o).GroupBy(h => h.Tenant).Select(g => (g.Key, g.CountDistinct(h => h.Item))).As<KeyCount>().ToRecordsAsync(), static r => r.Count));
        yield return ("distinct urls by tenant", (file, o) => SumAsync(
            Hits(file, o).GroupBy(h => h.Tenant).Select(g => (g.Key, g.CountDistinct(h => h.Url))).As<KeyCount>().ToRecordsAsync(), static r => r.Count));
        yield return ("99th percentile by tenant", (file, o) => SumAsync(
            Hits(file, o).GroupBy(h => h.Tenant).Select(g => (g.Key, g.Quantile(h => h.Elapsed, 0.99))).As<TenantQuantile>().ToRecordsAsync(), static r => (long)(r.Value ?? 0)));
        yield return ("few groups", (file, o) => SumAsync(
            Hits(file, o).GroupBy(h => h.Status).Select(g => (g.Key, g.Count(), g.Sum(h => h.Bytes))).As<KeyTotal>().ToRecordsAsync(), static r => r.Total));
        yield return ("first 10 items", (file, o) => SumAsync(
            Hits(file, o).GroupBy(h => h.Item).OrderBy(g => g.Key).Take(10).Select(g => (g.Key, g.Count())).As<KeyCount>().ToRecordsAsync(), static r => r.Key + r.Count));
        yield return ("urls that hold a text", (file, o) => Hits(file, o).Where(h => h.Url.Contains("search/12")).CountAsync().AsTask());
        yield return ("phrases that hold a word", (file, o) => Hits(file, o).Where(h => h.Phrase.Contains("near")).CountAsync().AsTask());
        yield return ("three conditions", (file, o) => Hits(file, o).Where(h => h.Tenant == 3 && h.Elapsed > 500 && h.Url.Contains("search")).CountAsync().AsTask());
        yield return ("sum of the rows kept", (file, o) => Hits(file, o).Where(h => h.Elapsed > 500).SumAsync(h => h.Bytes).AsTask());
        yield return ("sum of a column", (file, o) => Hits(file, o).SumAsync(h => h.Bytes).AsTask());
    }

    private static Scan<Hit> Hits(VortexFile file, ScanOptions options) => file.Scan<Hit>().With(options);

    private static async Task<long> SumAsync<T>(IAsyncEnumerable<T> rows, Func<T, long> value)
    {
        long sum = 0;
        await foreach (T row in rows.ConfigureAwait(false))
        {
            sum += value(row);
        }

        return sum;
    }
}
