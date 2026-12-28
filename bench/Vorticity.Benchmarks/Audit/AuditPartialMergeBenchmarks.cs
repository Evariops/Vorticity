// What merging the partials of an aggregation's parts costs, all of them held: eight partials of a group by of 1,048,576
// groups' counts and sums (some 25 MB in all) and of 64 groups', at one lane and at four.
//
// 4,194,304 rows from memory, an eighth of them a partial.
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using BenchmarkDotNet.Attributes;

using Vorticity.IO;

namespace Vorticity.Benchmarks.Audit;

/// <summary>An aggregation's partials merged.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public partial class AuditPartialMergeBenchmarks
{
    private const int Rows = 1 << 22;
    private const int Parts = 8;

    private readonly List<AggregationPartial> _partials = [];
    private VortexSession _session = null!;
    private VortexFile _file = null!;

    /// <summary>The groups.</summary>
    [Params(64, 1 << 20)]
    public int Groups { get; set; }

    /// <summary>The lanes.</summary>
    [Params(1, 4)]
    public int Lanes { get; set; }

    /// <summary>A row: its key and its value.</summary>
    [VortexRecord]
    public partial record struct Row(long Key, long Value);

    /// <summary>A group: its key, its rows and their total.</summary>
    [VortexRecord]
    public partial record struct Totals(long Key, long Count, long Total);

    /// <summary>Writes the file, opens it from memory and exports the partial of each part of its rows.</summary>
    [GlobalSetup]
    public void Setup()
    {
        string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"vorticity-audit-merge-{Guid.NewGuid():N}.vortex");
        Random random = new Random(1020);
        Row[] rows = new Row[Rows];
        for (int i = 0; i < Rows; i++)
        {
            rows[i] = new Row(random.Next(Groups) * 7_919L, random.NextInt64(1L << 30));
        }

        SetupAsync(path, rows).GetAwaiter().GetResult();
        Console.WriteLine($"// {Merge()} groups");
    }

    /// <summary>Closes the file and its session.</summary>
    [GlobalCleanup]
    public void Cleanup()
    {
        _file.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _session.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    /// <summary>The partials merged; the groups.</summary>
    [Benchmark]
    public long Merge() => MergeAsync().GetAwaiter().GetResult();

    private async Task<long> MergeAsync()
    {
        long groups = 0;
        await foreach (Totals _ in _file.Scan<Row>().GroupBy(r => r.Key).Select(g => (g.Key, g.Count(), g.Sum(r => r.Value))).Merge(_partials).As<Totals>().ToRecordsAsync().ConfigureAwait(false))
        {
            groups++;
        }

        return groups;
    }

    private async Task SetupAsync(string path, Row[] rows)
    {
        await using (VortexFileWriter writer = VortexSession.Default.CreateWriter<Row>(path))
        {
            await writer.WriteAsync<Row>(rows, CancellationToken.None).ConfigureAwait(false);
            await writer.CompleteAsync(CancellationToken.None).ConfigureAwait(false);
        }

        byte[] bytes = await System.IO.File.ReadAllBytesAsync(path).ConfigureAwait(false);
        System.IO.File.Delete(path);
        _session = VortexSession.Create(options => options.MaxDegreeOfParallelism = Lanes);
        _file = await _session.OpenAsync(new MemorySegmentSource(bytes)).ConfigureAwait(false);
        for (int p = 0; p < Parts; p++)
        {
            RowRange part = new RowRange((long)Rows * p / Parts, (long)Rows * (p + 1) / Parts);
            _partials.Add(await _file.Scan<Row>().Rows(part).GroupBy(r => r.Key).Select(g => (g.Key, g.Count(), g.Sum(r => r.Value))).PartialAsync().ConfigureAwait(false));
        }
    }
}
