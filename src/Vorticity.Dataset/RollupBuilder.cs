using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO.Hashing;
using Vorticity.Expressions;
using Vorticity.Indexes;
using Vorticity.Keys;
using Vorticity.Scanning;
using Vorticity.Writing;

namespace Vorticity.Dataset;

/// <summary>
/// Sums the counts of a run into a rollup (<see cref="RollupEntry"/>) and its object, with no row read: at rank 1, the
/// counts of consecutive objects of a level; past it, the totals and the buckets of consecutive rollups of the rank below.
/// A column's totals add every child's; its buckets add each partition value's apart, when the dataset declares one and
/// the run holds two to <see cref="MaxBuckets"/> of them. A column is kept when every child counts it.
/// </summary>
internal sealed class RollupBuilder
{
    /// <summary>The most partition values a rollup keeps apart: past them, its buckets would weigh more than its children's totals.</summary>
    internal const int MaxBuckets = 256;

    private readonly int _level;
    private readonly int _rank;
    private readonly DatasetKey _key;
    private readonly ValueCut? _values;
    private readonly int _maxBuckets;
    private readonly XxHash128 _fingerprint = new XxHash128();
    private readonly List<ObjectSummaries> _summaries = [];
    private readonly SortedDictionary<int, ColumnSums> _columns = [];
    private readonly List<BucketSums> _buckets = [];
    private ReadOnlyMemory<byte> _first;
    private ReadOnlyMemory<byte> _last;
    private int _children;
    private long _objects;
    private long _rows;

    // A child of no partition value its summaries prove, or a rollup that keeps no buckets: the rollup keeps none.
    private bool _unbucketed;

    /// <param name="level">The level whose objects the rollup covers.</param>
    /// <param name="rank">Its rank: 1 over objects.</param>
    /// <param name="key">The dataset's sort key.</param>
    /// <param name="values">The dataset's partition value, or null for none, which keeps no buckets.</param>
    /// <param name="maxBuckets">The most partition values kept apart; 1 for a run of one, whose totals are its value's.</param>
    internal RollupBuilder(int level, int rank, DatasetKey key, ValueCut? values, int maxBuckets = MaxBuckets)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(rank, 1);
        _level = level;
        _rank = rank;
        _key = key;
        _values = values;
        _maxBuckets = maxBuckets;
    }

    /// <summary>
    /// Adds the object <paramref name="held"/>, the next of the run, with <paramref name="counts"/> the counts of each column
    /// it keeps and their sketches.
    /// </summary>
    internal void AddObject(
        in PositionedObject held, IReadOnlyList<(int Field, ColumnCounts Counts, ColumnSketches? Sketches)> counts,
        IReadOnlyList<(int Field, PathCounts Paths)>? paths = null)
    {
        if (_rank != 1)
        {
            throw new InvalidOperationException($"A rollup of rank {_rank} sums rollups, not objects.");
        }

        AddPaths(paths);

        ObjectSummaries summaries = held.Summaries(_key);
        Child(held.TreeKey, held.TreeKey, held.Entry.ToBytes(), summaries, held.Entry.Rows, 1);
        BucketSums? bucket = _values is { } values && values.Single(summaries) is { } image ? BucketOf(image, summaries, held.Entry.Rows) : Unbucketed();
        foreach ((int field, ColumnCounts columnCounts, ColumnSketches? sketches) in counts)
        {
            ColumnSums sums = SumsOf(field);
            sums.Totals.Add(columnCounts, sketches);
            sums.Children++;
            if (Apart && bucket is not null)
            {
                bucket.MergeOf(field).Add(columnCounts, sketches);
            }
        }
    }

    /// <summary>
    /// Adds the rollup <paramref name="child"/>, of the rank below, the next of the run, with <paramref name="counts"/> the
    /// totals of each column it keeps and, when it keeps buckets, its counts by bucket, each with their sketches.
    /// </summary>
    internal void AddRollup(
        RollupEntry child,
        IReadOnlyList<(int Field, ColumnCounts Counts, ColumnSketches? Sketches, ColumnCounts? BucketCounts, ColumnSketches? BucketSketches)> counts,
        IReadOnlyList<(int Field, PathCounts Paths)>? paths = null)
    {
        if (child.Rank != _rank - 1 || child.Level != _level)
        {
            throw new InvalidOperationException($"A rollup of rank {_rank} sums rollups of rank {_rank - 1} of level {_level}, not of rank {child.Rank} of level {child.Level}.");
        }

        AddPaths(paths);

        Span<byte> fingerprint = stackalloc byte[16];
        BinaryPrimitives.WriteUInt128BigEndian(fingerprint, child.Fingerprint);
        Child(child.FirstKey, child.LastKey, fingerprint, child.Summaries, child.Rows, child.Objects);

        // Its buckets, by their place in it; none when it keeps none.
        BucketSums?[] buckets = new BucketSums?[child.Buckets.Count];
        if (_values is null || child.Buckets.Count == 0)
        {
            Unbucketed();
        }
        else
        {
            for (int b = 0; b < buckets.Length; b++)
            {
                RollupBucket bucket = child.Buckets[b];
                buckets[b] = BucketOf(bucket.Image, bucket.Low, bucket.High, bucket.Rows);
            }
        }

        foreach ((int field, ColumnCounts totals, ColumnSketches? sketches, ColumnCounts? bucketCounts, ColumnSketches? bucketSketches) in counts)
        {
            ColumnSums sums = SumsOf(field);
            sums.Totals.Add(totals, sketches);
            sums.Children++;
            if (!Apart)
            {
                continue;
            }

            if (buckets.Length == 1 && buckets[0] is { } single)
            {
                single.MergeOf(field).Add(totals, sketches);
            }
            else if (buckets.Length > 1 && bucketCounts is { Buckets: > 0 } kept && kept.Buckets == buckets.Length)
            {
                for (int b = 0; b < buckets.Length; b++)
                {
                    if (CountsBuckets.Apart(kept, bucketSketches, b) is ({ } apart, var apartSketches))
                    {
                        buckets[b]!.MergeOf(field).Add(apart, apartSketches);
                    }
                }
            }
            else if (buckets.Length > 1)
            {
                Unbucketed();
            }
        }
    }

    /// <summary>Each list's paths a child keeps, merged into the rollup's by the list's first column, counted to tell those every child keeps.</summary>
    private void AddPaths(IReadOnlyList<(int Field, PathCounts Paths)>? paths)
    {
        foreach ((int field, PathCounts counts) in paths ?? [])
        {
            if (!_paths.TryGetValue(field, out (PathMerge Merge, int Children) held))
            {
                held = (new PathMerge(_mostNodes), 0);
            }

            held.Merge.Add(counts);
            _paths[field] = (held.Merge, held.Children + 1);
        }
    }

    // The paths of each list, by its first column, merged over the children that keep them, and how many keep them.
    private readonly SortedDictionary<int, (PathMerge Merge, int Children)> _paths = [];

    /// <summary>The most nodes an emitter's summed tree keeps, past which it keeps none and a question descends to the children.</summary>
    private readonly int _mostNodes = 1 << 14;

    /// <summary>The rollup's paths of each list every child keeps, each a region written after the counts.</summary>
    private List<RollupPaths> PathsOf(ArrayBufferWriter<byte> written)
    {
        List<RollupPaths> kept = [];
        foreach ((int field, (PathMerge merge, int children)) in _paths)
        {
            if (children != _children)
            {
                merge.Release();
                continue;
            }

            if (merge.Finish() is { } bytes)
            {
                kept.Add(new RollupPaths(field, Region(written, bytes)));
            }
        }

        _paths.Clear();
        return kept;
    }

    /// <summary>
    /// The rollup's object, its regions one after the other, and its entry, the object stored under <paramref name="key"/>
    /// with <paramref name="uid"/>; null when no child was added.
    /// </summary>
    internal (byte[] Bytes, RollupEntry Entry)? Finish(string key, UInt128 uid)
    {
        if (_children == 0)
        {
            return null;
        }

        // The partition values kept apart: one names the rollup's value, which its totals count; two or more, buckets.
        bool bucketed = _values is not null && !_unbucketed && _buckets.Count <= _maxBuckets;
        List<RollupBucket> buckets = [];
        if (bucketed)
        {
            foreach (BucketSums bucket in _buckets)
            {
                buckets.Add(new RollupBucket(bucket.Image, bucket.Low, bucket.High, bucket.Rows));
            }
        }

        ArrayBufferWriter<byte> written = new ArrayBufferWriter<byte>(64 << 10);
        List<RollupColumn> columns = [];
        foreach ((int field, ColumnSums sums) in _columns)
        {
            if (sums.Children != _children || sums.Totals.Finish() is not ({ } totals, var sketches))
            {
                continue;
            }

            // Each region gives each chunk its checksum, and its header its own, so that a reader of some values reads
            // the header, then their chunks.
            (IndexSegment counts, int countsHead) = Region(written, totals);
            (IndexSegment? totalSketches, int sketchesHead) = Region(written, sketches);
            IndexSegment? bucketCounts = null;
            IndexSegment? bucketSketches = null;
            int bucketCountsHead = 0;
            int bucketSketchesHead = 0;
            if (buckets.Count > 1)
            {
                List<(ColumnCounts Counts, ColumnSketches? Sketches)?> parts = [];
                foreach (BucketSums bucket in _buckets)
                {
                    parts.Add(bucket.Columns.TryGetValue(field, out CountsMerge? merge) ? merge.Finish() : null);
                }

                if (CountsBuckets.Together(parts) is ({ } together, var togetherSketches))
                {
                    (bucketCounts, bucketCountsHead) = Region(written, together);
                    (bucketSketches, bucketSketchesHead) = Region(written, togetherSketches);
                }
            }

            columns.Add(new RollupColumn(field, counts, totalSketches, bucketCounts, bucketSketches)
            {
                MeasureFields = totals.MeasureFields,
                Sketched = totals.Sketched && sketches?.Sketches is not null,
                LeavesOut = Array.Exists(totals.Groups, static group => group.Kind == CountedValue.Others),
                CountsHead = countsHead,
                SketchesHead = sketchesHead,
                BucketCountsHead = bucketCountsHead,
                BucketSketchesHead = bucketSketchesHead,
            });
        }

        List<RollupPaths> paths = PathsOf(written);
        RollupEntry entry = new RollupEntry
        {
            Level = _level,
            Rank = _rank,
            FirstKey = _first,
            LastKey = _last,
            Children = _children,
            Objects = _objects,
            Rows = _rows,
            Key = key,
            Uid = uid,
            Bytes = written.WrittenCount,
            Summaries = ObjectSummaries.Union(_summaries),
            Fingerprint = _fingerprint.GetCurrentHashAsUInt128(),
            Buckets = buckets,
            Columns = columns,
            Paths = paths,
        };
        return (written.WrittenSpan.ToArray(), entry);
    }

    /// <summary>The region of <paramref name="counts"/>, written with a checksum a chunk, and the bytes of its header.</summary>
    private static (IndexSegment Region, int Head) Region(ArrayBufferWriter<byte> written, ColumnCounts counts)
    {
        counts.ChunkSums = true;
        byte[] bytes = counts.ToBytes();
        return (Region(written, bytes), ColumnCounts.ReadDirectory(bytes).HeaderBytes);
    }

    /// <summary>The region of <paramref name="sketches"/>, written with a checksum a chunk, and the bytes of its header; none for none.</summary>
    private static (IndexSegment? Region, int Head) Region(ArrayBufferWriter<byte> written, ColumnSketches? sketches)
    {
        if (sketches is null)
        {
            return (null, 0);
        }

        sketches.ChunkSums = true;
        byte[] bytes = sketches.ToBytes();
        return (Region(written, bytes), ColumnSketches.ReadDirectory(bytes).HeaderBytes);
    }

    private static IndexSegment Region(ArrayBufferWriter<byte> written, byte[] bytes)
    {
        IndexSegment region = IndexSegment.Of(written.WrittenCount, bytes, 0);
        written.Write(bytes);
        return region;
    }

    /// <summary>Counts a child: its first and last tree keys, what the fingerprint hashes of it, its summaries, rows and objects.</summary>
    private void Child(ReadOnlyMemory<byte> first, ReadOnlyMemory<byte> last, ReadOnlySpan<byte> hashed, ObjectSummaries summaries, long rows, long objects)
    {
        if (_children > 0 && first.Span.SequenceCompareTo(_last.Span) <= 0)
        {
            throw new InvalidOperationException("A rollup's children come in the order of their tree keys, each past the one before.");
        }

        _first = _children == 0 ? first : _first;
        _last = last;
        _fingerprint.Append(first.Span);
        _fingerprint.Append(hashed);
        _summaries.Add(summaries);
        _rows += rows;
        _objects += objects;
        _children++;
    }

    private ColumnSums SumsOf(int field)
    {
        if (!_columns.TryGetValue(field, out ColumnSums? sums))
        {
            _columns[field] = sums = new ColumnSums();
        }

        return sums;
    }

    /// <summary>The bucket of an object of partition value <paramref name="image"/> and summaries <paramref name="summaries"/>.</summary>
    private BucketSums? BucketOf(FilterLiteral image, ObjectSummaries summaries, long rows) =>
        summaries.TryGet(_key.LeadingPath, out ColumnSummary column) && column.HasMin && column.HasMax
            ? BucketOf(image, column.Min, column.Max, rows)
            : Unbucketed();

    /// <summary>The bucket of partition value <paramref name="image"/>, its bounds and rows grown by a child's.</summary>
    private BucketSums BucketOf(FilterLiteral image, FilterLiteral low, FilterLiteral high, long rows)
    {
        // The children come in key order, and so their values: a value is the last bucket's or a new one past it.
        BucketSums bucket;
        if (_buckets.Count > 0 && KeyCursor.Compare(_buckets[^1].Image, image) == 0)
        {
            bucket = _buckets[^1];
            bucket.Low = KeyCursor.Compare(low, bucket.Low) < 0 ? low : bucket.Low;
            bucket.High = KeyCursor.Compare(high, bucket.High) > 0 ? high : bucket.High;
        }
        else
        {
            bucket = new BucketSums(image, low, high);
            _buckets.Add(bucket);
        }

        bucket.Rows += rows;
        return bucket;
    }

    /// <summary>
    /// Whether the counts of each partition value are merged apart as well as in the totals: not for a run of one value, nor
    /// once the run holds more than the rollup keeps, or a child of none.
    /// </summary>
    private bool Apart => _maxBuckets > 1 && !_unbucketed && _buckets.Count <= _maxBuckets;

    private BucketSums? Unbucketed()
    {
        _unbucketed = true;
        return null;
    }

    /// <summary>A column's totals over the children, and how many children counted it.</summary>
    private sealed class ColumnSums
    {
        internal CountsMerge Totals { get; } = new CountsMerge();

        internal int Children { get; set; }
    }

    /// <summary>A partition value's bounds, rows and counts over the children of that value.</summary>
    private sealed class BucketSums(FilterLiteral image, FilterLiteral low, FilterLiteral high)
    {
        internal FilterLiteral Image { get; } = image;

        internal FilterLiteral Low { get; set; } = low;

        internal FilterLiteral High { get; set; } = high;

        internal long Rows { get; set; }

        internal Dictionary<int, CountsMerge> Columns { get; } = [];

        internal CountsMerge MergeOf(int field)
        {
            if (!Columns.TryGetValue(field, out CountsMerge? merge))
            {
                Columns[field] = merge = new CountsMerge();
            }

            return merge;
        }
    }
}
