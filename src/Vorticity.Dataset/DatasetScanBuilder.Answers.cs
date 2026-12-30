using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Aggregating;
using Vorticity.Arrays;
using Vorticity.Compute;
using Vorticity.Execution;
using Vorticity.Expressions;
using Vorticity.Keys;
using Vorticity.Layouts;
using Vorticity.RowEncoding;
using Vorticity.Scanning;
using Vorticity.Types;

namespace Vorticity.Dataset;

internal sealed partial class DatasetScanBuilder
{
    /// <summary>
    /// The rows the scan selects, without materialising them, cheapest proof first: an object whose
    /// covered rows are all kept is counted from its entry without being opened, which is every
    /// object when there is no filter and, under a range on the sort key, an object whose
    /// summary bounds lie wholly inside it and whose key holds no null; any other object is counted
    /// by its own file's count, from statistics, zone maps and indexes before any decode. With no
    /// filter the version's header says how many rows it holds, and no page of its trees is read.
    /// </summary>
    /// <remarks>
    /// The objects it opens are opened ahead, as many at once as the session reads at once, whatever the degree. Under a
    /// degree of parallelism above one, as many objects as the degree are counted at once (<see cref="FanOutAsync"/>): a sum
    /// does not depend on the order its parts come in. Objects counted one after the other left every lane but one idle.
    /// </remarks>
    public async ValueTask<long> CountAsync(CancellationToken cancellationToken = default)
    {
        if (HeaderCount() is { } known)
        {
            return known;
        }

        long rows = 0;
        KeyRange? range = CountRange();
        if (ScanDegree > 1)
        {
            await FanOutAsync(
                held =>
                {
                    long covered = Covered(held);
                    if (covered == 0)
                    {
                        return Visit.Pass;
                    }

                    if (!Settled(held, range))
                    {
                        return Visit.Open;
                    }

                    Atomic.Add(ref rows, covered);
                    RecordCounted();
                    return Visit.Pass;
                },
                async (held, opened, stop) =>
                {
                    ObjectLease lease = await RentAsync(held, stop, opened: opened).ConfigureAwait(false);
                    await using (lease.ConfigureAwait(false))
                    {
                        RecordOpen(lease);
                        long counted = await CountOfAsync(lease.File, held, PartOf(ColumnsOf(lease, held.Entry), FieldMask.Empty), stopAtOne: false, stop)
                            .ConfigureAwait(false);
                        Atomic.Add(ref rows, counted);
                    }

                    return false;
                },
                null,
                range,
                cancellationToken,
                whole: true).ConfigureAwait(false);
            return rows;
        }

        await foreach (PositionedObject held in OpenedAheadAsync(WalkAsync(cancellationToken, granules: true), counts: true, range, cancellationToken, whole: true)
            .ConfigureAwait(false))
        {
            long covered = Covered(held);
            if (covered == 0)
            {
                continue;
            }

            if (Settled(held, range))
            {
                rows += covered;
                RecordCounted();
                continue;
            }

            ObjectLease lease = await RentAsync(held, cancellationToken).ConfigureAwait(false);
            await using (lease.ConfigureAwait(false))
            {
                RecordOpen(lease);
                rows += await CountOfAsync(lease.File, held, PartOf(ColumnsOf(lease, held.Entry), FieldMask.Empty), stopAtOne: false, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        return rows;
    }

    /// <summary>The rows of a scan of a range of the version's, or of them all, with no filter: a difference of two numbers. Null for any other scan.</summary>
    private long? HeaderCount() =>
        _filter is null && _take is null && _over is null ? Math.Max(Math.Min(_to, _version.RowCount) - Math.Max(_from, 0), 0) : null;

    /// <summary>
    /// Whether the scan would return at least one row; the first object that holds one answers for
    /// the dataset, and one whose entry settles it answers without being opened.
    /// </summary>
    /// <remarks>
    /// Under a degree of parallelism above one, as many objects as the degree are asked at once, and the first that holds a
    /// row stops the others (<see cref="FanOutAsync"/>).
    /// </remarks>
    public async ValueTask<bool> AnyAsync(CancellationToken cancellationToken = default)
    {
        if (HeaderCount() is { } known)
        {
            return known > 0;
        }

        KeyRange? range = CountRange();
        if (ScanDegree > 1)
        {
            return await FanOutAsync(
                held =>
                {
                    if (Covered(held) == 0)
                    {
                        return Visit.Pass;
                    }

                    if (!Settled(held, range))
                    {
                        return Visit.Open;
                    }

                    RecordCounted();
                    return Visit.Stop;
                },
                async (held, opened, stop) =>
                {
                    ObjectLease lease = await RentAsync(held, stop, opened: opened).ConfigureAwait(false);
                    await using (lease.ConfigureAwait(false))
                    {
                        RecordOpen(lease);
                        return await CountOfAsync(lease.File, held, PartOf(ColumnsOf(lease, held.Entry), FieldMask.Empty), stopAtOne: true, stop)
                            .ConfigureAwait(false) > 0;
                    }
                },
                null,
                range,
                cancellationToken).ConfigureAwait(false);
        }

        await foreach (PositionedObject held in OpenedAheadAsync(WalkAsync(cancellationToken, granules: true), counts: true, range, cancellationToken)
            .ConfigureAwait(false))
        {
            if (Covered(held) == 0)
            {
                continue;
            }

            if (Settled(held, range))
            {
                RecordCounted();
                return true;
            }

            ObjectLease lease = await RentAsync(held, cancellationToken).ConfigureAwait(false);
            await using (lease.ConfigureAwait(false))
            {
                RecordOpen(lease);
                if (await CountOfAsync(lease.File, held, PartOf(ColumnsOf(lease, held.Entry), FieldMask.Empty), stopAtOne: true, cancellationToken)
                    .ConfigureAwait(false) > 0)
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// The smallest non-null value of a column among the rows the scan would return, or
    /// <see cref="FilterLiteral.Null"/> when there is none.
    /// </summary>
    public ValueTask<FilterLiteral> MinAsync(string path, CancellationToken cancellationToken = default) =>
        ExtremeAsync(path, wantMin: true, cancellationToken);

    /// <summary>
    /// The largest non-null value of a column among the rows the scan would return, or
    /// <see cref="FilterLiteral.Null"/> when there is none.
    /// </summary>
    public ValueTask<FilterLiteral> MaxAsync(string path, CancellationToken cancellationToken = default) =>
        ExtremeAsync(path, wantMin: false, cancellationToken);

    /// <summary>
    /// The extreme over the objects, each one skipped when its own summary cannot beat the best so
    /// far, and taken from its summary without being opened when that summary is exact and covers
    /// every row the scan keeps in it. A summary's min is at or below the object's true minimum, so
    /// a summary min that already loses cannot hide a winner behind it.
    /// </summary>
    /// <remarks>
    /// The objects are visited best summary first: the smallest lower bound first for a minimum, the largest upper bound
    /// first for a maximum, those whose summary says nothing of the column last. The first object opened is then the one
    /// likeliest to hold the answer, and the value it gives refutes the others by their summaries alone, where in key order
    /// every object of a column rising with the key beat the one before it and was opened. Under a degree of parallelism
    /// above one, as many objects as the degree are opened at once in that order, each asked again whether it loses as its
    /// turn comes (<see cref="FanOutAsync"/>). The walk is taken <see cref="ListedObjects"/> objects at a time, each such
    /// list ordered and answered before the next is read, the best so far carried from one to the next: a dataset of a
    /// million objects holds a list's worth, not every one, and loses at most an open a list to the order.
    /// <para>
    /// Over every row of the version, with no filter, the trees answer first: the entry of a page's parent carries the union
    /// of its objects' bounds, exact when each is, so that a page is read only where its bounds beat the best so far and are
    /// no value of a row, and an object's entry is parsed only when its own do. The greatest instant of a million objects is
    /// read on the top page of each level.
    /// </para>
    /// </remarks>
    private async ValueTask<FilterLiteral> ExtremeAsync(
        string path, bool wantMin, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(path);
        FieldMask projection = new FieldMaskBuilder().Include(ToolPaths.Resolve(_version.Schema.Columns, path)).Build();
        Lock gate = new Lock();
        FilterLiteral best = FilterLiteral.Null;

        // A decimal's extremes are numbers, an unscaled value past 64 bits read as its bytes: ordered as numbers between
        // objects, between batches and against a summary, never byte by byte nor by which came last.
        bool decimals = TerminalScan.IsDecimal(_version.Schema.DType, path);

        // Whether the object is answered without being opened: its summary loses to the best so far, or gives its extreme.
        bool Settles(PositionedObject held)
        {
            lock (gate)
            {
                bool known = held.Entry.Summaries.TryGet(path, out ColumnSummary column);
                if (_summaries && known && Loses(column, best, wantMin, decimals))
                {
                    RecordSkipped();
                    return true;
                }

                if (_summaries && known && _filter is null && Whole(held) && Exact(column, wantMin, out FilterLiteral bound))
                {
                    if (ExtremeOrder.Beats(bound, best, wantMin, decimals))
                    {
                        best = bound;
                    }

                    RecordCounted();
                    return true;
                }

                return false;
            }
        }

        // Whether the bounds of a page's objects, or of one object, as the trees carry them, answer for it: those of a page
        // read out of its parent (node), an object's out of its entry.
        SummaryReader reader = new SummaryReader([path]);
        bool SettlesSummary(ReadOnlyMemory<byte> summary, bool node)
        {
            ReadOnlySpan<ColumnSummary> read = summary.IsEmpty ? default : node ? reader.OfNode(summary) : reader.Of(summary);
            if (read.IsEmpty)
            {
                return false;
            }

            lock (gate)
            {
                if (Loses(read[0], best, wantMin, decimals))
                {
                    if (!node)
                    {
                        RecordSkipped();
                    }

                    return true;
                }

                if (!Exact(read[0], wantMin, out FilterLiteral bound))
                {
                    return false;
                }

                // Read in place, a text is a view of the page's bytes: the best so far holds its own.
                if (ExtremeOrder.Beats(bound, best, wantMin, decimals))
                {
                    best = bound.Kind == FilterLiteralKind.Bytes ? FilterLiteral.From(bound.BytesValue) : bound;
                }

                if (!node)
                {
                    RecordCounted();
                }

                return true;
            }
        }

        async ValueTask<bool> OpenAsync(PositionedObject held, Task<ObjectLease>? opened, CancellationToken stop)
        {
            // Asked again as its turn comes: an object opened beside it may have set a bound it loses to.
            if (Settles(held))
            {
                if (opened is not null)
                {
                    await ObjectOpener.GiveBackAsync(opened).ConfigureAwait(false);
                }

                return false;
            }

            ObjectLease lease = await RentAsync(held, stop, opened: opened).ConfigureAwait(false);
            await using (lease.ConfigureAwait(false))
            {
                RecordOpen(lease);
                FilterLiteral candidate = await ObjectExtremeAsync(lease.File, held, ColumnsOf(lease, held.Entry), path, projection, wantMin, stop)
                    .ConfigureAwait(false);
                lock (gate)
                {
                    if (ExtremeOrder.Beats(candidate, best, wantMin, decimals))
                    {
                        best = candidate;
                    }
                }
            }

            return false;
        }

        // Under no filter, an extreme opens its objects at their turn, best summary first: one opened ahead could have been
        // refuted by the bound the ones before it set. Under a filter, a summary says what a row may hold, not what a kept one
        // does, and most objects whose bounds beat the best are read: they are opened ahead, a few more as the walk goes on.
        bool MayWin(PositionedObject held)
        {
            lock (gate)
            {
                return !_summaries || !held.Entry.Summaries.TryGet(path, out ColumnSummary column) || !Loses(column, best, wantMin, decimals);
            }
        }

        ValueTask<Scanning.FirstReads?> FirstAsync(PositionedObject held, ObjectLease lease, CancellationToken stop) => FirstExtremeAsync(held, lease, path, stop);

        List<PositionedObject> objects = [];
        bool every = _summaries && _filter is null && _take is null && _over is null && _from <= 0 && _to >= _version.RowCount;
        IAsyncEnumerable<PositionedObject> asked = every
            ? _version.WalkLevelsAsync(SettlesSummary, _considers ? _metrics : null, cancellationToken)
            : WalkAsync(cancellationToken);
        ConfiguredCancelableAsyncEnumerable<PositionedObject>.Enumerator walk = asked.ConfigureAwait(false).GetAsyncEnumerator();
        try
        {
            for (bool more = true; more;)
            {
                objects.Clear();
                while (objects.Count < ListedObjects && (more = await walk.MoveNextAsync()))
                {
                    if (Covered(walk.Current) > 0)
                    {
                        objects.Add(walk.Current);
                    }
                }

                if (_summaries)
                {
                    BestFirst(objects, path, wantMin);
                }

                if (ScanDegree > 1 && objects.Count > 2)
                {
                    // The best summary's object first, alone: the bound it sets refutes most of the others before a lane
                    // opens them, where the first lanes all opened theirs before any bound was known.
                    await OpenAsync(objects[0], null, cancellationToken).ConfigureAwait(false);
                    await FanOutAsync(
                        held => Settles(held) ? Visit.Pass : Visit.Open, OpenAsync, objects.GetRange(1, objects.Count - 1), null, cancellationToken,
                        ahead: _filter is not null, opens: MayWin, first: FirstAsync).ConfigureAwait(false);
                }
                else if (_filter is not null)
                {
                    await foreach (PositionedObject held in OpenedAheadAsync(ListedAsync(objects), counts: true, null, cancellationToken, opens: MayWin, first: FirstAsync)
                        .ConfigureAwait(false))
                    {
                        await OpenAsync(held, null, cancellationToken).ConfigureAwait(false);
                    }
                }
                else
                {
                    foreach (PositionedObject held in objects)
                    {
                        await OpenAsync(held, null, cancellationToken).ConfigureAwait(false);
                    }
                }
            }
        }
        finally
        {
            await walk.DisposeAsync();
        }

        return best;
    }

    /// <summary>The objects an extreme orders and answers at a time (<see cref="ExtremeAsync"/>).</summary>
    internal const int ListedObjects = 4_096;

    /// <summary>
    /// Orders <paramref name="objects"/> best summary first for the extreme of <paramref name="path"/>: by their summary's
    /// lower bound rising for a minimum, its upper bound falling for a maximum; bounds of one comparison kind side by side,
    /// and the objects whose summary bounds nothing last, each group in the walk's order.
    /// </summary>
    private static void BestFirst(List<PositionedObject> objects, string path, bool wantMin)
    {
        if (objects.Count < 2)
        {
            return;
        }

        (FilterLiteral Bound, int Order)[] keys = new (FilterLiteral, int)[objects.Count];
        for (int i = 0; i < keys.Length; i++)
        {
            FilterLiteral bound = objects[i].Entry.Summaries.TryGet(path, out ColumnSummary column) && (wantMin ? column.HasMin : column.HasMax)
                ? (wantMin ? column.Min : column.Max)
                : FilterLiteral.Null;
            keys[i] = (bound, i);
        }

        PositionedObject[] held = [.. objects];
        Array.Sort(keys, (left, right) =>
        {
            bool leftBounds = left.Bound.Kind != FilterLiteralKind.Null;
            bool rightBounds = right.Bound.Kind != FilterLiteralKind.Null;
            if (leftBounds != rightBounds)
            {
                return leftBounds ? -1 : 1;
            }

            if (leftBounds && left.Bound.Kind != right.Bound.Kind)
            {
                return left.Bound.Kind.CompareTo(right.Bound.Kind);
            }

            int order = leftBounds ? KeyCursor.Compare(left.Bound, right.Bound) : 0;
            return order != 0 ? (wantMin ? order : -order) : left.Order.CompareTo(right.Order);
        });

        for (int i = 0; i < keys.Length; i++)
        {
            objects[i] = held[keys[i].Order];
        }
    }

    /// <summary>What a fanned-out object visit does with an object the walk keeps.</summary>
    private enum Visit
    {
        /// <summary>Nothing more: the object is answered, or holds no row the scan keeps.</summary>
        Pass,

        /// <summary>The object is answered by a lane.</summary>
        Open,

        /// <summary>The question is answered: the walk stops, and the objects in flight are stopped.</summary>
        Stop,
    }

    /// <summary>
    /// Has <paramref name="answer"/> answer each object <paramref name="visit"/> sends to a lane, as many at once as the
    /// scan's degree of parallelism, in the order of <paramref name="objects"/>, or of the walk when it is null: for an
    /// answer whose parts may come in any order. Once <paramref name="visit"/> says <see cref="Visit.Stop"/>, or an answer
    /// returns true, the walk stops and the objects in flight are cancelled. Whether one did. The first failure of an
    /// object is thrown once every lane has stopped, unless an answer stopped the question first. The walk passes through
    /// <paramref name="through"/>, for what else an answer waits for to be asked ahead.
    /// </summary>
    /// <remarks>
    /// With <paramref name="ahead"/>, the objects a lane answers are opened ahead by the scan's opener, as many
    /// at once as the session reads at once (<see cref="OpenedAheadAsync"/>), those the entries settle over
    /// <paramref name="range"/> left alone, and each open is waited for before a lane is taken: a lane computes, and waiting on
    /// the store is not computing. Each lane opened its object holding its lane, as many opens at
    /// once as the degree: a count at eight lanes over 1 712 objects at 20 ms took 4.7 s, and 0.4 s at one lane, which
    /// opened them ahead.
    /// </remarks>
    private async ValueTask<bool> FanOutAsync(
        Func<PositionedObject, Visit> visit,
        Func<PositionedObject, Task<ObjectLease>?, CancellationToken, ValueTask<bool>> answer,
        IReadOnlyList<PositionedObject>? objects,
        KeyRange? range,
        CancellationToken cancellationToken,
        bool ahead = true,
        bool whole = false,
        Func<IAsyncEnumerable<PositionedObject>, CancellationToken, IAsyncEnumerable<PositionedObject>>? through = null,
        Func<PositionedObject, bool>? opens = null,
        Func<PositionedObject, ObjectLease, CancellationToken, ValueTask<Scanning.FirstReads?>>? first = null)
    {
        using SemaphoreSlim slots = new SemaphoreSlim(ScanDegree);
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        FanOutState state = new FanOutState();
        List<Task> running = [];
        Exception? walkFailure = null;
        _fannedOut = true;
        try
        {
            IAsyncEnumerable<PositionedObject> walk = objects is null ? WalkAsync(stop.Token, granules: true) : ListedAsync(objects);
            walk = through is null ? walk : through(walk, stop.Token);
            if (ahead)
            {
                walk = OpenedAheadAsync(walk, counts: true, range, stop.Token, whole, opens, first);
            }

            await foreach (PositionedObject held in walk.ConfigureAwait(false))
            {
                Visit next = visit(held);
                if (next == Visit.Stop)
                {
                    state.Stop();
                    break;
                }

                if (next == Visit.Open && !state.Ended)
                {
                    // Its open, begun ahead, waited for holding no lane; then the object answered on a lane of the session's
                    // it holds, its open handed over.
                    Task<ObjectLease>? opened = _opener?.TakeAsync(held.Entry);
                    try
                    {
                        if (opened is not null)
                        {
                            using (Execution.HeldLane.While(opened))
                            {
                                await ((Task)opened).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                            }
                        }

                        // A lane that gives its slot back may be waiting for the one this flow holds.
                        await Execution.HeldLane.AwaitAsync(new ValueTask(slots.WaitAsync(stop.Token))).ConfigureAwait(false);
                    }
                    catch
                    {
                        if (opened is not null)
                        {
                            await ObjectOpener.GiveBackAsync(opened).ConfigureAwait(false);
                        }

                        throw;
                    }

                    running.Add(Execution.Lanes.RunHeldAsync(_dataset.Session.Lanes, () => new ValueTask(LaneAsync(held, opened)), CancellationToken.None));
                }

                if (state.Ended)
                {
                    break;
                }
            }
        }
        catch (Exception failure)
        {
            walkFailure = failure;
        }

        if (state.Ended || walkFailure is not null)
        {
            await stop.CancelAsync().ConfigureAwait(false);
        }

        // No lane throws: each keeps its failure in the state.
        await Execution.HeldLane.AwaitAsync(new ValueTask(Task.WhenAll(running))).ConfigureAwait(false);
        _fannedOut = false;
        if (state.Stopped)
        {
            return true;
        }

        if (state.Failure is { } failed)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failed);
        }

        if (walkFailure is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(walkFailure);
        }

        return false;

        async Task LaneAsync(PositionedObject held, Task<ObjectLease>? opened)
        {
            try
            {
                if (await answer(held, opened, stop.Token).ConfigureAwait(false))
                {
                    state.Stop();
                    await stop.CancelAsync().ConfigureAwait(false);
                }
            }
            catch (Exception failure)
            {
                // A lane cancelled because the question was answered fails for nothing; any other failure is the question's.
                if (state.Fail(failure))
                {
                    await stop.CancelAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                slots.Release();
            }
        }
    }

    /// <summary>The objects <paramref name="listed"/>, as a walk.</summary>
    private static async IAsyncEnumerable<PositionedObject> ListedAsync(IReadOnlyList<PositionedObject> listed)
    {
        foreach (PositionedObject held in listed)
        {
            yield return held;
        }

        await Task.CompletedTask.ConfigureAwait(false);
    }

    /// <summary>How a fan-out ended: stopped by an answer, or failed by a lane; at most one of the two, the first.</summary>
    private sealed class FanOutState
    {
        private int _ended;

        /// <summary>Whether an answer stopped the question.</summary>
        internal bool Stopped => Volatile.Read(ref _ended) == 1;

        /// <summary>Whether the fan-out stopped or failed.</summary>
        internal bool Ended => Volatile.Read(ref _ended) != 0;

        /// <summary>The first failure of a lane, when the question failed.</summary>
        internal Exception? Failure { get; private set; }

        /// <summary>Records that the question is answered, unless a failure came first.</summary>
        internal void Stop() => Interlocked.CompareExchange(ref _ended, 1, 0);

        /// <summary>Records a lane's failure; false when the fan-out had already ended, the failure then being for nothing.</summary>
        internal bool Fail(Exception failure)
        {
            if (Interlocked.CompareExchange(ref _ended, 2, 0) != 0)
            {
                return false;
            }

            Failure = failure;
            return true;
        }
    }

    /// <summary>
    /// Whether a summary proves the rows it covers cannot hold a better value than the best: a decimal's bound and best compared
    /// as numbers, whatever their forms; any other's when they are of one kind.
    /// </summary>
    private static bool Loses(in ColumnSummary column, FilterLiteral best, bool wantMin, bool decimals)
    {
        if (best.Kind == FilterLiteralKind.Null || !(wantMin ? column.HasMin : column.HasMax))
        {
            return false;
        }

        FilterLiteral bound = wantMin ? column.Min : column.Max;
        int? order = decimals
            ? ExtremeOrder.Compare(bound, best, decimals: true)
            : Comparable(bound, best) ? KeyCursor.Compare(bound, best) : null;
        return order is { } known && (wantMin ? known >= 0 : known <= 0);
    }

    /// <summary>The true extreme a summary records, when it records one.</summary>
    private static bool Exact(in ColumnSummary column, bool wantMin, out FilterLiteral bound)
    {
        bound = wantMin ? column.Min : column.Max;
        return column.IsExact && (wantMin ? column.HasMin : column.HasMax) && bound.Kind != FilterLiteralKind.Null;
    }

    /// <summary>Whether two literals are of one comparison kind, so that an order holds between them.</summary>
    private static bool Comparable(FilterLiteral left, FilterLiteral right) =>
        left.Kind == right.Kind && left.Kind != FilterLiteralKind.Null;

    /// <summary>
    /// The rows of an object its part of the read keeps; with <paramref name="stopAtOne"/>, 1 at the
    /// first. None when the filter keeps none, every row the scan covers when it keeps all, the
    /// object's own count when the filter goes to its scan, which leaves its marked rows out in the
    /// same pass, and the rows selected on its reshaped batches otherwise.
    /// </summary>
    private async ValueTask<long> CountOfAsync(
        VortexFile file, PositionedObject held, ObjectPart part, bool stopAtOne, CancellationToken cancellationToken)
    {
        switch (part.Fate)
        {
            case FilterFate.None:
                return 0;
            case FilterFate.Every:
                return stopAtOne ? Math.Min(Covered(held), 1) : Covered(held);
            case FilterFate.Pushed:
                if (part.Mapped is null)
                {
                    // The filter's columns read by the granules of the part counted, and of its live blocks, as a read of its
                    // rows takes them.
                    await GeometryAsync(file, held, null, cancellationToken, judged: true).ConfigureAwait(false);
                }

                return stopAtOne
                    ? await LiveAnyAsync(file, held, part.Pushed!, cancellationToken).ConfigureAwait(false) ? 1 : 0
                    : await LiveCountAsync(file, held, part.Pushed!, cancellationToken).ConfigureAwait(false);
            default:
                long rows = 0;
                await foreach (RecordBatch batch in BatchesOfAsync(file, held, part, 0, compact: false, cancellationToken)!.ConfigureAwait(false))
                {
                    rows += batch.SelectedRows;
                    if (stopAtOne && rows > 0)
                    {
                        break;
                    }
                }

                return rows;
        }
    }

    /// <summary>
    /// The extreme of a column among the rows an object keeps: none when it lacks the column; the
    /// object's own extreme, under the column's name there, when the filter goes to its scan and no
    /// row is marked; its live extreme when rows are; and the extreme of its reshaped batches when
    /// the filter is evaluated on them.
    /// </summary>
    private async ValueTask<FilterLiteral> ObjectExtremeAsync(
        VortexFile file, PositionedObject held, ObjectColumns? columns, string path, FieldMask projection, bool wantMin, CancellationToken cancellationToken)
    {
        string? named = columns is null ? path : columns.SourcePath(path);
        ObjectPart part = PartOf(columns, projection);
        if (named is null || part.Fate == FilterFate.None)
        {
            return FilterLiteral.Null;
        }

        if (part.Fate == FilterFate.Reshaped)
        {
            return await ExtremeOfAsync(BatchesOfAsync(file, held, part, 0, compact: true, cancellationToken)!, path, wantMin).ConfigureAwait(false);
        }

        if (held.Entry.HasDeletions)
        {
            return await LiveExtremeAsync(file, held, part, named, path, wantMin, cancellationToken).ConfigureAwait(false);
        }

        ScanBuilder scan = Of(file, held, part.Pushed, null, canonical: false);
        return wantMin
            ? await scan.MinAsync(named, cancellationToken).ConfigureAwait(false)
            : await scan.MaxAsync(named, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The rows of an object <paramref name="filter"/> keeps, the deleted ones not counted: its own
    /// count with them left out, cheapest proof first, in one pass, from the granules that hold a live
    /// block where the geometry the count read says so. A take of the dataset's rows names live rows only.
    /// </summary>
    private async ValueTask<long> LiveCountAsync(VortexFile file, PositionedObject held, VortexExpr filter, CancellationToken cancellationToken)
    {
        ScanBuilder scan = Of(file, held, filter, null, canonical: false).WithGranules(GeometryOf(file));
        return _take is null && held.Entry.HasDeletions
            ? await scan.CountExcludingAsync(held.Entry.Deletions, cancellationToken).ConfigureAwait(false)
            : await scan.CountAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Whether <paramref name="filter"/> keeps a live row of an object, the first one found answering.</summary>
    private async ValueTask<bool> LiveAnyAsync(VortexFile file, PositionedObject held, VortexExpr filter, CancellationToken cancellationToken)
    {
        ScanBuilder scan = Of(file, held, filter, null, canonical: false).WithGranules(GeometryOf(file));
        return _take is null && held.Entry.HasDeletions
            ? await scan.AnyExcludingAsync(held.Entry.Deletions, cancellationToken).ConfigureAwait(false)
            : await scan.AnyAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The extreme of a column among an object's live rows, under the filter its part of the read
    /// gives its scan, the column <paramref name="named"/> as the object names it. A column the
    /// object's statistics say is sorted and holds no null nor NaN has it at its first or its last
    /// live row, when every row is kept: the object's own extreme while that row is the column's end,
    /// and that row's value, one row read, once a delete took the end. Otherwise the object's own
    /// extreme is the answer when a live row holds it, which a count of the rows equal to it settles;
    /// when every row holding it is gone, or the column is a float whose equality a count cannot
    /// settle, its live rows are read for it, as the version's columns, under <paramref name="path"/>.
    /// </summary>
    private async ValueTask<FilterLiteral> LiveExtremeAsync(
        VortexFile file, PositionedObject held, ObjectPart part, string named, string path, bool wantMin, CancellationToken cancellationToken)
    {
        if (part.Fate == FilterFate.Every && Whole(held) && SortedWithoutGaps(file, named))
        {
            ObjectEntry entry = held.Entry;
            long end = wantMin ? 0 : entry.PhysicalRows - 1;
            long live = entry.Deletions.Physical(wantMin ? 0 : entry.Rows - 1);
            ScanBuilder ends = Configure(file.ScanBuilder(), null, null, canonical: false);
            if (live != end)
            {
                ends.Take([live]);
            }

            return wantMin
                ? await ends.MinAsync(named, cancellationToken).ConfigureAwait(false)
                : await ends.MaxAsync(named, cancellationToken).ConfigureAwait(false);
        }

        DType column = DatasetKey.Resolve(file.DType, named);
        if (column.Kind is DTypeKind.Utf8 or DTypeKind.Binary or DTypeKind.Bool or DTypeKind.Decimal
            || (column.Kind == DTypeKind.Primitive && !column.PType.IsFloat()))
        {
            ScanBuilder scan = Of(file, held, part.Pushed, null, canonical: false);
            FilterLiteral found = wantMin
                ? await scan.MinAsync(named, cancellationToken).ConfigureAwait(false)
                : await scan.MaxAsync(named, cancellationToken).ConfigureAwait(false);
            if (found.Kind == FilterLiteralKind.Null)
            {
                return found;
            }

            VortexExpr equal = Expr.Eq(Expr.Field(named), Expr.Literal(found));
            if (await LiveCountAsync(file, held, part.Pushed is null ? equal : Expr.And(part.Pushed, equal), cancellationToken).ConfigureAwait(false) > 0)
            {
                return found;
            }
        }

        return await ExtremeOfAsync(BatchesOfAsync(file, held, part, 0, compact: true, cancellationToken)!, path, wantMin).ConfigureAwait(false);
    }

    /// <summary>Whether a file's statistics say a top-level column is sorted, and holds no null and no NaN.</summary>
    private static bool SortedWithoutGaps(VortexFile file, string path)
    {
        if (!KeyCursorBuilder.StatedSorted(file, path))
        {
            return false;
        }

        int field = file.DType.IndexOfField(path);
        FieldStatistics statistics = file.FileStatistics.GetField(field);
        bool floats = file.DType.GetField(field) is { Kind: DTypeKind.Primitive } column && column.PType.IsFloat();
        return statistics.TryGetStoredNullCount(out ulong nulls) && nulls == 0
            && (!floats || (statistics.TryGetNanCount(out ulong nans) && nans == 0));
    }

    /// <summary>The extreme of a column over a stream of batches that hold it.</summary>
    private static async ValueTask<FilterLiteral> ExtremeOfAsync(IAsyncEnumerable<RecordBatch> batches, string path, bool wantMin)
    {
        FilterLiteral best = FilterLiteral.Null;
        await foreach (RecordBatch batch in batches.ConfigureAwait(false))
        {
            int node = ColumnPath.NodeOf(batch, path);
            if (!Extremes.TryFind(batch.Arena, node, default, listed: false, wantMin, out int row))
            {
                continue;
            }

            bool numeric = batch.Arena.GetNode(ComparisonKernels.Unwrap(batch.Arena, node)).DType.Kind == DTypeKind.Decimal;
            bool read = numeric
                ? LiteralReader.TryReadDecimal(batch.Arena, node, row, out FilterLiteral value)
                : LiteralReader.TryRead(batch.Arena, node, row, out value);
            if (read && ExtremeOrder.Beats(value, best, wantMin, numeric))
            {
                best = value;
            }
        }

        return best;
    }
}
