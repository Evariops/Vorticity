using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Aggregating;
using Vorticity.Arrays;
using Vorticity.IO;
using Vorticity.Layouts;
using Vorticity.Serialization.Schemas;

namespace Vorticity.Dataset;

internal sealed partial class DatasetScanBuilder
{
    /// <summary>
    /// Reads into <paramref name="cache"/> what the scan would read from the store of each object its walk keeps, decoding
    /// nothing: the regions the object's table of contents declares, its open, and, when the cache keeps data, the segments
    /// of the columns the scan reads, its filter's with its projection's, those the open read and those the cache holds left
    /// alone. The objects go side by side, as many as the session reads at once, and their segments a request's worth at a
    /// time under the scan's memory, within what a pass reads ahead. The bytes read from the store into the cache, about: a
    /// second warm-up over the same version reads none.
    /// </summary>
    /// <remarks>
    /// A dataset that appends every few seconds and merges what it appended rewrites its recent rows into new objects without
    /// end, each new to a cache keyed by object: a reader's first question over the recent hours opened each of them at the
    /// store's latency. Warmed after each refresh, the same question finds them on the disk.
    /// </remarks>
    internal async ValueTask<long> WarmAsync(SynopsisCache cache, CancellationToken cancellationToken)
    {
        List<PositionedObject> objects = [];
        await foreach (PositionedObject held in WalkAsync(cancellationToken).ConfigureAwait(false))
        {
            if (Covered(held) > 0)
            {
                objects.Add(held);
            }
        }

        if (objects.Count == 0)
        {
            return 0;
        }

        // What the warm-up read from the store is what the cache took in meanwhile, its writes pending included: what it read
        // from the disk takes nothing in. A question beside it that fills the cache too is counted with it, hence about.
        long before = cache.HeldBytes;
        QueryMemory memory = _memory ?? QueryMemory.Start(_dataset.Session);
        try
        {
            // The segments read a request's worth at a time, within what a pass reads ahead: the room of a few requests.
            long request = Math.Max(VortexLimits.MaxAlignment, _dataset.Profile.MaxRequestBytes);
            using SemaphoreSlim reading = new SemaphoreSlim((int)Math.Clamp(AggregationEngine.ReadAheadTarget / request, 1, int.MaxValue));
            await Execution.Waits.ForAsync(
                objects.Count,
                Math.Max(1, _dataset.Session.Options.MaxConcurrentReads),
                async (i, token) => await WarmObjectAsync(objects[i], cache, memory, reading, request, token).ConfigureAwait(false),
                cancellationToken).ConfigureAwait(false);

            return Math.Max(0, cache.HeldBytes - before);
        }
        finally
        {
            if (_memory is null)
            {
                memory.Dispose();
            }
        }
    }

    /// <summary>
    /// Warms one object: its declared regions, then its open and the segments of the columns read, none the cache holds or the
    /// open read.
    /// </summary>
    private async Task WarmObjectAsync(
        PositionedObject held, SynopsisCache cache, QueryMemory memory, SemaphoreSlim reading, long request, CancellationToken cancellationToken)
    {
        await _dataset.WarmRegionsAsync(cache, held.Entry, cancellationToken).ConfigureAwait(false);
        if (!cache.KeepsData)
        {
            return;
        }

        // Opened as a read of its rows opens it, through the cache: its tail goes to the disk, and the handle keeps it open.
        ObjectLease lease = await _version.RentAsync(held.Entry, cancellationToken, rows: true).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            VortexFile file = lease.File;
            IKeptRanges? kept = SessionReader.Unwrap(file.Source) as IKeptRanges;

            // The masks name the version's columns, where an object of an earlier schema need not hold them: all of its
            // columns then, as a cut reads them.
            FieldMask mask = _version.Schema.ColumnsOf(file.DType, held.Entry.Key) is null ? ReadMask : FieldMask.All;
            List<SegmentSpec> wanted = [];
            Segments(file, mask, wanted);

            SegmentRequestSet? requests = null;
            long grouped = 0;
            try
            {
                foreach (SegmentSpec spec in wanted)
                {
                    if (spec.Length == 0 || file.Holds(in spec) || kept?.Keeps((long)spec.Offset, (int)spec.Length, 1 << spec.AlignmentExponent) == true)
                    {
                        continue;
                    }

                    if (requests is not null && grouped + spec.Length > request)
                    {
                        await ReadGroupAsync(file, requests, grouped, memory, reading, cancellationToken).ConfigureAwait(false);
                        requests = null;
                        grouped = 0;
                    }

                    requests ??= new SegmentRequestSet { Account = _account ?? memory.Account };
                    requests.Add(spec);
                    grouped += spec.Length;
                }

                if (requests is not null)
                {
                    await ReadGroupAsync(file, requests, grouped, memory, reading, cancellationToken).ConfigureAwait(false);
                    requests = null;
                }
            }
            finally
            {
                // A group handed to its read is that read's to let go; one left here, by a failure, is let go here.
                requests?.Dispose();
            }
        }
    }

    /// <summary>
    /// Reads one group of an object's segments through its reader, which hands them to the cache, once the scan's memory
    /// grants them and one of the requests at once is free; let go as soon as read. Nothing when the memory can never grant
    /// them: a warm-up is a convenience, and the question that comes reads them itself.
    /// </summary>
    private static async Task ReadGroupAsync(
        VortexFile file, SegmentRequestSet requests, long bytes, QueryMemory memory, SemaphoreSlim reading, CancellationToken cancellationToken)
    {
        await reading.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!memory.TryGrow(bytes) && !await memory.WaitToGrowAsync(bytes, cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            try
            {
                await file.Source.ReadManyAsync(requests, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                memory.Shrink(bytes);
            }
        }
        finally
        {
            reading.Release();
            requests.Dispose();
        }
    }

    /// <summary>The segments of <paramref name="file"/> a read of <paramref name="mask"/>'s columns may ask for: the root's own, and every one under each column read.</summary>
    private static void Segments(VortexFile file, FieldMask mask, List<SegmentSpec> into)
    {
        ReadOnlySpan<SegmentSpec> specs = file.SegmentSpecs;
        LayoutNode root = file.LayoutTree.Root;
        foreach (uint segment in root.Segments)
        {
            into.Add(specs[(int)segment]);
        }

        if (root.Encoding != LayoutEncodingId.Struct || mask.IsAll)
        {
            for (int c = 0; c < root.ChildCount; c++)
            {
                Under(root.GetChild(c), specs, into);
            }

            return;
        }

        for (int i = 0; i < mask.NamedFieldCount; i++)
        {
            int field = mask.GetNamedField(i);
            if (field < root.ChildCount)
            {
                Under(root.GetChild(field), specs, into);
            }
        }

        static void Under(LayoutNode node, ReadOnlySpan<SegmentSpec> specs, List<SegmentSpec> into)
        {
            foreach (uint segment in node.Segments)
            {
                into.Add(specs[(int)segment]);
            }

            for (int c = 0; c < node.ChildCount; c++)
            {
                Under(node.GetChild(c), specs, into);
            }
        }
    }
}
