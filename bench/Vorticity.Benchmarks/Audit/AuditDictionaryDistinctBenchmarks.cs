// What an exact distinct count of a text kept in a dictionary costs a row when each row has its own group: 4,194,304 rows
// of a group and a name of about 20 bytes, the names in the writer's dictionary, the distinct names of each group counted
// at one lane. 64 groups of 50 names, each pair met many times a batch; or 4,096 groups of 1,000 names, each pair seldom
// met twice a batch.
using System;
using System.Threading;
using System.Threading.Tasks;

using BenchmarkDotNet.Attributes;

using Vorticity.IO;

namespace Vorticity.Benchmarks.Audit;

/// <summary>Distinct names of a dictionary counted per group.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public partial class AuditDictionaryDistinctBenchmarks
{
    private const int Rows = 1 << 22;

    private VortexFile _file = null!;

    /// <summary>The groups, and the names among which each row draws: 64 and 50, or 4,096 and 1,000.</summary>
    [Params(64, 4_096)]
    public int Groups { get; set; } = 64;

    /// <summary>A row.</summary>
    [VortexRecord]
    public partial record struct Visit(int Group, string Name);

    /// <summary>A group and its distinct names.</summary>
    [VortexRecord]
    public partial record struct Names(int Group, long Distinct);

    /// <summary>Writes the file and opens it from memory.</summary>
    [GlobalSetup]
    public void Setup()
    {
        int names = Groups == 64 ? 50 : 1_000;
        string[] pool = new string[names];
        for (int n = 0; n < names; n++)
        {
            pool[n] = $"browser-{n:D5}/agent-{n % 7}";
        }

        Random random = new Random(31);
        Visit[] rows = new Visit[Rows];
        for (int i = 0; i < Rows; i++)
        {
            rows[i] = new Visit(random.Next(Groups), pool[random.Next(names)]);
        }

        string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"vorticity-audit-dictdistinct-{Guid.NewGuid():N}.vortex");
        WriteAsync(path, rows).GetAwaiter().GetResult();
        byte[] bytes = System.IO.File.ReadAllBytes(path);
        System.IO.File.Delete(path);
        _file = VortexFile.OpenAsync(new MemorySegmentSource(bytes), VortexOpenOptions.Default).AsTask().GetAwaiter().GetResult();
        Console.WriteLine($"// {Count()} distinct names over the groups");
    }

    /// <summary>Closes the file.</summary>
    [GlobalCleanup]
    public void Cleanup() => _file.DisposeAsync().AsTask().GetAwaiter().GetResult();

    /// <summary>Every group's distinct names, summed.</summary>
    [Benchmark]
    public long Count() => CountAsync().GetAwaiter().GetResult();

    private async Task<long> CountAsync()
    {
        Scan<Visit> scan = _file.Scan<Visit>().With(new ScanOptions { DegreeOfParallelism = 1 });
        long sum = 0;
        await foreach (Columns<Names> batch in scan.GroupBy(r => r.Group).Select(g => (g.Key, g.CountDistinct(r => r.Name))).As<Names>())
        {
            foreach (long distinct in batch.Column<long>(1).Values)
            {
                sum += distinct;
            }
        }

        return sum;
    }

    private static async Task WriteAsync(string path, Visit[] rows)
    {
        await using VortexFileWriter writer = VortexSession.Default.CreateWriter<Visit>(path);
        await writer.WriteAsync<Visit>(rows, CancellationToken.None).ConfigureAwait(false);
        await writer.CompleteAsync(CancellationToken.None).ConfigureAwait(false);
    }
}
