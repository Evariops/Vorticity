using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Buffers;
using Vorticity.Compute;
using Vorticity.Execution;
using Vorticity.IO;
using Vorticity.Layouts;
using Vorticity.Paging;
using Vorticity.Serialization.Schemas;

namespace Vorticity.Scanning;

internal sealed partial class TerminalScan
{
    /// <summary>
    /// The segments of the splits a terminal decodes, read ahead of its lanes over a source whose read is a round trip: into
    /// the set the lanes share, where a split finds what was read for it, or waits for it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A lane reads a split, waits for it, decodes it, then reads the next: a count of one lane had one read in flight
    /// whatever the source, and waited a round trip a chunk. Before its first split and at each one done, the lanes start the
    /// reads of the splits that come in reach, one of them walking for all: a split whose segments are all held or on their
    /// way starts none. As many reads are held, past the splits done, as a pass's lanes keep in flight together, or
    /// as a share of the memory holds (<see cref="ReadAheadPool.Within"/>): reads, not splits, eight splits of 8 192 rows lying
    /// in one chunk of 65 536, which the first of them reads.
    /// </para>
    /// <para>
    /// A count needs every split, and all in reach go at once. A terminal that may stop at any split, an any at its first row
    /// or an extreme at the first bound that cannot win, reads its first split alone, then two past those done, and twice as
    /// many at each one after.
    /// </para>
    /// <para>
    /// A read ahead that fails is no failure of the terminal: the lanes then read what they lack themselves, and meet it
    /// again if it lasts. One the memory has no room for halves how many are held from then on.
    /// </para>
    /// </remarks>
    private sealed class ReadsAhead : IDisposable
    {
        private readonly TerminalScan _scan;
        private readonly Decodes _decodes;
        private readonly Block<RowRange> _splits;
        private readonly int _count;
        private int _most;
        private readonly bool _grows;
        private readonly BlockMask? _live;
        private readonly Indexes.VariantKeyReads? _keys;
        private readonly CancellationTokenSource _ended;

        // One mark a split a lane has begun, whose segments the lane asks for itself.
        private readonly Block<int> _begun;

        // The splits done, the next one to look at, and whether a lane is walking them: the reads belong to that lane, the one
        // it holds and started nothing with last.
        private int _done;
        private int _next;
        private int _walking;
        private readonly List<Read> _reads = [];
        private Read? _spare;

        // The splits that started a read, in their order, but those the splits done are past; the walking lane's.
        private readonly Queue<int> _started = new Queue<int>();

        private ReadsAhead(
            TerminalScan scan, Decodes decodes, Block<RowRange> splits, int count, int most, bool grows, BlockMask? live, Indexes.VariantKeyReads? keys,
            Block<int> begun, CancellationToken cancellationToken)
        {
            _scan = scan;
            _decodes = decodes;
            _splits = splits;
            _count = count;
            _most = most;
            _grows = grows;
            _live = live;
            _keys = keys;
            _begun = begun;
            _ended = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        }

        /// <summary>
        /// Starts reading the first <paramref name="count"/> of <paramref name="splits"/>, in their order, into the segments
        /// <paramref name="decodes"/> holds, a few more at each one done when it <paramref name="grows"/>; null over a source
        /// that makes no round trip, when the first split asks for all the others do, or when the memory holds no two.
        /// </summary>
        internal static async ValueTask<ReadsAhead?> StartAsync(
            TerminalScan scan, Decodes decodes, Block<RowRange> splits, int count, bool grows, BlockMask? live,
            Indexes.VariantKeyReads? keys, CancellationToken cancellationToken)
        {
            if (count < 2 || scan._file.Source.CostsNoRoundTrip
                || scan.LargestReadAhead(decodes.Plan, splits, count, live, keys) is not (> 0 and var largest)
                || ReadAheadPool.Within(decodes.Room.Work.Limit, largest, count) is not (> 0 and int most))
            {
                return null;
            }

            Block<int> begun = Blocks.Rent<int>(count);
            begun.Clear();
            ReadsAhead ahead = new ReadsAhead(scan, decodes, splits, count, most, grows, live, keys, begun, cancellationToken);
            try
            {
                await ahead.WalkAsync().ConfigureAwait(false);
                return ahead;
            }
            catch
            {
                await EndAsync(ahead).ConfigureAwait(false);
                ahead.Dispose();
                throw;
            }
        }

        /// <summary>A lane is about to decode split <paramref name="split"/>, and reads what no one read or reads of it.</summary>
        internal void Begun(int split) => Volatile.Write(ref _begun[split], 1);

        /// <summary>A lane is done with a split: the reads go one split further, or more while their reach grows.</summary>
        internal ValueTask DoneAsync()
        {
            Interlocked.Increment(ref _done);
            return WalkAsync();
        }

        /// <summary>
        /// Calls off the reads of <paramref name="ahead"/>, null for none, once no lane but the caller's runs, and waits for them:
        /// none starts after.
        /// </summary>
        internal static async ValueTask EndAsync(ReadsAhead? ahead)
        {
            if (ahead is null)
            {
                return;
            }

            await ahead._ended.CancelAsync().ConfigureAwait(false);
            foreach (Read read in ahead._reads)
            {
                if (read.Flight.IsHeld)
                {
                    await read.Flight.TakeAsync().ConfigureAwait(false);
                }
            }
        }

        /// <summary>Gives back what the reads held, once they ended.</summary>
        public void Dispose()
        {
            foreach (Read read in _reads)
            {
                read.Own.Dispose();
                read.Requests.Dispose();
            }

            _ended.Dispose();
            Blocks.Return(_begun);
        }

        /// <summary>
        /// Whether the next split is in reach once <paramref name="done"/> are done: fewer reads held past them than may be, and
        /// no further than a terminal that may stop goes; none once someone lacks room. The walking lane's to ask.
        /// </summary>
        private bool InReach(int done)
        {
            if (_next >= _count || _decodes.IsNarrow || _ended.IsCancellationRequested || (_grows && _next >= (done == 0 ? 0L : (long)done + ReadAheadPool.Reached(int.MaxValue, done - 1))))
            {
                return false;
            }

            while (_started.TryPeek(out int split) && split < done)
            {
                _started.Dequeue();
            }

            return _started.Count < Volatile.Read(ref _most);
        }

        /// <summary>
        /// Starts the reads of the splits in reach that no lane began. A lane that finds another walking leaves it the splits
        /// it brought in reach: the walker looks again once it says it left.
        /// </summary>
        private async ValueTask WalkAsync()
        {
            int done;
            do
            {
                if (Interlocked.CompareExchange(ref _walking, 1, 0) != 0)
                {
                    return;
                }

                try
                {
                    for (; InReach(done = Volatile.Read(ref _done)); _next++)
                    {
                        if (Volatile.Read(ref _begun[_next]) != 0)
                        {
                            continue;
                        }

                        // What another split asked for is held or on its way, and is only held longer for this one.
                        Read read = _spare ??= await LandedAsync().ConfigureAwait(false);
                        long batch = Lane.FirstBatch(_next);
                        _scan.Register(read.Requests, _splits[_next]);
                        VortexFile.FillFromTail(_scan._file.Segments, read.Requests);
                        _decodes.Held.Claim(read.Requests, batch, null, default, default, out long claimed);
                        if (claimed == 0)
                        {
                            read.Requests.Release();
                            continue;
                        }

                        _spare = null;
                        _started.Enqueue(_next);
                        read.Flight.Keep(ReadAsync(read, batch));
                    }
                }
                finally
                {
                    Interlocked.Exchange(ref _walking, 0);
                }
            }
            while (done != Volatile.Read(ref _done));
        }

        /// <summary>A read that landed, or a new one.</summary>
        private async ValueTask<Read> LandedAsync()
        {
            foreach (Read read in _reads)
            {
                if (Volatile.Read(ref read.Landed))
                {
                    await read.Flight.TakeAsync().ConfigureAwait(false);
                    read.Landed = false;
                    return read;
                }
            }

            Read made = new Read(_decodes.Room.Ahead);
            _reads.Add(made);
            _scan.Describe(made.Requests, _live, _keys);
            return made;
        }

        /// <summary>Reads what <paramref name="read"/> claimed as batch <paramref name="batch"/>, and publishes it; never fails.</summary>
        private async ValueTask<int> ReadAsync(Read read, long batch)
        {
            try
            {
                await _decodes.Held.ReadOwnAsync(read.Requests, batch, _scan._file.Segments, read.Own, _scan._metrics, _ended.Token).ConfigureAwait(false);
            }
            catch (VortexMemoryException refused) when (refused.Asked > 0)
            {
                // The lanes that wait for what it claimed read it in the room they have, and fewer are read ahead of them.
                _decodes.Held.Withdraw(batch);
                Volatile.Write(ref _most, Volatile.Read(ref _most) / 2);
            }
            catch (Exception failure)
            {
                // The lanes that wait for what it claimed read it themselves.
                _decodes.Held.Abandon(batch);
                if (!_ended.IsCancellationRequested)
                {
                    VortexTelemetry.LetGo(failure, "scan.read_ahead");
                }
            }

            read.Requests.Release();
            Volatile.Write(ref read.Landed, true);
            return 0;
        }

        /// <summary>One read of a split's segments, used again once it landed: the set it registers and claims with, and the set it reads into.</summary>
        private sealed class Read(MemoryAccount account)
        {
            internal readonly SegmentRequestSet Requests = new SegmentRequestSet { Account = account };
            internal readonly SegmentRequestSet Own = new SegmentRequestSet { Account = account };
            internal Begun<int> Flight;
            internal bool Landed;
        }
    }

    /// <summary>Tells <paramref name="requests"/> how the terminal's splits read their chunks: by granules, by the variant columns' keys.</summary>
    private void Describe(SegmentRequestSet requests, BlockMask? live, Indexes.VariantKeyReads? keys)
    {
        requests.VariantKeys = keys;
        requests.Granules = _granules is { } geometry ? new Indexes.GranulePlans(geometry, _file, _take, live, _rows) : null;
    }

    /// <summary>Registers in <paramref name="requests"/> the segments of <paramref name="split"/>, as its decode does.</summary>
    private void Register(SegmentRequestSet requests, RowRange split)
    {
        LayoutNode root = _tree.Root;
        SplitExecution.Register(requests, in root, in _mask, split, _take);
    }

    /// <summary>
    /// The most bytes one of the first <paramref name="count"/> of <paramref name="splits"/>, cut by <paramref name="plan"/>,
    /// asks of the source that no split before it does; 0 when only the first does, and nothing is read ahead of the others,
    /// nor when the session's cache holds what they ask for, as it does for a question asked again.
    /// </summary>
    /// <remarks>
    /// In the segment set of a context lent, which the first lane then takes, and the chunks looked for whole before their
    /// granules are planned: a count asked again over 96 objects, a set and a plan made for each, allocated 0.9 MB to find
    /// nothing to read (2026-12-25).
    /// </remarks>
    private long LargestReadAhead(SplitPlan plan, Block<RowRange> splits, int count, BlockMask? live, Indexes.VariantKeyReads? keys)
    {
        using LentContext lent = new LentContext(Rent(live, MemoryAccount.Kept));
        SegmentRequestSet requests = lent.Context.Segments;
        (requests.VariantKeys, requests.ZoneKeys, requests.Granules) = (keys, null, null);
        long largest = Largest(requests, plan, splits, count);
        if (largest > 0 && _granules is not null)
        {
            requests.Release();
            Describe(requests, live, keys);
            largest = Largest(requests, plan, splits, count);
            requests.Granules = null;
        }

        requests.VariantKeys = null;
        return largest;
    }

    /// <summary><see cref="LargestReadAhead"/>, the splits registered in <paramref name="requests"/> as it was told they are read.</summary>
    /// <remarks>
    /// By the first split of each run that lies in one window: a chunk larger than a split is asked for by all of them alike,
    /// and a day's object cut into 132 000 splits holds a few thousand windows.
    /// </remarks>
    private long Largest(SegmentRequestSet requests, SplitPlan plan, Block<RowRange> splits, int count)
    {
        long largest = 0;
        long window = -1;
        bool further = false;
        for (int i = 0; i < count; i++)
        {
            plan.WindowOf(splits[i].Start, out int lead, out _);
            if (splits[i].Start - lead == window)
            {
                // Read by its granules, a chunk gives each split of a window its own ranges.
                further |= _granules is not null;
                continue;
            }

            window = splits[i].Start - lead;
            int before = requests.Count;
            Register(requests, splits[i]);
            long bytes = 0;
            for (int slot = before; slot < requests.Count; slot++)
            {
                SegmentSpec spec = requests.GetSpec(slot);
                bytes += requests.IsFilled(slot) || _file.Holds(in spec) || SessionReader.Holds(_file.Source, in spec) ? 0 : spec.Length;
            }

            further |= i > 0 && bytes > 0;
            largest = Math.Max(largest, bytes);
        }

        return further ? largest : 0;
    }
}
