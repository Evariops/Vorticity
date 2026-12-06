using System;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace Vorticity.Benchmarks;

/// <summary>
/// The ratio gate's filtered scan of a 1 % band, asked by many clients at once for a while: the scans a second they make
/// together, and what each scan allocates. A scan of a band suspends on its reads, each step of it taking a frame of its
/// async methods, so this is where a frame kept for the process, taken under one lock per method, would meet itself on
/// every core, and where a frame of the runtime's pool would miss its thread.
/// </summary>
internal static class ConcurrentScans
{
    /// <summary>Runs <paramref name="clients"/> clients for <paramref name="seconds"/>, after a warm-up of the same length, and prints the rate and the bytes a scan.</summary>
    internal static async Task<int> RunAsync(int clients, double seconds)
    {
        string path = Corpus.Dataset("VORTICITY_BENCH_DATA", "containers/zoned_many_zones_nulls");
        await RoundAsync(path, clients, TimeSpan.FromSeconds(seconds)).ConfigureAwait(false);
        long before = GC.GetTotalAllocatedBytes(precise: true);
        Stopwatch clock = Stopwatch.StartNew();
        long scans = await RoundAsync(path, clients, TimeSpan.FromSeconds(seconds)).ConfigureAwait(false);
        double elapsed = clock.Elapsed.TotalSeconds;
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
        Console.Out.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"CLIENTS\t{clients}\t{scans / elapsed:F1}\t{(double)allocated / Math.Max(scans, 1):F0}"));
        Console.Out.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"{clients} clients: {scans} scans in {elapsed:F1} s, {scans / elapsed:F1} a second, {(double)allocated / Math.Max(scans, 1):F0} bytes allocated a scan"));
        return 0;
    }

    private static async Task<long> RoundAsync(string path, int clients, TimeSpan length)
    {
        long scans = 0;
        long end = Stopwatch.GetTimestamp() + (long)(length.TotalSeconds * Stopwatch.Frequency);
        Task[] running = new Task[clients];
        for (int i = 0; i < clients; i++)
        {
            running[i] = Task.Run(async () =>
            {
                while (Stopwatch.GetTimestamp() < end)
                {
                    await Scenarios.FilteredScan(path, Scenarios.BandLow, 656).ConfigureAwait(false);
                    Interlocked.Increment(ref scans);
                }
            });
        }

        await Task.WhenAll(running).ConfigureAwait(false);
        return scans;
    }
}
