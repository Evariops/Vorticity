using System;
using System.Diagnostics;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Compute;
using Vorticity.Expressions;
using Vorticity.Paging;
using Vorticity.Scanning;

namespace Vorticity.Aggregating;

// The rows of a batch folded into the table, in as many steps as it takes.
internal sealed partial class AggregationPartition
{
    // The group of each row of a batch, rented from the pool and given back with the partition's groups
    // (Release): a lane's of 512 KB, made anew by every lane of every query, were 89 % of what a count and
    // a sum by 10³ keys allocated at fourteen lanes, 7.3 of 8.2 MB a query. The lane's admission counts it
    // (a batch's scratch).
    private ScratchBlock<int> _rowGroups;
    private long _batch;

    // The rows the slots fold together before the next window (AggregationPlan.FoldWindow).
    private readonly int _window;

    /// <summary>
    /// The bytes of records past which the slots fold a batch a window at a time: 1 MiB, the private
    /// second level of cache of a current core. Under it the
    /// records of every group stay in cache from one slot to the next anyway: in one process, windows
    /// cost a count and a float mean on ten thousand groups 3 %, records of 640 KiB, and won nothing
    /// before a hundred thousand.
    /// </summary>
    private const long WindowedBytes = 1024 * 1024;

    /// <summary>
    /// The bytes of records past which a window's records are asked of the caches before its rows are folded
    /// (<see cref="GroupRecords.Fetch"/>), those of more than <see cref="FoldedWords"/> words: 4 MiB, past the private cache of
    /// current cores. A float mean by a million values, 32 bytes a group, took 211 ms on one lane and 126 so.
    /// </summary>
    private const long FetchedBytes = 4L * 1024 * 1024;

    /// <summary>The words of a record whose fold, a load and a store or two, already leaves the core many rows' misses in flight.</summary>
    private const int FoldedWords = 2;

    /// <summary>
    /// The bytes of records past which a state of more than 16 bytes no longer carries the count in its
    /// pass: the count then folds first, alone, and the heavy pass finds its records in cache. Carried,
    /// the heavy pass reaches each record first, a miss to memory at the head of a long chain, and holds
    /// few rows in flight. Measured on 2e7 rows at one lane: a count and a float's mean ×0.78
    /// at 10⁶ groups (records of 40 MB) and ×0.84 at 10⁷, a count and its deviation ×0.68 at 10⁶; but
    /// ×1.07 to ×1.09 to 10⁵ (4 to 7 MB of records), which a large last level of cache holds.
    /// </summary>
    private const long CarriedBytes = 16L * 1024 * 1024;

    // The rows the partition folded, and whether its groups had seen SettledRows each at the batch folded.
    private long _rowsFolded;
    private bool _settled = true;

    /// <summary>
    /// The rows a group has seen, on the mean, past which its extremes rarely move: the k-th value is a
    /// new maximum one time in k, which a branch predicts past a few dozen.
    /// </summary>
    private const int SettledRows = 32;

    // The batch a step left unfinished: its rows and its selection as they were readied, the aggregates folded whole, and
    // whether the batch is folded and only what follows is left.
    private bool _readied;
    private int _readiedRows;
    private Selected _selected;
    private bool[] _done = [];
    private bool _foldedWhole;
    private RecordBatch? _settledBatch;

    /// <summary>Folds <paramref name="batch"/>, in as many steps as it takes.</summary>
    internal async ValueTask ProcessAsync(RecordBatch batch, CancellationToken cancellationToken)
    {
        if (_space is null)
        {
            Process(batch);
            return;
        }

        if (Shared?.Together is { } together)
        {
            // Within a step: its keys say where each row goes, and another question may have the table laid out.
            bool isCut;
            using (Step step = await _space.StepAsync(cancellationToken))
            {
                isCut = TryCut(batch, together);
            }

            if (isCut)
            {
                await together.FoldAsync(_cut!, batch.Arena, cancellationToken).ConfigureAwait(false);
                return;
            }
        }

        bool goesInPackets = false;
        int refused = 0;
        long reached = 0;
        for (bool isDone = false; !isDone;)
        {
            using Step step = await _space.StepAsync(cancellationToken);
            isDone = IsLost || TryProcess(batch);
            if (isDone)
            {
                FoldMore();
                goesInPackets = !_plan.KeepsFrequent && GoesInPackets();
                if (goesInPackets)
                {
                    _rowsInPackets = _rowsFolded;
                }

                continue;
            }

            long now = Reached(batch);
            refused = now > reached ? 1 : refused + 1;
            reached = Math.Max(reached, now);
            if (_space.GaveNothing && Known == 0 && FoldLess(batch))
            {
                // From an empty table, the batch's keys alone do not fit: they are met again, those of fewer rows.
                ReturnTables();
                Renew();
                _space.AsksNothing();
                refused = 0;
            }
            else if (refused >= MostRefused)
            {
                // Laid out meanwhile, the table began again from an empty one, and went no further.
                _ = FoldLess(batch);
                refused = 0;
            }
        }

        if (_plan.KeepsFrequent)
        {
            if (Known >= 2 * AggregationPlan.FrequentGroups && Keys is { NumberedByValue: false })
            {
                await DoAsync(static (table, _) => table.ForgetRare(), on: 0, cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        if (goesInPackets)
        {
            await GoInPacketsAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>The table goes to its packets, short of nothing, and leaves open what it wrote last of each, which its next groups fill (<see cref="PacketWriter.Keeps"/>).</summary>
    internal async ValueTask GoInPacketsAsync(CancellationToken cancellationToken)
    {
        Workspace space = _space!;
        using (Step step = await space.StepAsync(cancellationToken))
        {
            WriterIn(in step).Keeps = true;
        }

        await EmptyAsync(cancellationToken).ConfigureAwait(false);
        using Step after = await space.StepAsync(cancellationToken);
        WriterIn(in after).Keeps = false;
    }

    /// <summary>
    /// Takes off every count what the first group past <see cref="AggregationPlan.FrequentGroups"/> has, the largest first, and
    /// forgets the groups nothing is left of.
    /// </summary>
    /// <remarks>
    /// As many rows at least go from each of the groups before that one, which itself goes: what is taken off a count, over the
    /// whole pass, is no more than the rows by the groups kept. A group of more rows than that is there at the end (J. Misra and
    /// D. Gries, <i>Finding repeated elements</i>, 1982).
    /// </remarks>
    private void ForgetRare()
    {
        // The table may have gone to disk while the lane waited for its turn: what it holds since is no more than it keeps.
        int groups = Known;
        if (groups <= AggregationPlan.FrequentGroups)
        {
            return;
        }

        AggregateSlot<long> slot = (AggregateSlot<long>)Slots[0];
        ScratchBlock<long> counts = default;
        ScratchBlock<int> kept = default;
        try
        {
            Scratch.Grow(ref counts, 2 * groups);
            Scratch.Grow(ref kept, groups);
            Span<long> all = counts.AsSpan(0, groups);
            long before = 0;
            for (int group = 0; group < groups; group++)
            {
                all[group] = slot.Result(group);
                before += all[group];
            }

            Span<long> sorted = counts.AsSpan(groups, groups);
            all.CopyTo(sorted);
            long less = RankedAt(sorted, AggregationPlan.FrequentGroups);
            int left = 0;
            long after = 0;
            for (int group = 0; group < groups; group++)
            {
                kept[left] = group;
                left += all[group] > less ? 1 : 0;
                after += Math.Max(0, all[group] - less);
            }

            ReadOnlySpan<int> those = kept.AsSpan(0, left);
            ((ICounts)slot).Lessen(those, less);
            Keep(those);
            _plan.Lessened(less, before - after);
        }
        finally
        {
            Scratch.Return(ref counts);
            Scratch.Return(ref kept);
        }
    }

    /// <summary>The count at place <paramref name="rank"/> of <paramref name="counts"/>, the largest first; 0 when there are no more than that. They are left in another order.</summary>
    internal static long RankedAt(Span<long> counts, int rank)
    {
        if (counts.Length <= rank)
        {
            return 0;
        }

        // Most are of a few rows: counted by their value.
        Span<int> small = stackalloc int[256];
        small.Clear();
        int large = 0;
        foreach (long count in counts)
        {
            if (count < small.Length)
            {
                small[(int)count]++;
            }
            else
            {
                large++;
            }
        }

        if (large > rank)
        {
            counts.Sort();
            return counts[counts.Length - 1 - rank];
        }

        int value = small.Length - 1;
        for (int past = large + small[value]; past <= rank; past += small[value])
        {
            value--;
        }

        return value;
    }

    // The rows of the batch cut by the runs of the tables the lanes fold into together.
    private RowsByRun? _cut;

    /// <summary>
    /// Puts the rows of <paramref name="batch"/> in the order of the runs of <paramref name="together"/>; false for a batch the lane
    /// is to fold into its own table: of states, of rows a filter chose that lie in a form nothing gathers, or that the lane has no
    /// room for beside it.
    /// </summary>
    private bool TryCut(RecordBatch batch, RunTables together)
    {
        if (batch.CarriesStates || _settling is not null)
        {
            return false;
        }

        // Every row of it, even as the lane's own table takes a part at a time for want of room.
        (int part, _partRows) = (_partRows, int.MaxValue);
        bool isLeft = batch.SelectedRows > 0 && Ready(batch);
        _partRows = part;
        if (!isLeft)
        {
            // No row is left of it.
            Unready();
            (_cut ??= new RowsByRun()).Clear();
            return true;
        }

        int rows = _readiedRows;
        bool isGathered = _selected == Selected.All || batch.SelectionWords.IsEmpty;
        Unready();
        if (!isGathered || !(_cut ??= new RowsByRun()).TryCut(batch.Arena, _nodes.AsSpan(0, _columns.Length), rows, Keys!, together.Packets.Runs!))
        {
            return false;
        }

        _rowsFolded += rows;
        return true;
    }

    /// <summary>Folds <paramref name="rows"/> rows, a column in each of <paramref name="nodes"/>, that a lane cut from its batch: its caller has the table to itself.</summary>
    internal async ValueTask FoldCutAsync(CanonicalArena arena, int[] nodes, int rows, CancellationToken cancellationToken)
    {
        nodes.CopyTo(_nodes, 0);
        (_batch, _startRow, _readiedRows, _selected, _readied) = (_batch + 1, 0, rows, Selected.All, true);
        while (_readied)
        {
            using Step step = await _space!.StepAsync(cancellationToken);
            try
            {
                Begin();
                FoldReadied(arena, rows, selection: default, rows, rows);
            }
            catch (NoRoomException)
            {
                // Goes on at the next step, from where this one stopped.
                continue;
            }
        }
    }

    // The rows folded when the table last went to packets of its own accord (GoesInPackets).
    private long _rowsInPackets;

    /// <summary>The groups past which a table no longer stays in a private cache, about.</summary>
    private const int CachedGroups = 1 << 15;

    /// <summary>
    /// The values of the key, as the rows since the table was last empty tell them, from which a table of all of them costs a lane
    /// more than its rows' entries do: under it, the table stays in a cache the cores share, and holds each group once.
    /// </summary>
    private const double ManyValues = 200_000;

    /// <summary>
    /// Whether the table goes to its packets now, short of nothing, asked within a step: it is about to outgrow a core's cache, and its key has many more
    /// values than it met. A row then costs what it does in a small table, and its group the write of an entry side by side with
    /// those of its packet, where a table of all the lane's groups misses the caches at every row, and once more as each packet
    /// reads it: 1.5 million texts met in 20 million rows took sixteen lanes 180 ms so, and 252 in one table a lane.
    /// </summary>
    /// <remarks>
    /// A group met again later has an entry more, where one table a lane keeps each group once: only while half of the memory is
    /// free, past which it goes to the oldest questions first.
    /// </remarks>
    private bool GoesInPackets() =>
        Known >= CachedGroups && Lanes > 1 && Shared is { } shared && Top is null && !CountsPairs && Keys is { NumberedByValue: false }
        && EstimatedValues(_rowsFolded - _rowsInPackets, Known) >= ManyValues && CanLayOut && Work!.HasPlenty && shared.TakeMany(this) is { ByValue: false };

    /// <summary>The times the same rows are refused room before fewer are folded at once.</summary>
    private const int MostRefused = 3;

    /// <summary>The fewest rows an aggregate that grows folds at once.</summary>
    private const int LeastRows = 64;

    // Where the part of the batch being folded starts, and the rows of a part: the whole batch, unless the memory never has
    // room for what all of its rows make; and the rows of a part the aggregates that grow fold at once.
    private int _partFrom;
    private int _partRows = int.MaxValue;
    private int _growsBy = int.MaxValue;

    /// <summary>Has the table take <paramref name="rows"/> rows of the next batch at once, as after it was refused room for more: for the tests.</summary>
    internal void TakeAtOnce(int rows) => _partRows = rows;

    /// <summary>The rows of the part of <paramref name="batch"/> being folded.</summary>
    private int PartOf(RecordBatch batch) => Math.Min(_partRows, batch.RowCount - _partFrom);

    /// <summary>How far the table is in <paramref name="batch"/>: the rows its parts before had, and those each aggregate that grows took of this one.</summary>
    private long Reached(RecordBatch batch)
    {
        long reached = (long)_partFrom * (Slots.Length + 1);
        for (int i = 0; i < Slots.Length; i++)
        {
            reached += _done[i] ? PartOf(batch) : Slots[i].Folded;
        }

        return reached;
    }

    /// <summary>
    /// The memory does not have the room for what the rows make from an empty table: half as many at once, for the aggregates
    /// that grow, and for the keys themselves when none of those took any yet. Whether the keys are to come from fewer rows.
    /// </summary>
    private bool FoldLess(RecordBatch batch)
    {
        if (batch.CarriesStates)
        {
            return false;
        }

        int rows = PartOf(batch);
        _growsBy = Math.Max(LeastRows, Math.Min(_growsBy, rows) / 2);
        if (rows <= 1 || Array.Exists(_done, static done => done) || Array.Exists(Slots, static slot => slot.Folded > 0))
        {
            return false;
        }

        _partRows = rows / 2;
        Unready();
        return true;
    }

    /// <summary>
    /// Has the keys' index grow four times at once, rather than twice, while most rows still bring a new group and there is
    /// room to spare: it places every group again each time, 15 % of a group by of ten million texts on one lane.
    /// </summary>
    private void Widen()
    {
        if (Keys is null || Known < _widenAt)
        {
            return;
        }

        bool isNew = (Known - _knownWidened) * 2L >= _rowsFolded - _rowsWidened;
        (_knownWidened, _rowsWidened) = (Known, _rowsFolded);
        _widenAt = (int)Math.Min(int.MaxValue, 4L * Known);
        if (isNew && _widenAt < int.MaxValue)
        {
            Keys.TryReserve(_widenAt);
        }
    }

    // The groups from which the index is looked at again (Widen), past a private cache to begin with, and those and the rows
    // there were when it was last.
    private int _widenAt = 1 << 16;
    private int _knownWidened;
    private long _rowsWidened;

    /// <summary>A batch is folded: the next one is in parts twice as large.</summary>
    private void FoldMore()
    {
        Widen();
        _partRows = _partRows > int.MaxValue / 2 ? int.MaxValue : _partRows * 2;
        _growsBy = _growsBy > int.MaxValue / 2 ? int.MaxValue : _growsBy * 2;
    }

    /// <summary>
    /// The rows of a range are folded, those that began at <paramref name="started"/>: the blocks the zones settled past its
    /// last batch folded too, and the groups an order leaves out dropped.
    /// </summary>
    internal async ValueTask EndRangeAsync(long started, CancellationToken cancellationToken)
    {
        if (_space is null)
        {
            Finish();
        }
        else
        {
            await DoAsync(static (table, _) => table.FinishKept(), 0, cancellationToken).ConfigureAwait(false);
        }

        ActiveTicks += Stopwatch.GetTimestamp() - started;
        Ranges++;
        GroupsAtEnd = Keys?.MetGroups ?? 1;
    }

    private bool TryProcess(RecordBatch batch)
    {
        try
        {
            Process(batch);
            return true;
        }
        catch (NoRoomException)
        {
            return false;
        }
    }

    private void FinishKept()
    {
        if (!IsLost)
        {
            Finish();
        }
    }

    /// <summary>The rows past which the first of them tell how many values a key has.</summary>
    internal const long JudgedRows = 65_536;

    /// <summary>
    /// The values of a uniform key whose <paramref name="rows"/> draws made <paramref name="groups"/>
    /// distinct ones: the <c>K</c> of <c>groups = K (1 − e^(−rows / K))</c>, found by halving its range;
    /// infinite when every row made a group. A key whose rows favour some values reads as fewer.
    /// </summary>
    internal static double EstimatedValues(long rows, long groups)
    {
        if (groups >= rows)
        {
            return double.PositiveInfinity;
        }

        double low = groups;
        double high = (double)rows * rows;
        for (int step = 0; step < 64 && high - low > 1; step++)
        {
            double middle = Math.Sqrt(low * high);
            if (middle * -double.ExpM1(-rows / middle) < groups)
            {
                low = middle;
            }
            else
            {
                high = middle;
            }
        }

        return low;
    }

    private void RentRowGroups(int rows)
    {
        GiveBackRowGroups();
        _rowGroups = ScratchBlock<int>.Rent((int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(rows, 16)));
    }

    /// <summary>The groups of the rows given back to the pool, once nothing folds into the partition.</summary>
    private void GiveBackRowGroups() => Scratch.Return(ref _rowGroups);

    /// <summary>
    /// Whether a key numbered by value may number its span whole (<see cref="GroupKeys.NumberWhole"/>): a
    /// lane of a group by's pass, whose groups no one reads before its rows are folded but through
    /// <see cref="DropUnmet"/>; never with a top or a key that streams.
    /// </summary>
    internal bool NumbersWhole { get; set; }
    // Whether the partition judged at its first batch whether its key numbers its span whole.
    private bool _wholeJudged;

    /// <summary>
    /// The rows the partition folds with the other lanes', every one of the source's, when no filter leaves any out and it may
    /// number whole a span past the private cache (<see cref="NumberDense"/>); -1 for never.
    /// </summary>
    internal long DenseRows { get; init; } = -1;

    // Whether the partition judged whether its key's span is dense enough to be numbered whole.
    private bool _denseJudged;

    /// <summary>Whether the first rows had the partition number whole a span past the private cache.</summary>
    internal bool NumberedDense { get; private set; }
    /// <summary>
    /// The share of its key's span, one row in so many values, a lane alone judges its density by, <see cref="JudgedRows"/>
    /// rows at least: were every value it will ever meet among them, the states of the span would be sixteen times theirs.
    /// </summary>
    private const int DenseJudgedShare = 16;

    /// <summary>
    /// The share of a span its rows must be expected to meet for it to be numbered whole: what as many uniform rows as
    /// values meet, 63 %, and a little less, so that the states of the values never met stay fewer than the others'.
    /// </summary>
    private const double MetShare = 0.6;

    /// <summary>
    /// The groups a row the lanes' spans numbered whole may hold among them: past it, going over every lane's span to merge
    /// them outweighs moving each row to the one table of its run (<see cref="RunTables"/>).
    /// </summary>
    private const int DenseGroupsPerRow = 2;

    /// <summary>
    /// Numbers whole the span of a key numbered by value, once the first rows say that most of its values will be met: past
    /// the private cache, a row otherwise misses it twice, for its number in the table of groups and for its record, and the
    /// tables of keys and states double as groups come, each time copied. Judged on the values the rows met, not on the span
    /// and the rows alone: ten thousand identifiers spread over ten million values would take the states of ten million.
    /// </summary>
    /// <remarks>
    /// Only where <see cref="GroupKeys.NumberWhole"/> could: the groups' states in their records, no top nor component. Every row
    /// is to be folded, so that the values met by the first rows foretell those met by all. And only when the memory has room
    /// for the tables at their full length.
    /// </remarks>
    private void NumberDense()
    {
        if (DenseRows < 0 || Top is not null || _componentKeys is not null || Keys is not { NumberedByValue: true, ValueSpan: { } known } keys
            || (RecordBytes() is < 0 && !IsHeavy(known.Span)))
        {
            _denseJudged = true;
            return;
        }

        if ((ulong)_rowsFolded < known.Span / DenseJudgedShare)
        {
            return;
        }

        _denseJudged = true;
        double values = Math.Min(known.Span, EstimatedValues(_rowsFolded, keys.MetGroups));
        double met = values * -double.ExpM1(-DenseRows / values);
        if (met < known.Span * MetShare)
        {
            return;
        }

        int lanes = Crew?.Count ?? Lanes;
        bool isHeavy = RecordBytes() < 0;
        if (isHeavy || (lanes > 1 && known.Span * (ulong)lanes > (ulong)DenseRows * DenseGroupsPerRow))
        {
            // Not with the rows of a filter's own, nor those a slot keeps by their place in the source; nor with a state no page
            // holds, a caller's own: what the lanes met so far joins the tables by pages.
            if (lanes > 1 && _gathers && CanLayOut && known.Span <= int.MaxValue)
            {
                Shared?.FoldTogether(this, isHeavy);
            }

            return;
        }

        int groups = keys.Count;
        if (!keys.TryNumberDense(Records, out Block<int> numbers))
        {
            return;
        }

        try
        {
            ReadOnlySpan<int> moved = numbers.AsSpan(0, groups);
            Records?.Renumber(moved, keys.Count);
            LastValueGroup = LastValueGroup < 0 ? -1 : moved[LastValueGroup];
            NumberedDense = true;
            EnsureGroups(keys.Count);
        }
        finally
        {
            Buffers.Blocks.Return(numbers);
        }
    }

    /// <summary>
    /// Whether the states a slot keeps apart, a sketch or a set a group, are so many among the lanes that merging a group's from
    /// each costs more than moving the rows to one table.
    /// </summary>
    private bool IsHeavy(ulong span) => Lanes > 1 && span * (ulong)Lanes >= (ulong)DenseRows / RowsAStateMerged;

    /// <summary>The rows moved to the table of their run in the time a state kept apart takes to merge into another.</summary>
    private const int RowsAStateMerged = 32;

    /// <summary>
    /// The bytes of a group's record, or -1 when a slot keeps its states apart. The groups no row met are
    /// dropped by a keep, which moves the records within their array, but a set of values a group to
    /// arrays beside the old: a distinct count by a thousand values numbered whole, three in ten never
    /// met, held 47 MB at its peak at one lane rather than 29.
    /// </summary>
    private long RecordBytes()
    {
        for (int i = 0; i < Slots.Length; i++)
        {
            if (_inputs[i] != Settled && Slots[i].StateBytes == 0)
            {
                return -1;
            }
        }

        return (long)(Records?.Layout.Stride ?? 0) * sizeof(ulong);
    }

    /// <summary>
    /// The key a row's value must reach to join a top on a column's extreme (<see cref="ValueFrontier"/>):
    /// that of the worst value the top kept at the lane's last trim, or the tighter edge the lanes share,
    /// taken before each fold; null before either.
    /// </summary>
    internal long? TopEdge { get; set; }
    // The batch's selection less the rows past the top's frontier.
    private ScratchBlock<ulong> _narrowed;

    // The rows a filter kept of the batch folded, the nodes its columns were gathered from, and whether they are gathered: not
    // for a slot that keeps a row by its place in the source, nor for one an aggregate's own filter reads the batch for.
    private ScratchBlock<int> _keptRows;
    private ScratchBlock<int> _gatheredFrom;
    private readonly bool _gathers;

    /// <summary>Folds the settled blocks no batch came after: what the end of the rows leaves.</summary>
    internal void Finish()
    {
        FoldSettled(long.MaxValue);
        Top?.Trim(this, final: true);
        if (Top is { Closed: true })
        {
            // The range's last group stays open, and the next range's first will be.
            Mark(_edges, LastValueGroup);
            _opening = true;
        }
    }

    /// <summary>Folds <paramref name="batch"/>, or goes on with it: within a step, when the partition has a memory.</summary>
    /// <exception cref="NoRoomException">The step found no room: the same batch is folded again at the next one, from where this one stopped.</exception>
    internal void Process(RecordBatch batch)
    {
        Begin();
        if (batch.CarriesStates)
        {
            ProcessStates(batch);
            return;
        }

        if (!_foldedWhole)
        {
            if (_settling is not null)
            {
                FoldSettled(batch.StartRow);
                if (_settledNext < _settledEnd && _settling.Start(_settledNext) < batch.StartRow + batch.RowCount)
                {
                    throw new InvalidOperationException("A block the zone maps settled lies in a batch the scan read.");
                }
            }

            TakeSharedEdge();
            do
            {
                Fold(batch);
                _partFrom += PartOf(batch);
                _space?.GoesFurther();
            }
            while (_partFrom < batch.RowCount);

            _partFrom = 0;
            _foldedWhole = true;
        }

        Top?.Trim(this, final: false);
        _foldedWhole = false;
    }

    /// <summary>Aggregate <paramref name="slot"/> has folded the batch whole: a next attempt passes over it.</summary>
    private void Folded(int slot)
    {
        Slots[slot].Folded = 0;
        _done[slot] = true;
    }

    /// <summary>The batch is folded: the next one is readied anew.</summary>
    private void Unready()
    {
        _readied = false;
        _done.AsSpan().Clear();
    }

    private void FoldSettled(long before)
    {
        ZoneSettling? settling = _settling;
        while (settling is not null && _settledNext < _settledEnd && settling.Start(_settledNext) < before)
        {
            _settledScratch ??= settling.NewScratch(Work?.Own.Account ?? MemoryAccount.Kept);
            TakeSharedEdge();
            Fold(_settledBatch ??= settling.Batch(_settledNext, _settledScratch));
            _settledBatch = null;
            _settledNext++;
        }
    }

    /// <summary>
    /// Narrows the next fold by the edge the lanes share where it is tighter than this lane's, before
    /// the lane's first trim too; the trim sets the lane's own again.
    /// </summary>
    /// <remarks>
    /// Taken before the fold rather than in it: there, the two nullable edges took registers from the
    /// fold's whole loop, and a group by with no top lost 5 % to them on one lane, a count by a pair of
    /// integers 7.35 to 7.78 ms.
    /// </remarks>
    private void TakeSharedEdge()
    {
        if (Top?.SharedEdge is long shared && (TopEdge is not long own || shared < own))
        {
            TopEdge = shared;
        }
    }

    private void Fold(RecordBatch batch)
    {
        int rows = batch.RowCount;
        if (rows == 0 || batch.SelectedRows == 0)
        {
            return;
        }

        if (!_readied && !Ready(batch))
        {
            return;
        }

        rows = _readiedRows;
        ReadOnlySpan<ulong> selection = _selected switch
        {
            Selected.Narrowed => _narrowed.AsSpan(0, (rows + 63) >> 6),
            Selected.All => default,
            _ => batch.SelectionWords,
        };
        FoldReadied(batch.Arena, rows, selection, Math.Min(rows, PartOf(batch)), batch.SelectedRows);
    }

    /// <summary>Folds the rows readied, whose columns are <see cref="_nodes"/> of <paramref name="arena"/>: <paramref name="part"/> of them counted as folded, <paramref name="selected"/> selected.</summary>
    private void FoldReadied(CanonicalArena arena, int rows, ReadOnlySpan<ulong> selection, int part, int selected)
    {
        long number = _batch;
        if (Keys is null)
        {
            FoldOne(number, arena, rows, selection);
            _rowsFolded += part;
            Unready();
            return;
        }

        // A key numbered by value over a span whose records fit the private cache numbers it whole from
        // the first row: a row's group is its value less the least once every value is met.
        if (NumbersWhole && !_wholeJudged)
        {
            _wholeJudged = true;
            if (Top is null && _componentKeys is null && RecordBytes() is long bytes and >= 0)
            {
                Keys.NumberWhole(bytes);
            }
        }

        // A span past that cache, which a lane alone meets nearly whole, once its first rows say so.
        if (!_denseJudged && _rowsFolded >= JudgedRows)
        {
            NumberDense();
        }

        // A question of the keys alone asks the group of no row.
        if (Slots.Length == 0 && _componentKeys is null && _streaming < 0 && Top is null
            && Keys.TryMeet(arena, _nodes.AsSpan(0, _keyCount), rows, selection))
        {
            // Known from here on, though they have no state: laid out, they would be met no more.
            EnsureGroups(Keys.Count);
            _rowsFolded += part;
            Unready();
            return;
        }

        if (_rowGroups.Length < rows)
        {
            RentRowGroups(rows);
        }

        _ranges.Clear();
        bool ranged = Keys.Assign(arena, _nodes.AsSpan(0, _keyCount), rows, selection, _rowGroups, _ranges);
        int groups = Keys.Count;
        if (ranged && _componentKeys is not null)
        {
            // The component each group holds is read row by row: a composite key's ranges spread first.
            _ranges.Spread(_rowGroups.AsSpan(0, rows));
        }

        if (_opening && ValueGroup(first: true, ranged, rows, selection) is >= 0 and int opened)
        {
            Mark(_edges, opened);
            _opening = false;
        }

        LastValueGroup = _componentKeys is null
            ? LastValue(ranged, rows, selection, LastValueGroup)
            : Components(arena, rows, selection, groups);

        _settled = _rowsFolded + rows >= SettledRows * (long)groups;
        EnsureGroups(groups);
        bool filled = FoldGrowing(number, arena, rows, selection, ranged);
        if (!ranged)
        {
            // The slots fold the batch a window at a time: the window's groups and values, and the
            // records of its groups, stay in the first level of cache from one slot to the next.
            // Records that all fit a private cache stay there whatever the slot, and the batch is
            // folded whole: a window would cost its calls for nothing.
            ReadOnlySpan<int> rowGroups = _rowGroups.AsSpan(0, rows);
            long recordBytes = Records is { } records ? (long)groups * records.Layout.Stride * sizeof(ulong) : 0;
            int window = recordBytes > WindowedBytes ? _window : rows;
            (int count, int carrier) = CountCarrier(recordBytes > CarriedBytes);
            bool fetched = recordBytes > FetchedBytes && selection.IsEmpty && Records!.Layout.Stride > FoldedWords;
            for (int start = 0; start < rows; start += window)
            {
                int end = Math.Min(rows, start + window);

                // The count rides on a fixed slot's pass when both fold the window's every row into one
                // record: a row's record reached once for both. With no slot
                // to carry it, it folds first, alone: past the cache, its short pass brings the window's
                // records in, many rows in flight, for the heavy passes after it.
                bool carried = carrier >= 0 && Folds(count)
                    && Slots[carrier].StepRowsCounted(Input(number, arena, carrier, rows, selection).Window(start, end), rowGroups, Slots[count]);
                int first = carrier < 0 && count >= 0 && Folds(count) ? count : -1;
                if (first >= 0)
                {
                    Slots[first].StepRows(Input(number, arena, first, rows, selection).Window(start, end), rowGroups);
                }
                else if (fetched)
                {
                    Records!.Fetch(rowGroups[start..end]);
                }

                // A slot and its twin, the same aggregate over another column, fold in one pass when they can.
                ulong paired = 0;
                for (int i = 0; i < Slots.Length; i++)
                {
                    if (i == first || Slots[i].Grows || !Folds(i) || (carried && (i == count || i == carrier)) || (i < 64 && ((paired >> i) & 1) != 0))
                    {
                        continue;
                    }

                    BatchInput input = Input(number, arena, i, rows, selection).Window(start, end);
                    int twin = TwinOf(i);
                    if (twin >= 0 && twin != first && Folds(twin) && !(carried && (twin == count || twin == carrier))
                        && Slots[i].StepRowsPaired(input, rowGroups, Slots[twin], Input(number, arena, twin, rows, selection).Window(start, end)))
                    {
                        paired |= 1UL << twin;
                        continue;
                    }

                    Slots[i].StepRows(input, rowGroups);
                }
            }

            _rowsFolded += part;
            Unready();
            return;
        }

        // An aggregate folds a batch's ranges in one call. Ranges this short, a key in runs of
        // seven rows, are folded row by row by an aggregate a range costs more than its rows.
        bool shortRanges = (long)_ranges.Count * ShortRange > selected;
        for (int i = 0; i < Slots.Length; i++)
        {
            if (Slots[i].Grows || !Folds(i))
            {
                continue;
            }

            AggregateSlot slot = Slots[i];
            BatchInput input = Input(number, arena, i, rows, selection);
            if (!shortRanges || slot.FoldsRanges(input))
            {
                slot.StepRanges(input, _ranges);
                continue;
            }

            if (!filled)
            {
                _ranges.Spread(_rowGroups.AsSpan(0, rows));

                filled = true;
            }

            slot.StepRows(input, _rowGroups.AsSpan(0, rows));
        }

        _rowsFolded += part;
        Unready();
    }

    /// <summary>
    /// Readies a batch for its fold, once however many steps it takes: the nodes of its columns, the rows an order cannot use
    /// left out, those selected gathered, the filters of the aggregates read. False when no row is left.
    /// </summary>
    private bool Ready(RecordBatch batch)
    {
        int rows = batch.RowCount;
        _selected = Selected.AsTheBatch;
        _batch++;
        _startRow = batch.StartRow;
        CanonicalArena arena = batch.Arena;
        int root = batch.RootIndex;
        ReadOnlySpan<ulong> selection = batch.SelectionWords;
        for (int c = 0; c < _columns.Length; c++)
        {
            _nodes[c] = ComparisonKernels.Unwrap(arena, FilterEvaluator.Resolve(arena, root, _columns[c].Field, rows));
        }

        if (_partFrom > 0 || _partRows < rows)
        {
            Scratch.Grow(ref _narrowed, (rows + 63) >> 6);
            selection = Part(selection, _partFrom, _partFrom + PartOf(batch), _narrowed.AsSpan(0, (rows + 63) >> 6));
            _selected = Selected.Narrowed;
            if (selection.IndexOfAnyExcept(0UL) < 0)
            {
                return false;
            }
        }

        // A row whose key lies past the worst of the top's groups is not grouped, nor folded.
        if (TopFrontier >= 0)
        {
            int words = (rows + 63) >> 6;
            Scratch.Grow(ref _narrowed, words);
            if (Keys!.Narrow(arena, _nodes.AsSpan(0, _keyCount), rows, selection, TopFrontier, Top!.Descending, _narrowed))
            {
                selection = _narrowed.AsSpan(0, words);
                _selected = Selected.Narrowed;
                if (selection.IndexOfAnyExcept(0UL) < 0)
                {
                    return false;
                }
            }
        }

        // On a column's extreme, a row whose value falls short of the worst the top kept changes none
        // of its groups, nor makes one: the extreme is the query's one aggregate.
        if (TopEdge is long edge)
        {
            int words = (rows + 63) >> 6;
            Scratch.Grow(ref _narrowed, words);
            int input = _inputs[0];
            if (ValueFrontier.Narrow(arena, _nodes[input], _columns[input], rows, selection, edge, Top!.Descending, _narrowed))
            {
                selection = _narrowed.AsSpan(0, words);
                _selected = Selected.Narrowed;
                if (selection.IndexOfAnyExcept(0UL) < 0)
                {
                    return false;
                }
            }
        }

        // The kernels of a batch without a selection take a vector of rows at a time, those of one with a selection a row at
        // a time: the rows kept are gathered once, for every slot to read them side by side.
        if (Keys is not null && !selection.IsEmpty && _gathers)
        {
            rows = Gathered(arena, rows, ref selection);
            _selected = selection.IsEmpty ? Selected.All : _selected;
        }

        _masks?.Evaluate(arena, root, rows, selection);
        _readiedRows = rows;
        _readied = true;
        return true;
    }

    /// <summary>The rows of <paramref name="selection"/>, every one when it is empty, from <paramref name="from"/> to <paramref name="to"/>, written into <paramref name="part"/>.</summary>
    private static ReadOnlySpan<ulong> Part(ReadOnlySpan<ulong> selection, int from, int to, Span<ulong> part)
    {
        for (int word = 0; word < part.Length; word++)
        {
            int first = word << 6;
            ulong kept = selection.IsEmpty ? ulong.MaxValue : selection[word];
            kept &= from <= first ? ulong.MaxValue : from - first >= 64 ? 0 : ulong.MaxValue << (from - first);
            kept &= to - first >= 64 ? ulong.MaxValue : to <= first ? 0 : (1UL << (to - first)) - 1;
            part[word] = kept;
        }

        return part;
    }

    /// <summary>Folds the rows into the one group there is: the aggregates that grow first.</summary>
    private void FoldOne(long number, CanonicalArena arena, int rows, ReadOnlySpan<ulong> selection)
    {
        for (int at = 0; at < 2 * Slots.Length; at++)
        {
            int i = at % Slots.Length;
            if (_inputs[i] != Settled && Slots[i].Grows == at < Slots.Length && !_done[i] && Folds(i))
            {
                BatchInput input = Input(number, arena, i, rows, selection);
                while (Slots[i].Folded < rows)
                {
                    int to = Slots[i].Grows ? (int)Math.Min(rows, (long)Slots[i].Folded + _growsBy) : rows;
                    Slots[i].StepRange(input, Slots[i].Folded, to, 0);
                    Slots[i].Folded = to;
                }

                Folded(i);
            }
        }
    }

    /// <summary>
    /// Folds the aggregates whose states grow with the values they meet, each over the whole batch, or as many rows at once as
    /// the memory was found to have room for; one a step was refused room for goes on from the row it stopped at, or from the
    /// first of those. Whether each row's group is written for all of them.
    /// </summary>
    private bool FoldGrowing(long number, CanonicalArena arena, int rows, ReadOnlySpan<ulong> selection, bool ranged)
    {
        bool filled = !ranged || _componentKeys is not null;
        for (int from = 0; from < rows;)
        {
            int to = (int)Math.Min(rows, (long)from + _growsBy);
            from = to;
            for (int i = 0; i < Slots.Length; i++)
            {
                if (!Slots[i].Grows || _done[i] || !Folds(i) || Slots[i].Folded >= to)
                {
                    continue;
                }

                BatchInput input = Input(number, arena, i, rows, selection);
                if (ranged && _growsBy >= rows && Slots[i].Folded == 0 && ((long)_ranges.Count * ShortRange <= rows || Slots[i].FoldsRanges(input)))
                {
                    Slots[i].StepRanges(input, _ranges);
                    Folded(i);
                    continue;
                }

                if (!filled)
                {
                    _ranges.Spread(_rowGroups.AsSpan(0, rows));

                    filled = true;
                }

                Slots[i].StepRows(input.Window(Slots[i].Folded, to), _rowGroups.AsSpan(0, rows));
                if (to == rows)
                {
                    Folded(i);
                }
                else
                {
                    Slots[i].Folded = to;
                }
            }
        }

        return filled;
    }

    /// <summary>
    /// The batch's columns over its selected rows alone, side by side; as they were when one has a form a gather
    /// would have to spread.
    /// </summary>
    /// <returns>The rows to fold: those selected, <paramref name="selection"/> then empty, or the batch's.</returns>
    private int Gathered(CanonicalArena arena, int rows, ref ReadOnlySpan<ulong> selection)
    {
        int columns = _columns.Length;
        for (int c = 0; c < columns; c++)
        {
            if (arena.RecordRef(_nodes[c]).Kind is not (CanonicalKind.Primitive or CanonicalKind.Decimal or CanonicalKind.VarBinView
                or CanonicalKind.Dictionary or CanonicalKind.Bool or CanonicalKind.Constant))
            {
                return rows;
            }
        }

        Scratch.Grow(ref _keptRows, rows);
        int kept = Compute.RowIndices.FromBits(System.Runtime.InteropServices.MemoryMarshal.AsBytes(selection), 0, default, 0, allValid: true, rows, _keptRows.AsSpan(0, rows));
        if (kept == rows)
        {
            // Every row is kept: the columns are side by side as they are.
            selection = default;
            return rows;
        }

        ReadOnlySpan<int> indices = _keptRows.AsSpan(0, kept);
        ReadOnlySpan<ulong> mask = Compute.MaskFilter.IsAccelerated && kept * 8L >= rows ? selection : default;
        Scratch.Grow(ref _gatheredFrom, columns);
        _nodes.AsSpan(0, columns).CopyTo(_gatheredFrom);
        try
        {
            for (int c = 0; c < columns; c++)
            {
                int node = _gatheredFrom[c];
                int same = _gatheredFrom.AsSpan(0, c).IndexOf(node);
                _nodes[c] = same >= 0 ? _nodes[same] : Compute.CanonicalFilter.Apply(arena, node, indices, mask);
            }
        }
        catch (VortexMemoryException)
        {
            // The lane has no room for the rows apart: they are read where they are.
            _gatheredFrom.AsSpan(0, columns).CopyTo(_nodes);
            return rows;
        }

        selection = default;
        return kept;
    }

    /// <summary>
    /// The value of the streaming component each new group holds, and the last one read that is
    /// not null: the component's own index assigns every row, and a group takes the value of the
    /// row that made it.
    /// </summary>
    private int Components(CanonicalArena arena, int rows, ReadOnlySpan<ulong> selection, int groups)
    {
        GroupKeys components = _componentKeys!;
        Scratch.Grow(ref _componentRows, rows);
        _componentRanges.Clear();
        if (components.Assign(arena, _nodes.AsSpan(_streaming, 1), rows, selection, _componentRows, _componentRanges))
        {
            _componentRanges.Spread(_componentRows.AsSpan(0, rows));
        }

        Scratch.GrowKeeping(ref _componentOf, groups);
        if (groups > _componentsKnown)
        {
            _componentOf.AsSpan(_componentsKnown, groups - _componentsKnown).Fill(-1);
            _componentsKnown = groups;
        }

        int nullComponent = components.NullNumber;
        int last = LastValueGroup;
        int first = -1;
        RowCursor cursor = new RowCursor(selection, 0, rows);
        while (cursor.Next(out int row))
        {
            int group = _rowGroups[row];
            int component = _componentRows[row];
            if (_componentOf[group] < 0)
            {
                _componentOf[group] = component;
            }

            if (component != nullComponent)
            {
                last = component;
                first = first < 0 ? component : first;
            }
        }

        int open = Backward ? first : last;
        return open < 0 || nullComponent == open ? LastValueGroup : open;
    }

    /// <summary>The group of the batch's last selected row whose key is not null, its first when read <see cref="Backward"/>; <paramref name="previous"/> when every one is null.</summary>
    private int LastValue(bool ranged, int rows, ReadOnlySpan<ulong> selection, int previous) =>
        ValueGroup(first: Backward, ranged, rows, selection) is >= 0 and int group ? group : previous;

    /// <summary>The group of the batch's <paramref name="first"/> selected row whose key is not null, or of its last; -1 when every one is null.</summary>
    private int ValueGroup(bool first, bool ranged, int rows, ReadOnlySpan<ulong> selection)
    {
        int nullGroup = Keys!.NullNumber;
        if (ranged)
        {
            for (int at = 0; at < _ranges.Count; at++)
            {
                int r = first ? at : _ranges.Count - 1 - at;
                if (_ranges.GroupAt(r) != nullGroup)
                {
                    return _ranges.GroupAt(r);
                }
            }

            return -1;
        }

        for (int at = 0; at < rows; at++)
        {
            int row = first ? at : rows - 1 - at;
            if ((selection.IsEmpty || ((selection[row >> 6] >> (row & 63)) & 1) != 0) && _rowGroups[row] != nullGroup)
            {
                return _rowGroups[row];
            }
        }

        return -1;
    }

    /// <summary>
    /// The rows a range of one group must average for its batch to be folded a range at a time:
    /// below, the call per aggregate and per range outweighs the rows it folds, and the batch is
    /// folded row by row instead.
    /// </summary>
    internal const int ShortRange = 64;

    /// <summary>The aggregate's input over the batch: its column, and the rows the scan kept, or those its filter keeps of them.</summary>
    private BatchInput Input(long number, CanonicalArena arena, int slot, int rows, ReadOnlySpan<ulong> selection)
    {
        int column = _inputs[slot];
        int filter = _filterOf[slot];
        int order = _orders is null ? -1 : _orders[slot];
        return new BatchInput(
            number, arena, column >= 0 ? _nodes[column] : -1, rows, filter < 0 ? selection : _masks!.Selection(filter), _startRow, _settled,
            order >= 0 ? _nodes[order] : -1, Piece);
    }

    /// <summary>Whether the aggregate has rows of the batch to fold: none when its filter keeps none.</summary>
    private bool Folds(int slot) => _filterOf[slot] < 0 || !_masks!.KeepsNone(_filterOf[slot]);

    // Each slot's twin (TwinOf), made at the first batch.
    private int[]? _twins;

    /// <summary>
    /// The slot that folds in <paramref name="slot"/>'s pass (<see cref="AggregateSlot.StepRowsPaired"/>), or
    /// -1: the next one of the same type, the same aggregate over another column, both unfiltered, their
    /// states in the same records, among the first 64 slots; each slot the twin of one at most.
    /// </summary>
    private int TwinOf(int slot)
    {
        if (_twins is null)
        {
            int[] twins = new int[Slots.Length];
            twins.AsSpan().Fill(-1);
            ulong taken = 0;
            for (int i = 0; i < Math.Min(Slots.Length, 64); i++)
            {
                if (((taken >> i) & 1) != 0 || _inputs[i] == Settled || _filterOf[i] >= 0 || Slots[i].Bound is not { } records)
                {
                    continue;
                }

                for (int j = i + 1; j < Math.Min(Slots.Length, 64); j++)
                {
                    if (((taken >> j) & 1) == 0 && _inputs[j] != Settled && _filterOf[j] < 0 && Slots[j].GetType() == Slots[i].GetType()
                        && ReferenceEquals(Slots[j].Bound, records))
                    {
                        twins[i] = j;
                        taken |= (1UL << i) | (1UL << j);
                        break;
                    }
                }
            }

            _twins = twins;
        }

        return _twins[slot];
    }

    /// <summary>
    /// The slot of a count of rows in the records, unfiltered, and the fixed slot that can carry it in its
    /// own pass: unfiltered too, its state in the same record, and when <paramref name="large"/> records
    /// pass the cache, a state of 16 bytes at most (<see cref="CarriedBytes"/>). The carrier is -1 when no
    /// slot can; both are when there is no such count.
    /// </summary>
    private (int Count, int Carrier) CountCarrier(bool large)
    {
        int count = Array.FindIndex(Slots, slot => slot is CountSlot<uint> or CountSlot<long>);
        if (count < 0 || _filterOf[count] >= 0 || Slots[count].Bound is not { } records)
        {
            return (-1, -1);
        }

        for (int i = 0; i < Slots.Length; i++)
        {
            if (i != count && _filterOf[i] < 0 && Slots[i].CarriesCount && ReferenceEquals(Slots[i].Bound, records)
                && (!large || Slots[i].StateBytes <= 16))
            {
                return (count, i);
            }
        }

        return (count, -1);
    }
}
