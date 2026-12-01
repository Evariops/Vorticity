// What a lane pays to plan the part it reads of each column's chunks granule by granule: the ranges of the part's buffers
// registered with the split's segments in place of the whole segment, and the plan its batches decode by.
//
// 300,000 calls of 300 tenants keyed by tenant then instant, eight columns, the message compressed by FSST: three appends
// merged into one object that keeps its geometry. One split of one granule, planned in the chunk of every column that holds it.
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using BenchmarkDotNet.Attributes;

using Vorticity.Arrays;
using Vorticity.Dataset;
using Vorticity.Indexes;
using Vorticity.IO;
using Vorticity.Layouts;
using Vorticity.Serialization.Schemas;
using Vorticity.Types;

namespace Vorticity.Benchmarks.Audit;

/// <summary>A granule's part planned in every column of an object.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public partial class AuditGranulePlansBenchmarks
{
    private const int Rows = 300_000;
    private const int Tenants = 300;

    private static readonly DateTimeOffset Noon = new DateTimeOffset(2026, 10, 27, 12, 0, 0, TimeSpan.Zero);

    private readonly GranuleScratch _scratch = new GranuleScratch();
    private readonly SegmentRequestSet _segments = new SegmentRequestSet(64);
    private MemoryObjectStore _store = null!;
    private VortexDataset _dataset = null!;
    private ObjectLease _lease = null!;
    private GranuleGeometry _geometry = null!;
    private RowRange _scanned;
    private (SegmentSpec Spec, DType DType, int Rows, RowRange Part)[] _parts = [];

    /// <summary>A call.</summary>
    [VortexRecord]
    public partial record struct Event(string Tenant, DateTimeOffset At, string Message, long Size, short Status, double Latency, string Host, int Code);

    /// <summary>Writes and merges the object, reads its geometry, and finds the chunk of each column that holds a granule.</summary>
    [GlobalSetup]
    public void Setup() => SetupAsync().GetAwaiter().GetResult();

    private async Task SetupAsync()
    {
        _store = new MemoryObjectStore();
        Random random = new Random(0x6E0);
        Event[] rows = [.. Enumerable.Range(0, Rows).Select(i => new Event(
            $"tenant-{random.Next(Tenants):D3}",
            Noon.AddMilliseconds(i * 7),
            $"GET /api/v2/items/{random.Next(100_000)}?page={random.Next(50)} HTTP/1.1 200",
            random.NextInt64(1L << 40),
            (short)(200 + random.Next(4) * 100),
            random.NextDouble() * 100,
            $"host-{random.Next(40):D2}",
            random.Next(1_000)))];
        _dataset = await VortexDataset.CreateAsync(_store, Event.Schema, new DatasetOptions
        {
            Layout = new DatasetLayout
            {
                SortKey = [LayoutValue.Column(nameof(Event.Tenant)), LayoutValue.Column(nameof(Event.At))],
                IndexedPrefix = 1,
                Organization = LayoutOrganization.Leveled,
            },
            ContentsObjectBytes = 1,
            Write = new VortexWriteOptions { Hints = ImmutableDictionary<string, EncodingHint>.Empty.Add(nameof(Event.Message), EncodingHint.Fsst) },
        }, CancellationToken.None);
        for (int from = 0; from < rows.Length; from += 100_000)
        {
            await using ObjectDraft draft = _dataset.StartObject();
            await draft.Writer.WriteAsync<Event>(rows[from..(from + 100_000)], CancellationToken.None);
            await _dataset.AppendAsync(draft, CancellationToken.None);
        }

        while (await _dataset.CompactAsync(new CompactionOptions { LevelZeroCeiling = 1, TargetBytesAtLevelOne = 1L << 30 }, CancellationToken.None) is not null)
        {
        }

        PositionedObject held = await _dataset.ScanBuilder().ObjectsAsync(CancellationToken.None).SingleAsync(CancellationToken.None);
        int[] fields = [.. Enumerable.Range(0, held.Entry.Contents!.Marks.Count)];
        ColumnMarks?[] marks = await _dataset.ReadMarksAsync(held.Entry, fields, CancellationToken.None);
        _lease = await _dataset.RentAsync(held.Entry, CancellationToken.None);
        LayoutTree tree = _lease.File.LayoutTree;
        _geometry = GranuleGeometry.Of(tree, marks, requestBytes: 4096) ?? throw new InvalidOperationException("no geometry");

        // A granule in the middle of the object.
        int granuleRows = marks[0]!.GranuleRows;
        long start = (tree.Root.RowCount / 2) / granuleRows * granuleRows;
        _scanned = new RowRange(start, Math.Min(tree.Root.RowCount, start + granuleRows));
        List<(SegmentSpec, DType, int, RowRange)> parts = [];
        foreach (int field in fields)
        {
            List<LayoutNode> leaves = [];
            Leaves(tree.Root.GetChild(field), leaves);
            long first = 0;
            foreach (LayoutNode leaf in leaves)
            {
                RowRange chunk = new RowRange(first, first + leaf.RowCount);
                RowRange part = chunk.Intersect(_scanned);
                if (!part.IsEmpty)
                {
                    SegmentSpec spec = _lease.File.SegmentSpecs[(int)leaf.Segments[0]];
                    parts.Add((spec, leaf.DType, checked((int)leaf.RowCount), new RowRange(part.Start - first, part.End - first)));
                }

                first += leaf.RowCount;
            }
        }

        _parts = [.. parts];
        Console.WriteLine($"// {_parts.Length} parts, {Register()} planned, granules of {granuleRows} rows");
    }

    /// <summary>Lets the object go and disposes the dataset and its store.</summary>
    [GlobalCleanup]
    public void Cleanup()
    {
        _lease.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _dataset.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _store.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    /// <summary>The granule's part planned in each column, the plans made over the lane's kept scratch.</summary>
    [Benchmark]
    public int Register()
    {
        GranulePlans plans = new GranulePlans(_geometry, _lease.File, scanned: _scanned, scratch: _scratch);
        int planned = 0;
        foreach ((SegmentSpec spec, DType dtype, int rows, RowRange part) in _parts)
        {
            planned += plans.TryRegister(in spec, dtype, rows, part, _segments) ? 1 : 0;
        }

        _segments.Release();
        return planned;
    }

    /// <summary>The flat chunks of a column's layout, in the order its writer wrote them.</summary>
    private static void Leaves(LayoutNode node, List<LayoutNode> into)
    {
        switch (node.Encoding)
        {
            case LayoutEncodingId.Flat:
                into.Add(node);
                break;
            case LayoutEncodingId.Chunked:
                for (int c = 0; c < node.ChildCount; c++)
                {
                    Leaves(node.GetChild(c), into);
                }

                break;
            case LayoutEncodingId.Dict:
                Leaves(node.GetChild(1), into);
                break;
            default:
                Leaves(node.GetChild(0), into);
                break;
        }
    }
}
