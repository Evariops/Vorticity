using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Arrays;
using Vorticity.Arrays.Decoders.Canonical;
using Vorticity.Buffers;
using Vorticity.Compute;
using Vorticity.Indexes;
using Vorticity.Keys;
using Vorticity.Layouts;
using Vorticity.Paging;

namespace Vorticity.Scanning;

/// <summary>A scan whose batches come in the key order of one column.</summary>
/// <remarks>
/// <para>
/// A key cursor drives the scan instead of the split planner. It walks one window of entries -- the
/// batch size -- inside the slices the filter's conjuncts on the key column allow, skips the entries
/// whose block the mask has pruned, and hands the window's rows to the take push-down as a
/// selection; the splits the window touches are read and concatenated in file order, the filter runs
/// on that, and the survivors are gathered in the window's key order. Only one window is ever held,
/// so reordering never buffers the whole result and a consumer that stops enumerating never reads
/// past its stop.
/// </para>
/// <para>
/// The scan's degree applies within a window, whose splits are independent: they are cut into as
/// many contiguous groups as there are lanes, and each lane's root is referenced rather than copied
/// into the scan's context. Windows themselves stay sequential. What this costs depends on how well
/// key order correlates with file order -- on a sorted column a window is a contiguous read, while
/// over an uncorrelated column a window of n entries can touch n splits -- and the metrics sink
/// counts the windows and the splits they touched so a caller can tell which case it is in.
/// </para>
/// <para>
/// A window the memory has no room for beside what the other questions hold is read again, once there is: whole, or a half of
/// it at a time when there will never be as much, the rows after them its next batches.
/// </para>
/// <para>
/// The rows of a sorted column lie in its order already: its walk takes a few windows, then reads the rows left as a scan in
/// file order reads them, or from the last split when it descends (<see cref="InRowOrder"/>).
/// </para>
/// <para>
/// A batch is the enumerator's, valid until the next <c>MoveNextAsync</c>, which disposes it and binds
/// the next window into the same object.
/// </para>
/// </remarks>
internal sealed class KeyOrderedBatches : IAsyncEnumerable<RecordBatch>
{
    private readonly BatchAsyncEnumerable _scan;
    private readonly VortexExpr? _filter;

    /// <summary>Holds what the filter is worth preparing once rather than once per batch.</summary>
    private readonly FilterEvaluator? _evaluator;
    private readonly string _path;
    private readonly string[]? _composite;
    private readonly bool _descending;
    private readonly bool _prune;
    private readonly bool _indexes;
    private readonly int _window;
    private readonly IAsyncEnumerable<RecordBatch>? _nulls;

    /// <param name="scan">The compiled scan, whose projections, plan and sink this one reads under.</param>
    /// <param name="filter">The predicate, or null.</param>
    /// <param name="path">The key column, or a composite key's first.</param>
    /// <param name="composite">A composite key's columns in key order, or null for one column.</param>
    /// <param name="descending">Whether the order is reversed.</param>
    /// <param name="prune">Whether the mask of live blocks skips entries.</param>
    /// <param name="indexes">Whether the index directory may serve.</param>
    /// <param name="window">The entries a window walks: the batch size.</param>
    /// <param name="nulls">The rows whose key is null, delivered after the walk; null when there can be none.</param>
    internal KeyOrderedBatches(
        BatchAsyncEnumerable scan,
        VortexExpr? filter,
        string path,
        string[]? composite,
        bool descending,
        bool prune,
        bool indexes,
        int window,
        IAsyncEnumerable<RecordBatch>? nulls)
    {
        _scan = scan;
        _filter = filter;
        _evaluator = filter is null ? null : new FilterEvaluator(filter);
        _path = path;
        _composite = composite;
        _descending = descending;
        _prune = prune;
        _indexes = indexes;
        _window = Math.Max(window, 1);
        _nulls = nulls;
    }

    /// <summary>The rows the walk leaves out whatever the filter says, or null for none.</summary>
    internal IRowExclusion? Excluded { get; init; }

    /// <summary>
    /// A scan of a range of rows whose order is the walk's, in the blocks a mask leaves, from the segments the walk holds and in its work:
    /// what the walk of a sorted column goes on as once it has taken <see cref="WindowsFirst"/> windows. Null for a walk that
    /// keeps to its windows.
    /// </summary>
    internal Func<RowRange, BlockMask?, ScanSegments, Work, IAsyncEnumerable<RecordBatch>>? InRowOrder { get; init; }

    /// <summary>
    /// The windows a walk of a sorted column takes one after another before the rows left are read as a scan in file order
    /// reads them, on every lane and ahead of its consumer: one that stops at its first rows reads little past them.
    /// </summary>
    private const int WindowsFirst = 8;

    public IAsyncEnumerator<RecordBatch> GetAsyncEnumerator(CancellationToken cancellationToken = default) =>
        new Enumerator(this, cancellationToken);

    /// <summary>
    /// The distinct rows of <paramref name="window"/> in file order into <paramref name="sorted"/>, and each row's place
    /// among them, in the window's order, into <paramref name="at"/>: their count. A source holds a row once; a lying one
    /// may not, and the take collapses duplicates.
    /// </summary>
    /// <remarks>
    /// A window already in file order, a sorted column's read ascending, is copied. Any other is sorted once with each
    /// row's position packed below it, which gives both the order and each position's place; a binary search of the
    /// sorted rows for each of the window's rows took log2 of the window's scattered reads a row.
    /// </remarks>
    internal static int InFileOrder(ReadOnlySpan<long> window, Span<long> sorted, Span<int> at)
    {
        int count = window.Length;
        bool ascending = true;
        long largest = count == 0 ? 0 : window[0];
        for (int i = 1; i < count; i++)
        {
            ascending &= window[i] > window[i - 1];
            largest = Math.Max(largest, window[i]);
        }

        if (ascending)
        {
            window.CopyTo(sorted);
            for (int i = 0; i < count; i++)
            {
                at[i] = i;
            }

            return count;
        }

        int bits = 32 - System.Numerics.BitOperations.LeadingZeroCount((uint)Math.Max(count - 1, 1));
        if (largest > long.MaxValue >> bits)
        {
            return InFileOrderSearched(window, sorted, at);
        }

        for (int i = 0; i < count; i++)
        {
            sorted[i] = (window[i] << bits) | (long)i;
        }

        SpanSort.Sort(sorted);
        long positions = (1L << bits) - 1;
        int distinct = 0;
        for (int j = 0; j < count; j++)
        {
            // Read before the write: the distinct rows are written over the packed ones at or before this one.
            long packed = sorted[j];
            long row = packed >> bits;
            if (distinct == 0 || row != sorted[distinct - 1])
            {
                sorted[distinct++] = row;
            }

            at[(int)(packed & positions)] = distinct - 1;
        }

        return distinct;
    }

    /// <summary><see cref="InFileOrder"/> for rows too large to pack a position below: sorted alone, each row searched for.</summary>
    private static int InFileOrderSearched(ReadOnlySpan<long> window, Span<long> sorted, Span<int> at)
    {
        window.CopyTo(sorted);
        SpanSort.Sort(sorted);
        int distinct = 1;
        for (int i = 1; i < sorted.Length; i++)
        {
            if (sorted[i] != sorted[distinct - 1])
            {
                sorted[distinct++] = sorted[i];
            }
        }

        ReadOnlySpan<long> rows = sorted[..distinct];
        for (int i = 0; i < window.Length; i++)
        {
            at[i] = IndexOf(rows, window[i]);
        }

        return distinct;
    }

    /// <summary>
    /// The position of a row the sorted rows hold. Written out: the span overload that takes a
    /// value binds to <c>IComparable&lt;long&gt;</c> and boxes it.
    /// </summary>
    private static int IndexOf(ReadOnlySpan<long> rows, long row)
    {
        int low = 0;
        int high = rows.Length - 1;
        while (low < high)
        {
            int mid = (int)(((uint)low + (uint)high) >> 1);
            if (rows[mid] < row)
            {
                low = mid + 1;
            }
            else
            {
                high = mid;
            }
        }

        return low;
    }

    private sealed class Enumerator : IAsyncEnumerator<RecordBatch>
    {
        private readonly KeyOrderedBatches _owner;
        private readonly BatchAsyncEnumerable _scan;
        private readonly FieldMask _read;
        private readonly FieldMask _keep;
        private readonly CancellationToken _token;
        private readonly ScanContext _context;
        private readonly ScanContext[]? _lanes;
        private readonly GroupWaiter[]? _waiters;

        // Each lane's decode of a window's group, awaited once a window, and each group's root, kept from one window to the next.
        private readonly Execution.Begun<int>[] _groups = [];
        private readonly int[] _roots = [];
        private readonly ScanSegments _held;
        private readonly RetainedChunks _retained;
        private readonly Block<long> _rows;
        private readonly Block<long> _sorted;

        // Each of the window's rows', in the window's order, place among its distinct rows in file order (Plan): what lays the
        // decoded rows back out in key order (Arrange).
        private readonly Block<int> _at;
        private readonly RowSelection _selection;
        private readonly List<RowRange> _splits = [];
        private KeySource? _source;
        private List<(long Low, long High)> _slices = [];
        private BlockMask? _live;
        private int _slice;
        private long _left;
        private long _first;
        private bool _positioned;
        private bool _started;

        // Over a sorted column, whose entries are its rows: the row the walk takes next, and the windows it has taken.
        private long _next;
        private int _windows;
        private bool _disposed;

        // Where the walk's blocks are counted: in its question's work, or in its own, which ends once it is disposed.
        private readonly WorkOwner? _owned;
        private readonly Room _room;
        private Work.Visit _away;

        // The rows of the last window left for the next batches, the first of the window's rows.
        private int _over;

        // The window's batch, current while `_hasCurrent`, and once released kept for the next
        // window to bind again, as the scan underneath keeps its own.
        private RecordBatch? _current;
        private bool _hasCurrent;
        private IAsyncEnumerator<RecordBatch>? _tail;

        // The rows left of a sorted column, read as a scan in file order reads them, before the tail.
        private IAsyncEnumerator<RecordBatch>? _rest;

        internal Enumerator(KeyOrderedBatches owner, CancellationToken token)
        {
            _owner = owner;
            _scan = owner._scan;
            _read = _scan.ReadProjection.RootMask;
            _keep = _scan.Projection.RootMask;
            _token = token;
            _owned = _scan.Work is null ? new WorkOwner(QueryMemoryBudget.Start(_scan.File.Session)) : null;
            _room = (_scan.Work ?? _owned!.Work).OpenRoom();

            // What the windows read and decode is held across them, and shared with the key source
            // that walks the same column: a window of a sorted key is the next window of the same
            // chunk, and the source's zones are windows of it too.
            _held = new ScanSegments(Math.Max(_scan.Degree, 1));
            _retained = RetainedChunks.Create((_read.IsAll ? _scan.Tree.Root.ChildCount : _read.NamedFieldCount) + 1, Math.Max(_scan.Degree, 1));

            // The contexts from the process's pool, given back recycled, as a terminal scan's are: made new a key-ordered
            // read and a lane, each its arenas and buffers.
            _context = Lent();
            _context.ShareRetained(_retained);

            // Blocks of the pool rather than arrays of the scan's own: a window is the batch size, and two
            // arrays of that many longs would be the large object heap's from a modest block size up.
            _rows = Blocks.Rent<long>(owner._window);
            _sorted = Blocks.Rent<long>(owner._window);
            _at = Blocks.Rent<int>(owner._window);

            // The window's rows, sorted, deduplicated and bounded by `Plan` and `CollectAsync`:
            // one selection per scan, refilled per window.
            _selection = RowSelection.Over(_sorted);
            if (_scan.Degree > 1)
            {
                _lanes = new ScanContext[_scan.Degree];
                _waiters = new GroupWaiter[_scan.Degree];
                _groups = new Execution.Begun<int>[_scan.Degree];
                _roots = new int[_scan.Degree];
                for (int i = 0; i < _lanes.Length; i++)
                {
                    _lanes[i] = Lent();
                    _lanes[i].ShareRetained(_retained);
                    _waiters[i] = new GroupWaiter(_scan.File.Session.Lanes);
                }
            }
        }

        /// <summary>A context of the process's pool bound to the scan's file, counting into its metrics.</summary>
        private ScanContext Lent()
        {
            ScanContext context = ScanContexts.Shared.Rent(_scan.File, _room.Account);
            context.Metrics = _scan.Metrics;
            return context;
        }

        public RecordBatch Current =>
            _rest is not null ? _rest.Current : _tail is not null ? _tail.Current : _hasCurrent ? _current! : ScanThrow.NoCurrentBatch<RecordBatch>();

        public async ValueTask<bool> MoveNextAsync()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _away.Dispose();
            _away = default;
            bool more = await MoveAsync().ConfigureAwait(false);
            _away = _owned?.Work.AtCaller() ?? default;
            return more;
        }

        private async ValueTask<bool> MoveAsync()
        {
            Release();
            if (_tail is not null)
            {
                return await _tail.MoveNextAsync().ConfigureAwait(false);
            }

            if (_rest is not null)
            {
                return await MoveInRowOrderAsync().ConfigureAwait(false);
            }

            if (!_started)
            {
                await StartAsync().ConfigureAwait(false);
                _started = true;
            }

            while (true)
            {
                _token.ThrowIfCancellationRequested();
                if (GoesOnInRowOrder())
                {
                    return await MoveInRowOrderAsync().ConfigureAwait(false);
                }

                // Everything the window reads, its key source's zones included, is numbered from
                // here: once the window is executed, what nothing from here on used is released.
                _first = _held.NextTicket();
                int count = _over > 0 ? _over : await CollectAsync().ConfigureAwait(false);
                if (count == 0)
                {
                    return await MoveInTailAsync().ConfigureAwait(false);
                }

                try
                {
                    (int root, long first) = await FitAsync(count).ConfigureAwait(false);
                    _held.Release(_first);
                    _retained.Release(_first);
                    if (_context.Canonical.GetNode(root).Length > 0)
                    {
                        if (_current is { } spare)
                        {
                            spare.Rebind(_context, root, first);
                        }
                        else
                        {
                            _current = new RecordBatch(_context, root, first);
                        }

                        _hasCurrent = true;
                        _scan.Metrics?.AddBatch(_current.RowCount);
                        return true;
                    }
                }
                catch
                {
                    Release();
                    throw;
                }

                // A window the filter emptied produces no batch, as a filtered scan's split does not.
                Release();
            }
        }

        /// <summary>The walk is done; the rows no source holds come last (<see cref="ScanBuilder.InKeyOrder(string, bool)"/>).</summary>
        private async ValueTask<bool> MoveInTailAsync()
        {
            if (_owner._nulls is null)
            {
                return false;
            }

            // A scan of its own, which finds nothing of the walk's in its way.
            LetGo();
            _tail = _owner._nulls.GetAsyncEnumerator(_token);
            return await _tail.MoveNextAsync().ConfigureAwait(false);
        }

        /// <summary>
        /// Whether the walk goes on as a scan of the rows left, which it then starts: one of a sorted column, that has taken its
        /// first windows and has as many left at least, all in its last slice.
        /// </summary>
        private bool GoesOnInRowOrder()
        {
            if (_windows < WindowsFirst || _over > 0 || !_positioned || _slice != _slices.Count - 1 || _left < (long)WindowsFirst * _owner._window
                || _owner.InRowOrder is not { } scan || !TellsRows)
            {
                return false;
            }

            RowRange left = _owner._descending ? new RowRange(_next + 1 - _left, _next + 1) : new RowRange(_next, _next + _left);
            _rest = scan(left, _live, _held, _room.Work).GetAsyncEnumerator(_token);
            return true;
        }

        private async ValueTask<bool> MoveInRowOrderAsync()
        {
            if (await _rest!.MoveNextAsync().ConfigureAwait(false))
            {
                return true;
            }

            await _rest.DisposeAsync().ConfigureAwait(false);
            _rest = null;
            _slice = _slices.Count;
            _positioned = false;
            return await MoveInTailAsync().ConfigureAwait(false);
        }

        /// <summary>
        /// Whether the walk's rows are told by its ranks, the source left where it is: a sorted column's entries are its rows, and
        /// their keys are the scan's to read when it delivers them. Not when the reads check what the file states of the keys.
        /// </summary>
        private bool TellsRows => _source is SortedColumnWalker && !_scan.File.ReadOptions.VerifyStatistics;

        public async ValueTask DisposeAsync()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _away.Dispose();
            _away = default;
            Release();
            if (_rest is not null)
            {
                await _rest.DisposeAsync().ConfigureAwait(false);
            }

            if (_tail is not null)
            {
                await _tail.DisposeAsync().ConfigureAwait(false);
            }

            // The source and the contexts before what they share: each gives up its claims first.
            if (_source is not null)
            {
                await _source.DisposeAsync().ConfigureAwait(false);
            }

            ScanContexts.Shared.Return(_context);
            if (_lanes is not null)
            {
                foreach (ScanContext lane in _lanes)
                {
                    ScanContexts.Shared.Return(lane);
                }
            }

            _held.Dispose();
            _retained.Dispose();
            Blocks.Return(_rows);
            Blocks.Return(_sorted);
            Blocks.Return(_at);

            // Last: what the walk's blocks still hold goes back to its budget; a batch the caller keeps is the caller's.
            _room.Dispose();
            _owned?.Dispose();
        }

        /// <summary>Drops the current batch and everything the lanes decoded for it.</summary>
        private void Release()
        {
            RecordBatch? batch = _hasCurrent ? _current : null;
            _hasCurrent = false;
            batch?.Dispose();
            _context.ResetBatch();

            if (_lanes is not null)
            {
                foreach (ScanContext lane in _lanes)
                {
                    lane.ResetBatch();
                }
            }
        }

        private async ValueTask StartAsync()
        {
            VortexFile file = _scan.File;

            // The pruning first: a filter on the key column reads its zone map, which the key
            // source then takes as read rather than reading again.
            ZonePruningPlan.PruningPlan pruning = default;
            if (_owner._prune && _owner._filter is not null)
            {
                pruning = await ZonePruningPlan
                    .PlanAsync(file, _scan.Tree, _owner._filter, _token, steps: null, _scan.Metrics, _owner._indexes)
                    .ConfigureAwait(false);
                _live = pruning.Live;

                // The walk passes the rows of a dead block without taking one, a seek over them on a sorted column and an
                // entry at a time over runs, so the blocks are counted here, once, as the plan counts them.
                if (_live is { } live && _scan.Metrics is { } metrics)
                {
                    metrics.AddBlocksPruned(live.BlockCount - live.LiveCount);
                }
            }

            KeySource source;
            if (_owner._composite is { } composite)
            {
                // The tuple's own sorted run. The filter names columns, not tuples, so it does not
                // narrow the walk: it prunes and filters as it does for one column.
                (SortedRunsSource? runs, string? reason) = _owner._indexes
                    ? await SortedRunsSource.OpenCompositeAsync(file, composite, _token).ConfigureAwait(false)
                    : (null, "the scan was asked not to use indexes");
                _source = source = runs ?? throw new VortexUnsupportedException(
                    IndexKinds.SortedRuns,
                    ComponentKind.Index,
                    $"A key-ordered read of ({string.Join(", ", composite)}) needs the composite key's sorted runs " +
                    $"(IndexPolicy.ForKey): {reason}.");
                _slices = await ExactCover.RangeAsync(null, source, _owner._path, _token).ConfigureAwait(false);
            }
            else
            {
                (KeySource? opened, _) = await KeyCursorBuilder
                    .OpenSourceAsync(file, _owner._path, _owner._indexes, _token, pruning.Zones?.Column(_owner._path), _scan.Metrics)
                    .ConfigureAwait(false);
                _source = source = opened ?? throw new VortexUnsupportedException(
                    IndexKinds.SortedRuns,
                    ComponentKind.Index,
                    $"InKeyOrder(\"{_owner._path}\") needs a key source: the column is neither stated sorted " +
                    "nor indexed with IndexPolicy.SortedRuns, and ordering an unindexed column would mean " +
                    "holding the whole column in memory. The first rows of the order need none: a Select and its Take.");
                source.Share(_held, _retained);
                _slices = await ExactCover.RangeAsync(_owner._filter, source, _owner._path, _token).ConfigureAwait(false);
            }

            if (_owner._descending)
            {
                _slices.Reverse();
            }

            // The windows read the plan's live rows one after another.
            file.AnticipateReads(_scan.Plan.ShareOf(file.RowCount, _live, null));
        }

        /// <summary>The next window's rows, in key order; zero at the end.</summary>
        private async ValueTask<int> CollectAsync()
        {
            KeySource source = _source!;
            bool descending = _owner._descending;
            long rowCount = _scan.File.RowCount;
            int count = 0;
            _windows++;
            while (TellsRows && count < _owner._window && _slice < _slices.Count)
            {
                if (!_positioned)
                {
                    (long low, long high) = _slices[_slice];
                    _left = high - low;
                    _next = ((SortedColumnWalker)source).FirstRow + (descending ? high - 1 : low);
                    _positioned = true;
                }

                _next = TakeRows(_next, rowCount, descending, ref count);
                if (_left == 0)
                {
                    _positioned = false;
                    _slice++;
                }
            }

            while (count < _owner._window)
            {
                if (!_positioned)
                {
                    if (_slice >= _slices.Count)
                    {
                        break;
                    }

                    (long low, long high) = _slices[_slice];
                    _left = high - low;
                    _positioned = await source
                        .SeekRankAsync(descending ? high - 1 : low, _token)
                        .ConfigureAwait(false);
                    if (!_positioned)
                    {
                        _slice++;
                        continue;
                    }
                }

                long row = source.Row;
                if ((ulong)row >= (ulong)rowCount)
                {
                    throw new VortexFormatException(
                        $"The key source of '{_owner._path}' names row {row} of a {rowCount}-row file.");
                }

                if (source is SortedColumnWalker sorted)
                {
                    // A sorted column's entries are its rows: the slice's rows are counted out rather than stepped to, which
                    // loaded the key's zone at every step, and the walk is put on the row after them once.
                    long next = TakeRows(row, rowCount, descending, ref count);
                    if (_left == 0)
                    {
                        _positioned = false;
                        _slice++;
                        continue;
                    }

                    _positioned = await source.SeekRankAsync(next - sorted.FirstRow, _token).ConfigureAwait(false);
                    if (!_positioned)
                    {
                        _slice++;
                    }

                    continue;
                }

                bool live = _live is null || _live.IsLive((int)(row / _live.BlockRows));
                if (live && (_owner.Excluded is not { } excluded || !excluded.Excludes(row)))
                {
                    _rows[count++] = row;
                }

                if (--_left == 0)
                {
                    _positioned = false;
                    _slice++;
                    continue;
                }

                _positioned = descending
                    ? await source.PreviousAsync(_token).ConfigureAwait(false)
                    : await source.NextAsync(_token).ConfigureAwait(false);
                if (!_positioned)
                {
                    _slice++;
                }
            }

            return count;
        }

        /// <summary>
        /// Takes a sorted column's rows of the slice from <paramref name="row"/> on, its entries being its rows, until the
        /// window or the slice is full (<see cref="_left"/> 0 then): a run of a live block's rows at a time, each block the
        /// mask has pruned passed in one step to the next live block's first row (its last, descending), the rows the
        /// exclusion names passed over. The row after the last one passed.
        /// </summary>
        private long TakeRows(long row, long rowCount, bool descending, ref int count)
        {
            int window = _owner._window;
            IRowExclusion? excluded = _owner.Excluded;
            long step = descending ? -1 : 1;
            Span<long> rows = _rows.AsSpan();
            while (count < window && _left > 0)
            {
                long run = Math.Min(_left, window - count);
                if (_live is { } live)
                {
                    int block = (int)(row / live.BlockRows);
                    if (!live.IsLive(block))
                    {
                        // A landing past the slice ends it. One past the file's rows short of the slice's end names rows the
                        // file does not have, which a slice read row by row refuses below.
                        long past = PastDead(live, row, descending);
                        long skipped = descending ? row - past : past - row;
                        if (skipped >= _left)
                        {
                            _left = 0;
                            return past;
                        }

                        if ((ulong)past >= (ulong)rowCount)
                        {
                            throw new VortexFormatException(
                                $"The key source of '{_owner._path}' names {_left - skipped} rows past the end of a {rowCount}-row file.");
                        }

                        _left -= skipped;
                        row = past;
                        continue;
                    }

                    long blockStart = (long)block * live.BlockRows;
                    run = Math.Min(run, descending ? row - blockStart + 1 : blockStart + live.BlockRows - row);
                }

                long last = row + (step * (run - 1));
                if ((ulong)row >= (ulong)rowCount || (ulong)last >= (ulong)rowCount)
                {
                    throw new VortexFormatException(
                        $"The key source of '{_owner._path}' names row {Math.Max(row, last)} of a {rowCount}-row file.");
                }

                for (long k = 0, at = row; k < run; k++, at += step)
                {
                    if (excluded is null || !excluded.Excludes(at))
                    {
                        rows[count++] = at;
                    }
                }

                _left -= run;
                row += step * run;
            }

            return row;
        }

        /// <summary>
        /// The row a walk lands on past the dead block <paramref name="row"/> lies in: the first row of the next live block,
        /// or the last row of the one before descending; the file's row count, or -1, when no block is live that way.
        /// </summary>
        private static long PastDead(BlockMask live, long row, bool descending)
        {
            int block = (int)(row / live.BlockRows);
            if (descending)
            {
                int previous = live.PreviousLive(block - 1);
                return previous < 0 ? -1 : ((previous + 1) * live.BlockRows) - 1;
            }

            int next = live.NextLive(block + 1);
            return next >= live.BlockCount ? live.RowCount : next * live.BlockRows;
        }

        /// <summary>
        /// Executes the window's first <paramref name="count"/> rows (<see cref="ExecuteAsync"/>): again, once there is room for
        /// all they lacked, when the memory is short; the first half of them, as many times as it must, when it will never have
        /// that much, those after them left for the next batches (<see cref="_over"/>).
        /// </summary>
        /// <exception cref="VortexMemoryException">The memory will never have the room for one row, or for a block of the file it is read from.</exception>
        private async ValueTask<(int Root, long First)> FitAsync(int count)
        {
            int rows = count;
            while (true)
            {
                if (!await _room.FitAsync(_token).ConfigureAwait(false))
                {
                    if (rows <= 1)
                    {
                        throw _room.TooMuch();
                    }

                    rows /= 2;
                    _room.Smaller();
                    continue;
                }

                try
                {
                    (int Root, long First) window = await ExecuteAsync(rows).ConfigureAwait(false);
                    _over = count - rows;
                    _rows.AsSpan(rows, _over).CopyTo(_rows.AsSpan());
                    _room.Settle();
                    return window;
                }
                catch (VortexMemoryException refused) when (refused.Asked > 0 && _room.IsRefused)
                {
                    // Nothing is held while it waits: what the windows before left is read again.
                    LetGo();
                }
            }
        }

        /// <summary>Lets go of all that is held of the file, no batch being built.</summary>
        private void LetGo()
        {
            Release();
            _context.LetKeptGo();
            foreach (ScanContext lane in _lanes ?? [])
            {
                lane.LetKeptGo();
            }

            _held.Forget(-1);
            _retained.Forget();
        }

        /// <summary>
        /// Reads the window's rows, filters them, and lays them out in key order; the root, and the
        /// smallest file row the batch was read from.
        /// </summary>
        private async ValueTask<(int Root, long First)> ExecuteAsync(int count)
        {
            int distinct = Plan(count);
            _selection.Reset(distinct);
            int root = await DecodeAsync(_selection).ConfigureAwait(false);
            NoteDecoded(distinct);
            return (Arrange(root, count, distinct), _sorted[0]);
        }

        /// <summary>
        /// Counts the blocks the window's rows lie in as decoded. A block two windows reach is
        /// decoded twice and counted twice: what a key order costs over file order.
        /// </summary>
        private void NoteDecoded(int distinct)
        {
            if (_scan.Metrics is not { } metrics)
            {
                return;
            }

            long blockRows = Math.Max(_live?.BlockRows ?? SplitPlan.NaturalBatchRows(_scan.Tree), 1);
            long blocks = 0;
            long last = -1;
            for (int i = 0; i < distinct; i++)
            {
                long block = _sorted[i] / blockRows;
                if (block != last)
                {
                    blocks++;
                    last = block;
                }
            }

            metrics.AddBlocksDecoded(blocks);
        }

        /// <summary>
        /// Sorts the window's rows into file order, notes each row's place among the distinct ones (<see cref="_at"/>) and
        /// lists the splits they touch; the distinct rows.
        /// </summary>
        private int Plan(int count)
        {
            int distinct = InFileOrder(_rows.AsSpan(0, count), _sorted.AsSpan(0, count), _at.AsSpan(0, count));
            ReadOnlySpan<long> sorted = _sorted.AsSpan(0, distinct);

            // The splits the window touches, each once, in file order.
            _splits.Clear();
            SplitPlan plan = _scan.Plan;
            for (int i = 0; i < distinct; i++)
            {
                if (_splits.Count == 0 || sorted[i] >= _splits[^1].End)
                {
                    _splits.Add(plan.SplitOf(sorted[i]));
                }
            }

            _scan.Metrics?.AddWindow(_splits.Count);
            Diagnostics.VortexEventSource.Window(_splits.Count);
            return distinct;
        }

        /// <summary>Filters the decoded rows and gathers the survivors in the window's key order, then trims.</summary>
        private int Arrange(int root, int count, int distinct)
        {
            Block<int> permutation = Blocks.Rent<int>(count);
            Block<byte> states = Blocks.Rent<byte>(distinct);
            try
            {
                Span<byte> verdicts = states;
                if (_owner._filter is null)
                {
                    verdicts.Fill(Trilean.True);
                }
                else
                {
                    _owner._evaluator!.Evaluate(_context.Canonical, root, distinct, verdicts);
                }

                int kept = 0;
                foreach (int at in _at.AsSpan(0, count))
                {
                    if (verdicts[at] == Trilean.True)
                    {
                        permutation[kept++] = at;
                    }
                }

                // A window of a sorted column, read ascending with every row kept, is already in
                // key order, so it costs no gather at all.
                ReadOnlySpan<int> order = permutation.AsSpan(0, kept);
                if (kept != distinct || !IsIdentity(order))
                {
                    root = CanonicalFilter.Apply(_context.Canonical, root, order);
                }

                return ProjectionTrim.Apply(_context.Canonical, root, in _read, in _keep, _scan.Schema);
            }
            finally
            {
                Blocks.Return(permutation);
                Blocks.Return(states);
            }
        }

        /// <summary>Decodes the window's splits, on the lanes when there are any, into one root in file order.</summary>
        private async ValueTask<int> DecodeAsync(RowSelection selection)
        {
            // The caller decodes a group, and each lane of the session's free now another, the scan's degree at most: the
            // groups are cut once the lanes are known, since a group waits for segments the others read and so cannot wait
            // for a lane.
            int splits = _splits.Count;
            int groups = 1;
            while (_waiters is { } waiters && groups < Math.Min(waiters.Length, splits) && waiters[groups].Lane.TryEnter())
            {
                groups++;
            }

            return groups == 1
                ? await DecodeGroupAsync(_context, null, 0, splits, selection).ConfigureAwait(false)
                : await DecodeLanesAsync(groups, selection).ConfigureAwait(false);
        }

        /// <summary>
        /// The splits cut into <paramref name="groups"/> contiguous groups, the first the caller's and each other on a lane
        /// <see cref="DecodeAsync"/> took, handed over to the group's decode.
        /// </summary>
        [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(Vorticity.Execution.KeptAsyncMethodBuilder<>))]
        private async ValueTask<int> DecodeLanesAsync(int groups, RowSelection selection)
        {
            int splits = _splits.Count;
            for (int g = 1; g < groups; g++)
            {
                // The group goes to a static worker as state rather than captured: a window costs no closure or delegate. Kept
                // to be awaited below, exactly once.
                GroupWaiter own = _waiters![g];
                _groups[g].Keep(Execution.Lanes.RunOnAsync(
                    own.Lane,
                    own.Under ??= Execution.HeldLane.Within(null, own.Lane),
                    (Owner: this, Group: g, From: g * splits / groups, To: (g + 1) * splits / groups, Selection: selection),
                    static work => work.Owner.DecodeGroupAsync(work.Owner._lanes![work.Group], work.Owner._waiters![work.Group], work.From, work.To, work.Selection)));
            }

            // Every lane is observed before a failure surfaces: an abandoned one would still be decoding into a context the
            // caller's disposal is about to reset. The first failure in the groups' order is the one thrown.
            Exception? failure = null;
            try
            {
                _roots[0] = await DecodeGroupAsync(_lanes![0], _waiters![0], 0, splits / groups, selection).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                failure = error;
            }

            for (int g = 1; g < groups; g++)
            {
                try
                {
                    _roots[g] = await Execution.HeldLane.AwaitAsync(_groups[g].TakeAsync()).ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    failure ??= error;
                }
            }

            if (failure is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
            }

            Span<int> roots = _roots.AsSpan(0, groups);
            for (int g = 0; g < groups; g++)
            {
                // Records, not bytes: the lane keeps the storage until the batch is released.
                roots[g] = _context.Canonical.ReferenceFrom(_lanes![g].Canonical, roots[g]);
            }

            return Concat(_context, roots);
        }

        /// <summary>
        /// Registers, reads and executes the splits in <c>[from, to)</c> in one context, reading
        /// only what the scan does not hold and waiting for what another group is reading.
        /// </summary>
        [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(Vorticity.Execution.KeptAsyncMethodBuilder<>))]
        private async ValueTask<int> DecodeGroupAsync(ScanContext context, GroupWaiter? waiter, int from, int to, RowSelection selection)
        {
            LayoutTree tree = _scan.Tree;
            long ticket = _held.NextTicket();
            context.Batch = ticket;
            for (int i = from; i < to; i++)
            {
                SplitExecution.Register(context, tree, in _read, _splits[i], selection);
            }

            VortexFile.FillFromTail(_scan.File.Segments, context.Segments);
            try
            {
                while (_held.Claim(context.Segments, ticket, waiter))
                {
                    await Execution.HeldLane.AwaitAsync(_held.ReadOwnAsync(
                        context.Segments, ticket, _scan.File.Segments, context.OwnSegments(), _scan.Metrics, _token)).ConfigureAwait(false);
                    await Execution.HeldLane.AwaitAsync(waiter!.ReadByOthersAsync()).ConfigureAwait(false);
                }

                if (ScanCounters.Note(_scan.Metrics, context.Segments))
                {
                    await Execution.HeldLane.AwaitAsync(_scan.File.Segments.ReadManyAsync(context.Segments, _token)).ConfigureAwait(false);
                }
                else
                {
                    context.Segments.Complete();
                }

                _held.Publish(context.Segments, ticket);
            }
            catch (Exception failure)
            {
                if (failure is VortexMemoryException { Asked: > 0 })
                {
                    // Asked again, once there is room.
                    _held.Withdraw(ticket);
                }
                else
                {
                    _held.Abandon(ticket);
                }

                throw;
            }

            ScanCounters.Served(_scan.Metrics, context.Segments);
            _token.ThrowIfCancellationRequested();
            Block<int> parts = Blocks.Rent<int>(to - from);
            try
            {
                for (int i = from; i < to; i++)
                {
                    // The plan's window, as the batch enumerator gives it: a later window of the
                    // key order that comes back to these splits finds the window still decoded.
                    SplitExecution.Window(context, _scan.Plan, _splits[i]);
                    parts[i - from] = SplitExecution.Execute(context, tree, in _read, _splits[i], selection);
                }

                return Concat(context, parts);
            }
            finally
            {
                Blocks.Return(parts);
            }
        }

        private static bool IsIdentity(ReadOnlySpan<int> order)
        {
            for (int i = 0; i < order.Length; i++)
            {
                if (order[i] != i)
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>The parts, in order, as one node of the context.</summary>
        private static int Concat(ScanContext context, ReadOnlySpan<int> parts)
        {
            if (parts.Length == 1)
            {
                return parts[0];
            }

            int length = 0;
            foreach (int part in parts)
            {
                length = checked(length + context.Canonical.GetNode(part).Length);
            }

            return CanonicalConcat.Concat(context.Decode, context.Canonical.GetNode(parts[0]).DType, length, parts);
        }

        /// <summary>One group of a window, able to wait for a segment another group of it is reading.</summary>
        private sealed class GroupWaiter(Execution.LaneBudget lanes) : SegmentWaiter
        {
            /// <summary>The lane the group is decoded on, one of the session's taken for each window: none for the caller's group, which has its own.</summary>
            internal readonly Execution.HeldLane Lane = new Execution.HeldLane(lanes);

            /// <summary>The scan's context with that lane current, made with the first window that hands the group over.</summary>
            internal System.Threading.ExecutionContext? Under;
        }
    }
}
