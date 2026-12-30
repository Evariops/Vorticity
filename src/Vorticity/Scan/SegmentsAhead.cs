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

/// <summary>
/// The segments of the rows ahead of the lanes that read a file, over a source whose read is a round trip: read once for all
/// the lanes, a window of rows at a time, and held until the lane that reads the window took them.
/// </summary>
/// <remarks>
/// <para>
/// A window is what lies between two boundaries of the plan, where a chunk of some column ends: every split of a window asks
/// for the same segments, so that a window is what a read brings. Splits counted
/// one by one, eight of 8 192 rows read ahead lay in one chunk of 65 536 and made one read.
/// </para>
/// <para>
/// The lanes of a pass share it, each through the <see cref="Range"/> of the rows it reads, a reader that finds in it the
/// segments a lane asks for, waits for those on their way, and reads itself the others. The windows read are those the lanes
/// come to first: the next of the range that has the fewest read ahead, and those of the first range no lane began, as far
/// ahead as the lane that ends first has windows left. Two lanes that read ahead in their own range alone waited a round trip
/// at the start of every range.
/// </para>
/// <para>
/// Where the lanes read a chunk by its granules (<see cref="Indexes.GranulePlans"/>), every split asks for bytes of its own:
/// the window is then planned a run of live splits at a time, what a run needs holding what each of its splits, or of the
/// splits widened over it, asks for. Eight splits of one chunk of 36 KB each made eight round trips.
/// </para>
/// <para>
/// A read ahead that fails is no failure of the pass: nothing more is read ahead, and the lanes read what they lack
/// themselves, and meet the failure again if it lasts.
/// </para>
/// <para>
/// What it holds is counted as it is read, and may be let go of at any time by whoever lacks the room
/// (<see cref="LetGoOfAll"/>): the lanes read it again in their own. It then reads half as far ahead, as it does when it is
/// itself refused a block, and one window further at each read that lands.
/// </para>
/// </remarks>
internal sealed class SegmentsAhead : IAsyncDisposable
{
    private readonly VortexFile _file;
    private readonly LayoutTree _tree;
    private readonly FieldMask _mask;
    private readonly SplitPlan _plan;
    private readonly BlockMask? _live;
    private readonly RowSelection? _take;
    private readonly Range[] _ranges;
    private readonly int _most;
    private readonly bool _forRows;
    private readonly ReadAheadPool? _pool;
    private readonly int _borrowable;
    private readonly CancellationTokenSource _ended;

    private readonly Lock _gate = new Lock();
    private readonly Dictionary<(ulong Offset, uint Length), Held> _held = [];
    private readonly SegmentRequestSet _asked = new SegmentRequestSet();
    private readonly List<Range> _begun = [];
    private readonly List<Flight> _flights = [];
    private readonly Stack<Flight> _landed = [];
    private readonly Stack<Window> _windows = [];

    // The first range of the order no lane may have begun, the windows read that no lane entered, and those none left behind.
    private int _queued;

    // The windows read ahead at most now: under the most it was given while the memory is short.
    private int _places;
    private int _ahead;
    private int _kept;
    private int _borrowed;

    // The windows a scan of rows may hold, which grow as its consumer takes batches.
    private long _reach;
    private bool _atOnce;
    private bool _stopped;
    private bool _disposed;

    // Where what is read is counted; null until the first lane reads.
    private WorkLease _lease;
    private Room? _room;

    /// <param name="file">The file read.</param>
    /// <param name="tree">Its layout.</param>
    /// <param name="mask">The columns the lanes read, the filter's among them.</param>
    /// <param name="plan">The splits of every range's rows.</param>
    /// <param name="ranges">The rows the lanes read, in the order they take them.</param>
    /// <param name="lanes">How many of the first ranges a lane takes at once.</param>
    /// <param name="places">The windows read ahead at most.</param>
    /// <param name="live">The blocks the lanes read, or null for every one.</param>
    /// <param name="take">The rows the lanes read, or null for every one.</param>
    /// <param name="forRows">
    /// Whether the rows go to a consumer that may stop at any batch: what is read ahead then grows as it takes them
    /// (<see cref="ReadAheadPool.Reached"/>), and the window it reads takes a place.
    /// </param>
    /// <param name="pool">What the lanes of a pass that finished gave up, which a scan of its own takes past its places; null for none.</param>
    /// <param name="cancellationToken">Cancels the reads.</param>
    internal SegmentsAhead(
        VortexFile file, LayoutTree tree, in FieldMask mask, SplitPlan plan, ReadOnlySpan<RowRange> ranges, int lanes, int places,
        BlockMask? live, RowSelection? take, bool forRows, ReadAheadPool? pool, CancellationToken cancellationToken)
    {
        _file = file;
        _tree = tree;
        _mask = mask;
        _plan = plan;
        _live = live;
        _take = take;
        _most = places;
        _places = places;
        _forRows = forRows;
        _pool = pool;
        _borrowable = pool is null ? 0 : Math.Max(0, Math.Min(ReadAheadPool.Most, plan.BoundaryCount - 1) - places);
        _reach = 1;
        _ranges = new Range[ranges.Length];
        for (int r = 0; r < ranges.Length; r++)
        {
            Range range = _ranges[r] = new Range(this, ranges[r], SpanOf(ranges[r].Start), SpanOf(ranges[r].End - 1) + 1);
            if (r < lanes)
            {
                Begin(range);
            }
        }

        _ended = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    }

    /// <summary>
    /// Counts what is read in the memory of <paramref name="work"/>, or of a work of its own when it is null: called once,
    /// before the first lane reads.
    /// </summary>
    internal void Under(Work? work)
    {
        _lease = new WorkLease(work, _file.Session);
        _room = _lease.Work.OpenRoom();
        _room.LetAheadGo = LetGoOfAll;
    }

    /// <summary>
    /// Lets go of every segment held, for whoever lacks the room: a lane that took one keeps its own reference, and one that
    /// comes to it reads it itself. On any flow.
    /// </summary>
    private void LetGoOfAll()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _places /= 2;
            foreach (Held held in _held.Values)
            {
                if (held.Owner is { } owner)
                {
                    held.Owner = null;
                    held.View = default;
                    owner.Release();
                    _dropped.Add(held);
                }
            }

            foreach (Held held in _dropped)
            {
                _held.Remove((held.Offset, held.Length));
            }

            _dropped.Clear();
        }
    }

    // What the last call of LetGoOfAll let go of, under the lock.
    private readonly List<Held> _dropped = [];


    /// <summary>The chunks of the variant columns the lanes read through some shredded keys alone; null for none.</summary>
    internal Indexes.VariantKeyReads? VariantKeys { get; set; }

    /// <summary>The columns the lanes take from their zones where they give a split's values; null for none.</summary>
    internal ZoneKeyReads? ZoneKeys { get; set; }

    /// <summary>The geometry of the chunks the lanes read a part of by their granules; null when they read every chunk whole.</summary>
    internal Indexes.GranuleGeometry? Granules { get; set; }

    /// <summary>
    /// Whether the windows of <paramref name="plan"/> are worth reading ahead one by one: each asks for the same segments
    /// whichever of its splits asks, and brings one larger than <see cref="BatchAsyncEnumerator.AlongSegmentBytes"/> the
    /// window before did not, but for the last. Windows that bring a few dozen bytes each are read many at a time, along with
    /// the batches that need them (<see cref="AlongWalk"/>), where a read ahead would make a request of each. A single window
    /// is worth it when its splits may ask for their <paramref name="granules"/> alone, a request each.
    /// </summary>
    internal static bool Serves(LayoutTree tree, in FieldMask mask, SplitPlan plan, bool granules)
    {
        LayoutNode root = tree.Root;
        if (plan.IsOne || (plan.BoundaryCount <= 2 && !granules) || ScanBuilder.RegistersByRows(in root, in mask))
        {
            return false;
        }

        LayoutReader reader = LayoutReaderTable.Require(in root);
        using SegmentRequestSet first = new SegmentRequestSet();
        using SegmentRequestSet second = new SegmentRequestSet();
        (SegmentRequestSet before, SegmentRequestSet here) = (first, second);
        for (int span = 0; span + 2 < plan.BoundaryCount; span++)
        {
            here.Release();
            reader.RegisterSegments(in root, new RowRange(plan.BoundaryAt(span), plan.BoundaryAt(span + 1)), in mask, here);
            bool brings = false;
            for (int slot = 0; slot < here.Count && !brings; slot++)
            {
                SegmentSpec spec = here.GetSpec(slot);
                brings = spec.Length > BatchAsyncEnumerator.AlongSegmentBytes && before.IndexOf(spec.Offset, spec.Length) < 0;
            }

            if (!brings)
            {
                return false;
            }

            (before, here) = (here, before);
        }

        return true;
    }

    /// <summary>The reader of the lane that reads <paramref name="rows"/>; null when they are no range of the pass.</summary>
    internal Range? Of(RowRange rows)
    {
        foreach (Range range in _ranges)
        {
            if (range.Rows.Start == rows.Start && range.Rows.End == rows.End)
            {
                return range;
            }
        }

        return null;
    }

    /// <summary>Calls off the reads on their way, waits for them, and gives back what no lane took.</summary>
    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _stopped = true;
        }

        try
        {
            await _ended.CancelAsync().ConfigureAwait(false);
            while (LastFlight() is { } flight)
            {
                await flight.Read.ConfigureAwait(false);
            }
        }
        finally
        {
            lock (_gate)
            {
                foreach (Held held in _held.Values)
                {
                    held.Owner?.Release();
                }

                _held.Clear();
                _ahead = 0;
                Settle();
            }

            _asked.Dispose();
            _ended.Dispose();
            _room?.Dispose();
            _lease.Dispose();
        }
    }

    /// <summary>A read still on its way, which leaves as it lands; null when none is.</summary>
    private Flight? LastFlight()
    {
        lock (_gate)
        {
            return _flights.Count > 0 ? _flights[^1] : null;
        }
    }

    /// <summary>The window of the plan that holds <paramref name="row"/>.</summary>
    private int SpanOf(long row)
    {
        int low = 0;
        int high = _plan.BoundaryCount - 2;
        while (low < high)
        {
            int middle = (low + high + 1) >>> 1;
            if (_plan.BoundaryAt(middle) <= row)
            {
                low = middle;
            }
            else
            {
                high = middle - 1;
            }
        }

        return low;
    }

    private void Begin(Range range)
    {
        range.Begun = true;
        _begun.Add(range);
    }

    /// <summary>
    /// The lane of <paramref name="range"/> comes to <paramref name="split"/>: its window is read, if it was not, whatever is
    /// read ahead, and its place goes to another.
    /// </summary>
    private void Enter(Range range, RowRange split)
    {
        lock (_gate)
        {
            if (!range.Begun && !range.Ended)
            {
                Begin(range);
            }

            // What the lane left behind without a window read of it, no split will ask for.
            while (range.Next < range.End && _plan.BoundaryAt(range.Next + 1) <= split.Start)
            {
                range.Next++;
            }

            while (!_stopped && range.Next < range.End && _plan.BoundaryAt(range.Next) < split.End)
            {
                Walk(range);
            }

            long entered = split.End;
            while (range.Ahead > 0 && range.Windows[^range.Ahead] is { } window && window.Rows.Start < split.End)
            {
                entered = Math.Max(entered, window.Rows.End);
                range.Ahead--;
                _ahead--;
            }

            Atomic.Write(ref range.Entered, entered);
            WalkAhead();
        }
    }

    /// <summary>
    /// Every split of <paramref name="range"/> before <paramref name="split"/> took its segments, <paramref name="delivered"/>
    /// of them handed to the consumer: the windows before it are let go.
    /// </summary>
    private void Past(Range range, RowRange split, long delivered)
    {
        lock (_gate)
        {
            int past = 0;
            while (past < range.Windows.Count && range.Windows[past].Rows.End <= split.Start)
            {
                past++;
            }

            LetGo(range, past);
            range.Oldest = range.Windows.Count > 0 ? range.Windows[0].Rows.End : 0;
            if (_forRows)
            {
                // As many splits as such a scan has in flight, in windows: those the first of them lies in and after it.
                int span = SpanOf(split.Start);
                long start = _plan.BoundaryAt(span);
                long size = SplitCursor.SubSize(_plan.BoundaryAt(span + 1) - start, _plan.MaxRows);
                long splits = (_plan.BoundaryAt(span + 1) - start + size - 1) / size;
                _reach = Math.Max(_reach, (((split.Start - start) / size) + ReadAheadPool.Reached(int.MaxValue, delivered) + splits - 1) / splits);
            }

            WalkAhead();
        }
    }

    /// <summary>The lane of <paramref name="range"/> reads no more of it.</summary>
    private void End(Range range)
    {
        lock (_gate)
        {
            if (range.Ended)
            {
                return;
            }

            range.Ended = true;
            range.Next = range.End;
            _begun.Remove(range);
            LetGo(range, range.Windows.Count);
            WalkAhead();
        }
    }

    /// <summary>Lets the first <paramref name="count"/> windows of <paramref name="range"/> go; under the lock.</summary>
    private void LetGo(Range range, int count)
    {
        for (int w = 0; w < count; w++)
        {
            LetGo(range.Windows[w]);
        }

        range.Windows.RemoveRange(0, count);
        _kept -= count;
        int entered = Math.Max(0, range.Ahead - range.Windows.Count);
        range.Ahead -= entered;
        _ahead -= entered;
    }

    /// <summary>Lets <paramref name="window"/> go, and what it alone needed; under the lock.</summary>
    private void LetGo(Window window)
    {
        foreach (Held held in window.Needs)
        {
            // One let go of for want of room is held no more: what is under its place was read again since.
            if (--held.Uses == 0 && (held.Owner is not null || held.Landing is not null))
            {
                _held.Remove((held.Offset, held.Length));
                held.Owner?.Release();
                held.Owner = null;
            }
        }

        window.Needs.Clear();
        _windows.Push(window);
    }

    /// <summary>Reads the windows the lanes come to next, while there is a place; under the lock.</summary>
    private void WalkAhead()
    {
        while (!_stopped && NextRange() is { } range && HasPlace())
        {
            Walk(range);
        }

        Settle();
    }

    /// <summary>
    /// Whether one more window may be read ahead: under the places, those past them taken from the pool. A source that answers
    /// at once, a cache or a local store, is read two windows ahead a lane: a copy its thread makes, which further ones gain
    /// nothing on and hold memory for.
    /// </summary>
    private bool HasPlace()
    {
        int ahead = _forRows ? _kept : _ahead;
        int places = _atOnce ? Math.Min(_places, BatchAsyncEnumerator.ReadAheadSplits * Math.Max(1, _begun.Count)) : _places;
        if (_forRows)
        {
            return ahead < Math.Min(places, _reach);
        }

        if (ahead < places)
        {
            return true;
        }

        if (!_atOnce && _borrowed < _borrowable && _pool!.TryTake())
        {
            _borrowed++;
            return true;
        }

        return false;
    }

    /// <summary>Gives the pool back what was taken past the windows now read ahead; under the lock.</summary>
    private void Settle()
    {
        int over = _borrowed - Math.Max(0, _ahead - _places);
        if (over > 0)
        {
            _borrowed -= over;
            _pool!.Give(over);
        }
    }

    /// <summary>The range whose next window a lane comes to first; null when every window was read. Under the lock.</summary>
    private Range? NextRange()
    {
        Range? next = null;
        int least = int.MaxValue;
        int left = _begun.Count == 0 ? 0 : int.MaxValue;
        foreach (Range range in _begun)
        {
            if (range.Next < range.End && range.Ahead < least)
            {
                least = range.Ahead;
                next = range;
            }

            left = Math.Min(left, range.Ahead + range.End - range.Next);
        }

        while (_queued < _ranges.Length && (_ranges[_queued].Begun || _ranges[_queued].Next == _ranges[_queued].End))
        {
            _queued++;
        }

        return _queued < _ranges.Length && (next is null || _ranges[_queued].Ahead + left < least) ? _ranges[_queued] : next;
    }

    /// <summary>
    /// Reads the next window of <paramref name="range"/>, what no other brings of it; a window with no live block, or none of
    /// the rows taken, is passed over. Under the lock.
    /// </summary>
    private void Walk(Range range)
    {
        int span = range.Next++;
        RowRange rows = new RowRange(_plan.BoundaryAt(span), _plan.BoundaryAt(span + 1)).Intersect(range.Rows);
        if (rows.IsEmpty || (_live is not null && !_live.AnyLive(rows)) || (_take is not null && !_take.Touches(rows)))
        {
            return;
        }

        Window window = _windows.TryPop(out Window? spare) ? spare : new Window();
        window.Rows = rows;
        Flight? flight = null;
        try
        {
            LayoutNode root = _tree.Root;
            _asked.VariantKeys = VariantKeys;
            _asked.ZoneKeys = ZoneKeys;
            LayoutReader reader = LayoutReaderTable.Require(in root);
            if (Granules is { } geometry)
            {
                _asked.Granules = range.Plans ??= new Indexes.GranulePlans(geometry, _file, take: null, _live, range.Rows);
                long size = SplitCursor.SubSize(rows.Length, _plan.MaxRows);
                for (RowRange run = LiveRun(rows, rows.Start, size); !run.IsEmpty; run = LiveRun(rows, run.End, size))
                {
                    reader.RegisterSegments(in root, run, in _mask, _asked);
                }
            }
            else
            {
                reader.RegisterSegments(in root, rows, in _mask, _asked);
            }

            VortexFile.FillFromTail(_file.Segments, _asked);
            for (int slot = 0; slot < _asked.Count; slot++)
            {
                if (_asked.IsFilled(slot))
                {
                    continue;
                }

                SegmentSpec spec = _asked.GetSpec(slot);
                if (!_held.TryGetValue((spec.Offset, spec.Length), out Held? held))
                {
                    flight ??= _landed.TryPop(out Flight? again) ? again : new Flight();
                    held = new Held(spec.Offset, spec.Length, flight.Requests.Add(in spec), flight.Landing);
                    flight.Brings.Add(held);
                    _held.Add((spec.Offset, spec.Length), held);
                }

                held.Uses++;
                window.Needs.Add(held);
            }
        }
        catch (Exception failure) when (failure is not OutOfMemoryException)
        {
            // A chunk whose layout does not hold: the lane that comes to it says so, once the rows before it are read.
            VortexTelemetry.LetGo(failure, "scan.read_ahead");
            _stopped = true;
            LetGo(window);
            if (flight is not null)
            {
                flight.Requests.Release();
                flight.Brings.Clear();
                _landed.Push(flight);
            }

            return;
        }
        finally
        {
            _asked.Release();
        }

        range.Windows.Add(window);
        range.Ahead++;
        _ahead++;
        _kept++;
        if (flight is not null)
        {
            flight.Requests.Account = _room?.Ahead ?? MemoryAccount.Kept;
            _flights.Add(flight);
            flight.Read = new ValueTask(ReadAsync(flight));
        }
    }

    /// <summary>
    /// The next splits of <paramref name="size"/> rows of the window <paramref name="rows"/>, from the split at
    /// <paramref name="from"/> on, that lie end to end and hold a live block each; empty when none is left.
    /// </summary>
    private RowRange LiveRun(RowRange rows, long from, long size)
    {
        if (_live is null)
        {
            return new RowRange(from, rows.End);
        }

        long start = from;
        while (start < rows.End && !_live.AnyLive(new RowRange(start, Math.Min(start + size, rows.End))))
        {
            start += size;
        }

        long end = start;
        while (end < rows.End && _live.AnyLive(new RowRange(end, Math.Min(end + size, rows.End))))
        {
            end += size;
        }

        return start >= rows.End ? RowRange.Empty : new RowRange(start, Math.Min(end, rows.End));
    }

    /// <summary>
    /// Reads what <paramref name="flight"/> brings, on a thread of the pool: a source that answers at once costs the lane that
    /// walked nothing.
    /// </summary>
    private async Task ReadAsync(Flight flight)
    {
        await Execution.Lanes.LeaveFromTask();
        bool read = false;
        bool refused = false;
        try
        {
            ValueTask reading = _file.Segments.ReadManyAsync(flight.Requests, _ended.Token);
            Volatile.Write(ref _atOnce, reading.IsCompleted);
            await reading.ConfigureAwait(false);
            read = true;
        }
        catch (VortexMemoryException failure) when (failure.Asked > 0)
        {
            // The lanes that wait for what it was to bring read it in the room they have.
            refused = true;
        }
        catch (Exception failure) when (failure is not OutOfMemoryException)
        {
            // The lanes that wait for what it was to bring read it themselves.
            VortexTelemetry.LetGo(failure, "scan.read_ahead");
        }
        finally
        {
            Land(flight, read, refused);
        }
    }

    /// <summary>
    /// Holds what <paramref name="flight"/> brought for the windows that need it, and wakes the lanes that wait for it: nothing
    /// when it did not read, and the reads go on when it was <paramref name="refused"/> its room.
    /// </summary>
    private void Land(Flight flight, bool read, bool refused)
    {
        TaskCompletionSource landing = flight.Landing;
        lock (_gate)
        {
            int hits = flight.Requests.CacheHits;
            foreach (Held held in flight.Brings)
            {
                held.Landing = null;
                if (held.Uses == 0)
                {
                    continue;
                }

                if (read)
                {
                    held.Owner = flight.Requests.GetOwner(held.Slot).Retain();
                    held.View = flight.Requests.GetBuffer(held.Slot);
                    held.Hit = hits-- > 0;
                }
                else
                {
                    _held.Remove((held.Offset, held.Length));
                }
            }

            _stopped |= !read && !refused;
            _places = read ? Math.Min(_most, _places + 1) : _places / 2;
            flight.Requests.Release();
            flight.Brings.Clear();
            flight.Landing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _flights.Remove(flight);
            _landed.Push(flight);
        }

        landing.SetResult();
    }

    /// <summary>
    /// Fills the empty slots of <paramref name="requests"/> with what is held.
    /// </summary>
    /// <param name="range">The range whose lane asks.</param>
    /// <param name="requests">What a lane asks for.</param>
    /// <param name="missing">Whether a slot is left that nothing brings, for the lane to read.</param>
    /// <returns>The landing of a read that brings one of the others; null when none is on its way.</returns>
    private TaskCompletionSource? Take(Range range, SegmentRequestSet requests, out bool missing)
    {
        missing = false;
        TaskCompletionSource? landing = null;
        lock (_gate)
        {
            if (_disposed)
            {
                throw new OperationCanceledException("The scan ended before the split was read.");
            }

            for (int slot = 0; slot < requests.Count; slot++)
            {
                if (requests.IsFilled(slot))
                {
                    continue;
                }

                SegmentSpec spec = requests.GetSpec(slot);
                Held? held = _held.GetValueOrDefault((spec.Offset, spec.Length)) ?? (Granules is null ? null : Holding(range, in spec));
                if (held is null)
                {
                    missing = true;
                }
                else if (held.Owner is { } owner)
                {
                    VortexBuffer view = held.Length == spec.Length
                        ? held.View
                        : VortexBuffer.FromPinned(held.View.Span.Slice((int)(spec.Offset - held.Offset), (int)spec.Length), spec.AlignmentExponent);
                    requests.SetSharedResult(slot, owner, view);
                    if (held.Hit)
                    {
                        held.Hit = false;
                        requests.NoteCacheHit();
                    }
                }
                else
                {
                    landing ??= held.Landing;
                }
            }
        }

        return landing;
    }

    /// <summary>
    /// What holds <paramref name="spec"/>, the granules of a split, among what the windows the lane of <paramref name="range"/>
    /// came to need: the granules of the run of splits it lies in, or their chunk whole; null when none does. Under the lock.
    /// </summary>
    private static Held? Holding(Range range, in SegmentSpec spec)
    {
        for (int w = range.Windows.Count - range.Ahead - 1; w >= 0; w--)
        {
            foreach (Held held in range.Windows[w].Needs)
            {
                if ((held.Owner is not null || held.Landing is not null)
                    && held.Offset <= spec.Offset && spec.Offset + spec.Length <= held.Offset + held.Length)
                {
                    return held;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// A range of rows one lane reads: the reader its scan asks for its segments, which it tells the splits it comes to.
    /// </summary>
    internal sealed class Range : ISegmentReader
    {
        private readonly SegmentsAhead _pass;

        internal Range(SegmentsAhead pass, RowRange rows, int first, int end)
        {
            _pass = pass;
            Rows = rows;
            Next = first;
            End = end;
        }

        internal RowRange Rows { get; }

        /// <summary>The next window to read, and the one past the last.</summary>
        internal int Next { get; set; }

        internal int End { get; }

        internal bool Begun { get; set; }

        internal bool Ended { get; set; }

        /// <summary>The windows read and not let go, oldest first, the last <see cref="Ahead"/> of them those the lane did not come to.</summary>
        internal List<Window> Windows { get; } = [];

        internal int Ahead { get; set; }

        /// <summary>How the range's windows ask for their granules, as its lane plans its splits'; made at the first.</summary>
        internal Indexes.GranulePlans? Plans { get; set; }

        // Where the last window the lane came to ends, and the oldest one held: a split between the two changes neither.
        internal long Entered;
        internal long Oldest;

        /// <summary>What reads the segments no window holds.</summary>
        internal ISegmentReader File => _pass._file.Segments;

        /// <summary>The reads the range's are among.</summary>
        internal SegmentsAhead Pass => _pass;

        /// <summary>Whether the reads are the scan's own, which end with it, rather than those of a pass.</summary>
        internal bool Alone => _pass._ranges.Length == 1;

        /// <summary>The lane is about to ask for the segments of <paramref name="split"/>.</summary>
        internal void Enter(RowRange split)
        {
            if (split.End > Atomic.Read(ref Entered))
            {
                _pass.Enter(this, split);
            }
        }

        /// <summary>
        /// The splits before <paramref name="split"/> took their segments, <paramref name="delivered"/> of them handed to the
        /// scan's consumer; on the consumer's flow.
        /// </summary>
        internal void Past(RowRange split, long delivered)
        {
            if (Oldest == 0 || split.Start >= Oldest || (_pass._forRows && _pass._reach < _pass._most))
            {
                _pass.Past(this, split, delivered);
            }
        }

        public ValueTask<long> GetLengthAsync(CancellationToken cancellationToken) => File.GetLengthAsync(cancellationToken);

        public ValueTask<SegmentOwner> ReadAsync(SegmentSpec spec, CancellationToken cancellationToken) => File.ReadAsync(spec, cancellationToken);

        public ValueTask<SegmentOwner> ReadRangeAsync(long offset, int length, int alignment, CancellationToken cancellationToken) =>
            File.ReadRangeAsync(offset, length, alignment, cancellationToken);

        public bool ReadsInPlace => File.ReadsInPlace;

        public int TailReadSize => File.TailReadSize;

        public bool CostsNoRoundTrip => File.CostsNoRoundTrip;

        public ValueTask ReadManyAsync(SegmentRequestSet requests, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(requests);
            if (requests.IsPopulated)
            {
                return default;
            }

            if (_pass.Take(this, requests, out bool missing) is { } landing)
            {
                return LandedAsync(requests, landing, cancellationToken);
            }

            if (missing)
            {
                return File.ReadManyAsync(requests, cancellationToken);
            }

            requests.Complete();
            return default;
        }

        /// <summary>Waits for the reads that bring what <paramref name="requests"/> asks for, then reads what none brought.</summary>
        private async ValueTask LandedAsync(SegmentRequestSet requests, TaskCompletionSource? landing, CancellationToken cancellationToken)
        {
            bool missing = false;
            try
            {
                while (landing is not null)
                {
                    await Execution.HeldLane.AwaitAsync(new ValueTask(landing.Task.WaitAsync(cancellationToken))).ConfigureAwait(false);
                    landing = _pass.Take(this, requests, out missing);
                }
            }
            catch
            {
                requests.AbandonPending();
                throw;
            }

            if (missing)
            {
                await File.ReadManyAsync(requests, cancellationToken).ConfigureAwait(false);
                return;
            }

            requests.Complete();
        }

        /// <summary>The lane reads no more of the range; a scan that reads ahead for itself alone ends its reads.</summary>
        public ValueTask DisposeAsync()
        {
            if (Alone)
            {
                return _pass.DisposeAsync();
            }

            _pass.End(this);
            return default;
        }
    }

    /// <summary>The rows between two boundaries of the plan, and the segments their splits ask for.</summary>
    internal sealed class Window
    {
        internal RowRange Rows;
        internal readonly List<Held> Needs = [];
    }

    /// <summary>A segment on its way or held, for as long as a window needs it.</summary>
    internal sealed class Held(ulong offset, uint length, int slot, TaskCompletionSource landing)
    {
        internal readonly ulong Offset = offset;
        internal readonly uint Length = length;
        internal readonly int Slot = slot;

        /// <summary>The landing of the read that brings it; null once it landed.</summary>
        internal TaskCompletionSource? Landing = landing;

        /// <summary>The windows that need it.</summary>
        internal int Uses;

        internal SegmentOwner? Owner;
        internal VortexBuffer View;

        /// <summary>Whether a cache served it, which the first lane that takes it counts.</summary>
        internal bool Hit;
    }

    /// <summary>One read, used again once it landed.</summary>
    private sealed class Flight
    {
        internal readonly SegmentRequestSet Requests = new SegmentRequestSet();
        internal readonly List<Held> Brings = [];
        internal TaskCompletionSource Landing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>The read, awaited once at most: by the end of the pass, when it is still on its way.</summary>
        internal ValueTask Read;
    }
}
