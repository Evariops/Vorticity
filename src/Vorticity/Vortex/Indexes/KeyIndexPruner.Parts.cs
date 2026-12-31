using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Compute;
using Vorticity.Execution;
using Vorticity.IO;

namespace Vorticity.Indexes;

// The pieces of words a text match asks of a token index: looked for in every word the index lists, whose blocks are those that
// may match.
internal sealed partial class KeyIndexPruner
{
    /// <summary>The bytes of words a lane reads at once.</summary>
    private const long WordsAtOnce = 1L << 20;

    /// <summary>
    /// The share of a run's blocks, one in as many, that must be left to read for its words to be gone over: an index takes a
    /// tenth of its data, and the words of a run are those of all its blocks.
    /// </summary>
    private const int LeastShare = 8;

    /// <summary>
    /// Goes over the words of the token indexes for the pieces of words the filter asks for, and records the blocks of those that
    /// hold one; whether it did for any run.
    /// </summary>
    private async ValueTask<bool> ClaimPartsAsync(IIndexHost file, BlockMask live, BlockMask? scope, int degree, CancellationToken cancellationToken)
    {
        bool isAny = false;
        foreach (Column column in _columns.Values)
        {
            if (column.Asked.Parts.Length == 0)
            {
                continue;
            }

            foreach (Run run in column.Runs)
            {
                if (!column.IsWorthReading(run.Meta, live, scope))
                {
                    continue;
                }

                int pagesBefore = run.Table.PagesRead;
                column.PartsMayBeIn(run.Meta, false);
                bool isRead;
                try
                {
                    isRead = await ReadPartsAsync(file, column, run, live, degree, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception failure) when (failure is VortexFormatException or OverflowException)
                {
                    // Words that do not read tell nothing.
                    isRead = false;
                }

                if (!isRead)
                {
                    column.PartsMayBeIn(run.Meta, true);
                }

                Segments += run.Table.PagesRead - pagesBefore;
                isAny |= isRead;
            }
        }

        return isAny;
    }

    /// <summary>
    /// Goes over the words of <paramref name="run"/>, some segments at once on each of <paramref name="degree"/> lanes at most,
    /// until each piece may be in every live block. False when a segment makes no sense.
    /// </summary>
    private async ValueTask<bool> ReadPartsAsync(IIndexHost file, Column column, Run run, BlockMask live, int degree, CancellationToken cancellationToken)
    {
        ISegmentReader reader = file.IndexSourceOf(run.Meta.Origin);
        List<List<Fence>> reads = await SegmentsOfPartsAsync(reader, column, run, cancellationToken).ConfigureAwait(false);
        LaneBudget lanes = ((file as VortexFile)?.Session ?? VortexSession.Default).Lanes;
        bool isRead = true;
        bool isOver = false;
        await Lanes.ForAsync(
            lanes, reads.Count, file is VortexFile ? degree : 1,
            async (read, token) =>
            {
                lock (column)
                {
                    if (isOver)
                    {
                        return;
                    }
                }

                bool isSound = await ReadPartsAsync(file, reader, column, run, reads[read], token).ConfigureAwait(false);
                lock (column)
                {
                    isRead &= isSound;
                    isOver = !isRead || column.PartsAreIn(run.Meta, live);
                }
            },
            cancellationToken).ConfigureAwait(false);
        return isRead;
    }

    /// <summary>The segments of <paramref name="run"/> that may list a word with a piece asked for, those read at once together.</summary>
    private static async ValueTask<List<List<Fence>>> SegmentsOfPartsAsync(ISegmentReader reader, Column column, Run run, CancellationToken cancellationToken)
    {
        List<List<Fence>> reads = [];
        long bytes = WordsAtOnce;
        long segment = column.Asked.FirstWord is { } first
            ? await run.Table.LowerBoundAsync(reader, new KeyProbe(column.Asked.Layout, first), cancellationToken).ConfigureAwait(false)
            : 0;
        for (; segment < run.Table.SegmentCount; segment++)
        {
            Fence fence = await run.Table.GetAsync(reader, segment, cancellationToken).ConfigureAwait(false);
            if (fence.Bounds.Entries == 0)
            {
                continue;
            }

            if (column.Asked.IsPast(fence.Bounds))
            {
                break;
            }

            if (bytes >= WordsAtOnce)
            {
                reads.Add([]);
                bytes = 0;
            }

            reads[^1].Add(fence);
            bytes += fence.Regions[0].Length;
        }

        return reads;
    }

    /// <summary>Reads the words of <paramref name="some"/> segments, then the blocks of those segments alone that have one asked for.</summary>
    private async ValueTask<bool> ReadPartsAsync(
        IIndexHost file, ISegmentReader reader, Column column, Run run, List<Fence> some, CancellationToken cancellationToken)
    {
        List<(Fence Fence, List<(int Literal, int Low, int High)> Words)> found = [];
        using (IndexBatches<Fence>.Batch batch = new IndexBatches<Fence>.Batch())
        {
            int[] slots = [.. some.ConvertAll(fence => batch.Add(fence.Regions[0]))];
            await ReadAsync(reader, batch.Requests, batch.Regions, cancellationToken).ConfigureAwait(false);
            using IndexContext lease = IndexContext.Of(file, run.Meta.Origin);
            for (int i = 0; i < slots.Length; i++)
            {
                List<(int Literal, int Low, int High)> words = [];
                if (!Intact(batch.Requests, slots.AsSpan(i, 1), some[i]) || !column.TryFindParts(lease.Context, batch.Requests.GetBuffer(slots[i]), some[i], words))
                {
                    return false;
                }

                if (words.Count > 0)
                {
                    found.Add((some[i], words));
                }
            }
        }

        if (found.Count == 0)
        {
            return true;
        }

        using IndexBatches<Fence>.Batch lists = new IndexBatches<Fence>.Batch();
        int[] named = new int[2 * found.Count];
        for (int i = 0; i < found.Count; i++)
        {
            named[2 * i] = lists.Add(found[i].Fence.Regions[1]);
            named[(2 * i) + 1] = lists.Add(found[i].Fence.Regions[2]);
        }

        await ReadAsync(reader, lists.Requests, lists.Regions, cancellationToken).ConfigureAwait(false);
        using IndexContext held = IndexContext.Of(file, run.Meta.Origin);
        for (int i = 0; i < found.Count; i++)
        {
            (Fence fence, List<(int Literal, int Low, int High)> words) = found[i];
            VortexBuffer offsets = lists.Requests.GetBuffer(named[2 * i]);
            VortexBuffer blocks = lists.Requests.GetBuffer(named[(2 * i) + 1]);
            if (!fence.Regions[1].Holds(offsets.Span) || !fence.Regions[2].Holds(blocks.Span)
                || !column.TryMarkParts(held.Context, offsets, blocks, run, fence, words))
            {
                return false;
            }
        }

        return true;
    }

    private sealed partial class Asked
    {
        /// <summary>The first word that may hold one of <see cref="Parts"/>, where each begins its word; null when one may be in any word.</summary>
        internal byte[]? FirstWord { get; private set; }

        /// <summary>Whether no word from the first of <paramref name="bounds"/> on begins as one of <see cref="Parts"/> does.</summary>
        internal bool IsPast(KeySegment bounds)
        {
            if (FirstWord is null)
            {
                return false;
            }

            foreach ((WordPart part, int _) in Parts)
            {
                if (Layout.Compare(bounds.Min, part.Bytes) <= 0 || bounds.Min.AsSpan().StartsWith(part.Bytes))
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>The least of <see cref="Parts"/>, when all begin their words.</summary>
        private byte[]? LeastStart()
        {
            byte[]? least = null;
            foreach ((WordPart part, int _) in Parts)
            {
                if (part.Place != WordPlace.Start)
                {
                    return null;
                }

                least = least is null || Layout.Compare(part.Bytes, least) < 0 ? part.Bytes : least;
            }

            return least;
        }
    }

    private sealed partial class Column
    {
        /// <summary>Has every piece of a word maybe in each block of <paramref name="run"/>, or in none of them yet.</summary>
        internal void PartsMayBeIn(IndexRun run, bool isIn)
        {
            (ulong first, ulong end) = BlocksOf(run);
            foreach ((WordPart _, int set) in Asked.Parts)
            {
                Fill(Set(set), first, end, isIn);
            }
        }

        /// <summary>Whether the run is covered and enough of its blocks are live, in <paramref name="scope"/> when there is one, for its words to be gone over.</summary>
        internal bool IsWorthReading(IndexRun run, BlockMask live, BlockMask? scope)
        {
            (ulong first, ulong end) = BlocksOf(run);
            if (first >= end || ((Covered[(int)(first >> 6)] >> (int)(first & 63)) & 1) == 0)
            {
                return false;
            }

            long left = 0;
            for (int block = live.NextLive((int)first); block < (int)end; block = live.NextLive(block + 1))
            {
                left += scope is null || scope.IsLive(block) ? 1 : 0;
            }

            return left > 0 && left * LeastShare >= (long)(end - first);
        }

        /// <summary>Whether each piece of a word may be in every live block of <paramref name="run"/>: no other word tells more.</summary>
        internal bool PartsAreIn(IndexRun run, BlockMask live)
        {
            (ulong first, ulong end) = BlocksOf(run);
            for (int block = live.NextLive((int)first); block < (int)end; block = live.NextLive(block + 1))
            {
                foreach ((WordPart _, int set) in Asked.Parts)
                {
                    if (((Set(set)[block >> 6] >> (block & 63)) & 1) == 0)
                    {
                        return false;
                    }
                }
            }

            return true;
        }

        /// <summary>The words of a segment that may hold each piece, as ranges of entries, into <paramref name="found"/>. False when the segment makes no sense.</summary>
        internal bool TryFindParts(ScanContext context, VortexBuffer words, Fence fence, List<(int Literal, int Low, int High)> found)
        {
            if (fence.Bounds.Entries > int.MaxValue)
            {
                return false;
            }

            context.ResetBatch();
            int entries = (int)fence.Bounds.Entries;
            CanonicalNode keys = context.Canonical.GetNode(Decode(context, words, _keyType, entries));
            if (!Fits(keys, entries))
            {
                return false;
            }

            for (int part = 0; part < Asked.Parts.Length; part++)
            {
                WordPart asked = Asked.Parts[part].Part;
                int from = -1;
                for (int entry = 0; entry <= entries; entry++)
                {
                    bool isIn = entry < entries && asked.MayBeIn(KeyAt(keys, entry));
                    if (isIn && from < 0)
                    {
                        from = entry;
                    }
                    else if (!isIn && from >= 0)
                    {
                        found.Add((Asked.Literals + part, from, entry));
                        from = -1;
                    }
                }
            }

            return true;
        }

        /// <summary>Marks the blocks of <paramref name="words"/>, those <see cref="TryFindParts"/> found in the segment. False when its lists make no sense.</summary>
        internal bool TryMarkParts(
            ScanContext context, VortexBuffer offsets, VortexBuffer lists, Run run, Fence fence, List<(int Literal, int Low, int High)> words)
        {
            context.ResetBatch();
            if (!TryPostings(context, offsets, lists, (int)fence.Bounds.Entries, out ReadOnlySpan<uint> starts, out ReadOnlySpan<uint> blocks))
            {
                return false;
            }

            // Lanes that read other segments mark theirs in the same words of bits.
            lock (this)
            {
                foreach ((int literal, int low, int high) in words)
                {
                    MarkPostings(literal, low, high, starts, blocks, run.Meta.FirstBlock);
                }
            }

            return true;
        }
    }
}
