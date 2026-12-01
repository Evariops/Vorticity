// What a question to a set of datasets pays to ask each member: every member's answer awaited side by side, a count of the
// rows a filter selects. 8 datasets of 4 objects of 1,024 rows each, in memory.
using System;
using System.Threading;
using System.Threading.Tasks;

using BenchmarkDotNet.Attributes;

using Vorticity.Dataset;
using Vorticity.ObjectStorage;

namespace Vorticity.Benchmarks.Audit;

/// <summary>A count asked of a set of datasets.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public partial class AuditDatasetSetBenchmarks
{
    private MemoryObjectStore[] _stores = [];
    private VortexDataset[] _datasets = [];
    private VortexDatasetSet _set = null!;

    /// <summary>A key and a value.</summary>
    [VortexRecord]
    public partial record struct Entry(long Key, double Value);

    /// <summary>Writes the datasets.</summary>
    [GlobalSetup]
    public void Setup()
    {
        _stores = new MemoryObjectStore[8];
        _datasets = new VortexDataset[8];
        for (int d = 0; d < _datasets.Length; d++)
        {
            _stores[d] = new MemoryObjectStore();
            _datasets[d] = BuildAsync(_stores[d], d).GetAwaiter().GetResult();
        }

        _set = new VortexDatasetSet(_datasets);
        Console.WriteLine($"// {Count()} rows counted");
    }

    private static async Task<VortexDataset> BuildAsync(MemoryObjectStore store, int seed)
    {
        DatasetOptions options = new DatasetOptions { Layout = new DatasetLayout { SortKey = [LayoutValue.Column(nameof(Entry.Key))] } };
        VortexDataset dataset = await VortexDataset.CreateAsync(store, Entry.Schema, options).ConfigureAwait(false);
        Random random = new Random(seed);
        Entry[] rows = new Entry[1_024];
        for (int part = 0; part < 4; part++)
        {
            for (int i = 0; i < rows.Length; i++)
            {
                rows[i] = new Entry(((long)part * rows.Length) + i, random.NextDouble());
            }

            await using ObjectDraft draft = dataset.StartObject();
            await draft.Writer.WriteAsync<Entry>(rows).ConfigureAwait(false);
            await dataset.AppendAsync(draft).ConfigureAwait(false);
        }

        return dataset;
    }

    /// <summary>Disposes the datasets and their stores.</summary>
    [GlobalCleanup]
    public void Cleanup()
    {
        foreach (VortexDataset dataset in _datasets)
        {
            dataset.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }

        foreach (MemoryObjectStore store in _stores)
        {
            store.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    /// <summary>The rows whose value is below one half, counted over every member.</summary>
    [Benchmark]
    public long Count() => _set.Scan<Entry>().Where(e => e.Value < 0.5).CountAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
}
