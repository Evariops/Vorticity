using System;
using System.Collections.Generic;
using Vorticity.IO;
using Vorticity.Serialization.Schemas;

namespace Vorticity.Indexes;

/// <summary>
/// Regions of index runs to read, grouped by the origin their offsets count in. A run's offsets
/// count from the start of its origin -- the file, or the fragment it came from -- and its payloads
/// name the arrays of that origin's encoding table, so regions of two origins can be neither read
/// by one request nor decoded by one context.
/// </summary>
/// <typeparam name="T">What the caller keeps to decode each region once it is read.</typeparam>
internal sealed class IndexBatches<T> : IDisposable
{
    // The batches in origin order: a file's runs come from one origin, an appended one's from a few. A sorted dictionary made
    // a tree, its nodes and, to walk it, a stack, at every lookup of every question.
    private readonly List<KeyValuePair<int, Batch>> _batches = [];

    /// <summary>The batches, by origin, in origin order.</summary>
    internal List<KeyValuePair<int, Batch>> ByOrigin => _batches;

    /// <summary>The batch of the origin <paramref name="run"/> is read from.</summary>
    /// <param name="run">A run of the file's directory.</param>
    /// <returns>Its batch, created on first use.</returns>
    internal Batch For(IndexRun run)
    {
        int origin = run.Origin;
        int at = 0;
        for (; at < _batches.Count && _batches[at].Key <= origin; at++)
        {
            if (_batches[at].Key == origin)
            {
                return _batches[at].Value;
            }
        }

        Batch batch = new Batch();
        _batches.Insert(at, new KeyValuePair<int, Batch>(origin, batch));
        return batch;
    }

    public void Dispose()
    {
        foreach ((int _, Batch batch) in _batches)
        {
            batch.Dispose();
        }

        _batches.Clear();
    }

    /// <summary>The regions of one origin, and what the caller keeps to decode them.</summary>
    internal sealed class Batch : IDisposable
    {
        private IndexSegment[] _regions = [];
        private int _named;

        /// <summary>The regions, read together from the origin's source.</summary>
        internal SegmentRequestSet Requests { get; } = new SegmentRequestSet();

        /// <summary>What each region is for.</summary>
        internal List<T> Wanted { get; } = [];

        /// <summary>
        /// The regions <see cref="Add"/> registered, in slot order, which a reader that keeps index regions keeps
        /// (<see cref="IndexRegionReads.ReadRegionsAsync"/>); a slot registered otherwise names none.
        /// </summary>
        internal ReadOnlyMemory<IndexSegment> Regions => _regions.AsMemory(0, _named);

        /// <summary>Registers <paramref name="region"/> and returns its slot, the one it was given before if it was.</summary>
        internal int Add(IndexSegment region)
        {
            int slot = Requests.Add(new SegmentSpec(region.Offset, region.Length, region.AlignmentExponent, 0, 0));
            // The batch's own array: the regions go to an asynchronous read as memory of their type, which a block of
            // bytes cannot give.
            if (slot >= _regions.Length)
            {
                Array.Resize(ref _regions, Math.Max(slot + 1, Math.Max(16, 2 * _regions.Length)));
            }

            // A slot registered without its region, between two that were, names none.
            _regions.AsSpan(_named, Math.Max(slot - _named, 0)).Clear();
            _regions[slot] = region;
            _named = Math.Max(_named, slot + 1);
            return slot;
        }

        public void Dispose()
        {
            Requests.Dispose();
            _regions = [];
            _named = 0;
        }
    }
}
