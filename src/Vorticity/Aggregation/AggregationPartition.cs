using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Compute;
using Vorticity.Execution;
using Vorticity.Expressions;
using Vorticity.Layouts;
using Vorticity.Paging;
using Vorticity.Scanning;
using Vorticity.Types;

namespace Vorticity.Aggregating;
/// <summary>
/// The groups one lane folds its rows into, or one packet's as they are merged: their keys, numbered, and a state of each
/// aggregate a group. The state of its lane's workspace, which the engine has laid out in pages when memory is short.
/// </summary>
/// <remarks>
/// <para>
/// A batch is folded in as many steps as it takes. A step first numbers the groups of the rows and makes room for the state
/// of each, which done twice changes nothing; then folds the aggregates whose states grow with the values they meet, each
/// over the whole batch; then the others, whose states have their room and cannot be refused any. A step that finds no room
/// ends there, and the next one begins where it stopped, on the same table or on an empty one: what was folded is not again.
/// </para>
/// <para>
/// Laid out, the table goes to <see cref="Packets"/>, and starts again from an empty one. A group may then be in several
/// tables, each with a part of its rows; they meet as their packet is merged.
/// </para>
/// </remarks>
internal sealed class AggregationPartition : ISpillable, IDisposable
{
    private readonly ColumnShape[] _columns;
    private readonly int[] _inputs;
    private readonly int _keyCount;
    private readonly int[] _nodes;

    // The column each aggregate takes its points in the order of, or -1; null when none does.
    private readonly int[]? _orders;

    /// <summary>The piece of the source the partition reads now, the range its lane took (<see cref="BatchInput.Piece"/>).</summary>
    internal int Piece { get; set; }

    // The column of distinct sketches of each distinct count's column a batch of states may hold, named at the first.
    private byte[]?[]? _distinctColumns;

    // The names of each measure's columns in a batch of states, made at the first batch.
    private StateNames?[]? _stateNames;

    // The filter of each aggregate, or -1, and the selection of each filter over the batch.
    private readonly int[] _filterOf;
    private readonly FilterMasks? _masks;
    private readonly GroupRanges _ranges = new GroupRanges();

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

    // The source's row the current batch starts at, which a chosen row keeps.
    private long _startRow;

    // What the partition makes its slots from: made again empty once their states are in pages.
    private readonly AggregationPlan _plan;
    private readonly AggregateSlot?[] _settledSlots;
    private readonly ScanSource? _source;

    // The component of a composite key that streams, its own index, the component group of each
    // group and of each row of the batch: what tells a group a later row may still join from one
    // no row to come can.
    private int _streaming = -1;
    private GroupKeys? _componentKeys;
    private readonly GroupRanges _componentRanges = new GroupRanges();
    private ScratchBlock<int> _componentOf;
    private ScratchBlock<int> _componentRows;

    // What following the partition of the next range maps its groups and its component's values with.
    private ScratchBlock<int> _followMap;
    private ScratchBlock<int> _followComponents;

    // The rows the partition folded, and whether its groups had seen SettledRows each at the batch folded.
    private long _rowsFolded;
    private bool _settled = true;

    /// <summary>
    /// The rows a group has seen, on the mean, past which its extremes rarely move: the k-th value is a
    /// new maximum one time in k, which a branch predicts past a few dozen.
    /// </summary>
    private const int SettledRows = 32;

    // The blocks the zone maps settled in the partition's rows, the next to fold and the end.
    private ZoneSettling? _settling;
    private int _settledNext;
    private int _settledEnd;
    private ZoneSettling.Scratch? _settledScratch;

    // The memory of the state, and what its tables take of it; none for a partition outside a query's memory.
    private readonly Workspace? _space;
    private readonly TableArrays? _arrays;
    private bool _begun;
    private bool _disposed;

    // The groups a stream closed, the only ones it gives of the table (Close).
    private Block<int> _closed;
    private int _closedCount;

    // What a stream's table keeps from the rows it took to those it takes after (TryRestart): what its closed groups are read
    // through, and the streaming component's index, of no use while they are.
    private AggregationOutcome? _outcome;
    private GroupKeys? _idleComponents;

    // The groups there were when a table's began to be taken in; -1 between two (TryTakeIn).
    private int _takenFrom = -1;

    // The batch a step left unfinished: its rows and its selection as they were readied, the aggregates folded whole, and
    // whether the batch is folded and only what follows is left.
    private bool _readied;
    private int _readiedRows;
    private Selected _selected;
    private bool[] _done = [];
    private bool _foldedWhole;
    private RecordBatch? _settledBatch;

    // The groups whose component is known (Components).
    private int _componentsKnown;

    // How the table goes to pages, where, and whether it did.
    private PacketWriter? _writer;
    private Packets? _aside;
    private bool _isLaidOut;
    private int _depth;
    private bool _counts;
    private int _shared;
    private bool _chunked;

    // The groups its reader has left to take: those alone go to pages then, in that order.
    private bool _isRead;
    private Block<int> _rest;
    private int _restFrom;
    private int _restTo;

    // The page being absorbed, up to where, and a chunk that lay over several.
    private Block _page;
    private int _pageAt;
    private int _pageUsed;
    private Block _chunk;

    // The states of the chunk being absorbed, read whole or not, and the group here of each of its groups.
    private AggregateSlot[]? _chunkSlots;
    private GroupRecords? _chunkRecords;
    private bool _chunkRead;
    private ScratchBlock<int> _chunkGroups;

    // A group of no row: what a group's later chunks write for the aggregates that went whole with its first.
    private AggregateSlot[]? _none;
    private GroupRecords? _noRecords;

    /// <summary>
    /// A partition of <paramref name="plan"/>'s groups: under <paramref name="work"/>, its state a workspace of that work's.
    /// With <paramref name="streaming"/>, the component of the key whose values close as the rows pass them.
    /// </summary>
    internal AggregationPartition(
        AggregationPlan plan, AggregateSlot?[] settled, ColumnShape[] columns, int[] inputs, bool sorted, int streaming = -1, ScanSource? source = null, KeyFacts? facts = null,
        GroupKeys? keys = null, Work? work = null)
    {
        Work = work;
        _space = work?.Open(this);
        _arrays = _space is null ? null : new TableArrays(_space);
        _plan = plan;
        _settledSlots = settled;
        _source = source;
        _columns = columns;
        _inputs = inputs;
        _orders = plan.TakesOrders ? AggregationEngine.OrderOf(plan, columns) : null;
        _keyCount = plan.Keys.Length;
        _nodes = new int[columns.Length];
        _filterOf = plan.Filters.FilterOf;
        _masks = plan.Filters.Filters.Length > 0 ? new FilterMasks(plan.Filters) : null;
        _gathers = _masks is null && plan.Chosen.Length == 0 && !plan.Ordered;
        _window = plan.FoldWindow is int window and > 0 ? window : int.MaxValue;
        Slots = NewSlots(plan, settled, source, out GroupRecords? records, _arrays);
        Records = records;
        _done = new bool[Slots.Length];
        if (plan.Grouped && keys is null && streaming >= 0 && Few(facts))
        {
            foreach (AggregateSlot slot in Slots)
            {
                slot.FewGroups();
            }
        }

        Keys = keys ?? (plan.Grouped ? plan.CreateKeys(sorted, facts, _arrays) : null);
        Streams = streaming >= 0;
        if (streaming >= 0 && _keyCount > 1)
        {
            _streaming = streaming;
            _componentKeys = AggregationPlan.Single(plan.Keys[streaming], sorted: true);
        }
    }

    /// <summary>What a batch readied for a fold is read through.</summary>
    private enum Selected
    {
        /// <summary>The rows the batch selects.</summary>
        AsTheBatch,

        /// <summary>Fewer: those of <see cref="_narrowed"/>.</summary>
        Narrowed,

        /// <summary>Every row: those selected were gathered.</summary>
        All,
    }

    internal AggregationPlan Plan => _plan;

    /// <summary>The work whose memory it takes; null outside a query's memory.</summary>
    internal Work? Work { get; }

    internal AggregateSlot[] Slots { get; private set; }

    /// <summary>The records the states of a fixed size lie in, a group's side by side; null when no aggregate has one.</summary>
    internal GroupRecords? Records { get; private set; }

    internal GroupKeys? Keys { get; private set; }

    /// <summary>The lanes of the pass, this one among them.</summary>
    internal int Lanes { get; init; } = 1;

    /// <summary>Where the lanes of a pass lay their groups out, all in the same packets; null for a table that is not a lane's.</summary>
    internal PassPackets? Shared { get; set; }

    /// <summary>The groups it holds.</summary>
    internal int GroupCount => Keys?.MetGroups ?? 1;

    /// <summary>Whether part of its groups went to pages.</summary>
    internal bool HasAside => _isLaidOut;

    /// <summary>
    /// Whether the rows of its groups can be read again, as a stream's can, or its holder does without them, an estimate's:
    /// when the memory is short it lets go of all it holds, and says so (<see cref="IsLost"/>), rather than lay it out in pages.
    /// </summary>
    internal bool Streams { get; set; }

    /// <summary>Whether it met the groups its query takes, of which there is nothing more to know: its read ends there.</summary>
    internal bool IsFull => Top is { EndsRead: true } top && Keys!.Count >= top.Kept;

    /// <summary>Whether a stream's table was let go for want of memory: it holds nothing, and takes nothing any more.</summary>
    internal bool IsLost { get; private set; }

    /// <summary>The rows it folded.</summary>
    internal long RowsFolded => _rowsFolded;

    /// <summary>The blocks its tables took one after the other as they grew, their bytes, and those they copied.</summary>
    internal (long Arrays, long Bytes, long Copied) Growth =>
        (_pastGrowth.Arrays + (_arrays?.Handed ?? 0), _pastGrowth.Bytes + (_arrays?.HandedBytes ?? 0), _pastGrowth.Copied + (_arrays?.CopiedBytes ?? 0));

    private (long Arrays, long Bytes, long Copied) _pastGrowth;

    /// <summary>The bytes its keys and its states hold.</summary>
    internal long Footprint => (Keys?.Footprint ?? 0) + (_componentKeys?.Footprint ?? 0) + AggregateSlot.FootprintOf(Slots);

    /// <summary>The bytes of its state, as the engine counts them.</summary>
    internal long Present => _space?.Present ?? Footprint;

    /// <summary>The key blocks grouped by their runs, by their dictionary's codes and row by row, in every table it had.</summary>
    internal (long ByRange, long ByCode, long Hashed) Blocks
    {
        get
        {
            (long range, long code, long hashed) = Keys?.Blocks ?? default;
            return (range + _pastBlocks.ByRange, code + _pastBlocks.ByCode, hashed + _pastBlocks.Hashed);
        }
    }

    private (long ByRange, long ByCode, long Hashed) _pastBlocks;

    /// <summary>
    /// Whether its state can go to pages: its keys and every aggregate have a form that goes there and comes back. A table of
    /// one group goes when its distinct values may be many.
    /// </summary>
    /// <remarks>
    /// The best groups of an order go too: one dropped meanwhile had as many better ones as the query takes, which are in the
    /// pages, so that whatever a group made for it again holds, it is not among the first of them all. The groups first met do
    /// while none was dropped, and every one is kept from then on.
    /// </remarks>
    internal bool CanLayOut
    {
        get
        {
            if ((Top is { FirstMet: true } && HasDropped) || _counts || _chunked || _componentKeys is not null || Keys is { Spills: false } || (Keys is null && !CountsPairs))
            {
                return false;
            }

            for (int i = 0; i < Slots.Length; i++)
            {
                if (_inputs[i] != Settled && !Slots[i].SpillsStates)
                {
                    return false;
                }
            }

            return true;
        }
    }

    /// <summary>Whether an aggregate counts distinct values, which grow without a new group.</summary>
    internal bool CountsPairs => Array.Exists(Slots, static slot => slot.CountsPairs);

    /// <summary>Whether distinct values of it are laid by part: its groups have no count before the shares of every lane are counted.</summary>
    internal bool IsLaid => Array.Exists(Slots, static slot => slot.IsLaid);

    /// <summary>
    /// Whether the distinct values of its groups weigh more than a cut of the groups could divide, and are to be counted a share
    /// at a time: those of the one group of no key, those laid by part, those of a few groups.
    /// </summary>
    internal bool CountsByValue =>
        CountsPairs && (Keys is null || IsLaid || Present / Math.Max(1, Keys.Count) > Math.Min(Work!.PageBytes / 4, HeavyGroup));

    /// <summary>The bytes a group holds on the mean from which its distinct values are better cut than the groups are.</summary>
    private const int HeavyGroup = 4 << 10;

    /// <summary>The lanes of its pass, which take one more as it comes free, between two of its batches; null for a pass on one.</summary>
    internal GrowingLanes? Crew { get; set; }

    /// <summary>The distinct values may be laid by part, the lanes' packets (<see cref="Shared"/>) then settled by value.</summary>
    internal void MayLay()
    {
        _lays = true;
        foreach (AggregateSlot slot in Slots)
        {
            slot.MayLay(Shared!.TakeByValue);
        }
    }

    private bool _lays;

    /// <summary>What comes next is written a share of the values at a time, <paramref name="share"/> now.</summary>
    internal void BeginShare(HashShare share)
    {
        foreach (AggregateSlot slot in Slots)
        {
            slot.BeginShare(share);
        }
    }

    /// <summary>Folds <paramref name="batch"/>, in as many steps as it takes.</summary>
    internal async ValueTask ProcessAsync(RecordBatch batch, CancellationToken cancellationToken)
    {
        if (_space is null)
        {
            Process(batch);
            return;
        }

        int refused = 0;
        long reached = 0;
        while (true)
        {
            using Step step = await _space.StepAsync(cancellationToken);
            if (IsLost || TryProcess(batch))
            {
                FoldMore();
                return;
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
    }

    /// <summary>The times the same rows are refused room before fewer are folded at once.</summary>
    private const int MostRefused = 3;

    /// <summary>The fewest rows an aggregate that grows folds at once.</summary>
    private const int LeastRows = 64;

    // Where the part of the batch being folded starts, and the rows of a part: the whole batch, unless the memory never has
    // room for what all of its rows make; and the rows of a part the aggregates that grow fold at once.
    private int _partFrom;
    private int _partRows = int.MaxValue;
    private int _growsBy = int.MaxValue;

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
    /// room to spare: it places every group again each time, a fifth of a group by of ten million texts on one lane.
    /// </summary>
    private void Widen()
    {
        if (Keys is null || Known < _widenAt)
        {
            return;
        }

        bool isNew = (Known - _knownWidened) * 2L >= _rowsFolded - _rowsWidened;
        (_knownWidened, _rowsWidened) = (Known, _rowsFolded);
        _widenAt = checked((int)Math.Min(int.MaxValue, 4L * Known));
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
        while (_space is not null)
        {
            using Step step = await _space.StepAsync(cancellationToken);
            if (IsLost || TryFinish())
            {
                break;
            }
        }

        if (_space is null)
        {
            Finish();
        }

        ActiveTicks += Stopwatch.GetTimestamp() - started;
        Ranges++;
        GroupsAtEnd = Keys?.MetGroups ?? 1;
    }

    /// <summary>
    /// Absorbs the groups of packet <paramref name="packet"/>, a chunk after the other: a group met before takes the states of
    /// the one absorbed.
    /// </summary>
    internal async ValueTask AbsorbAsync(Packets of, int packet, CancellationToken cancellationToken)
    {
        (Spool? pages, IReadOnlyList<Spool> large) = of.Of(packet);
        while (pages is not null && await AbsorbNextAsync(pages, one: false, cancellationToken).ConfigureAwait(false))
        {
        }

        foreach (Spool spool in large)
        {
            while (await AbsorbNextAsync(spool, one: false, cancellationToken).ConfigureAwait(false))
            {
            }
        }
    }

    /// <summary>
    /// The table stays where it is for its groups to be taken packet by packet, listed by those of
    /// <paramref name="held"/>; or goes to pages, when there will never be room for the list.
    /// </summary>
    internal async ValueTask HoldAsync(HeldTables held, CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                using Step step = await _space!.StepAsync(cancellationToken);
                if (TryHoldIn(held, in step))
                {
                    return;
                }
            }
        }
        catch (VortexMemoryException)
        {
            // Never room for the lists: its groups go to pages, and are merged from there.
            await EmptyAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private bool TryHoldIn(HeldTables held, in Step step)
    {
        _writer ??= new PacketWriter(this);
        try
        {
            if (held.Packets.Runs is null)
            {
                // Listed with the others, the values of a span no row met would each be a group.
                DropUnmet();
            }

            if (held.Packets.Part is >= 0 and int part)
            {
                Keys!.CutBy(part);
            }

            foreach (AggregateSlot slot in held.Packets.ByValue ? Slots : [])
            {
                slot.CutByPart();
            }
        }
        catch (NoRoomException)
        {
            return false;
        }

        if (held.Packets.ByValue)
        {
            Held = held;
            return true;
        }

        if (Known > 0 && !_writer.TryRuns(held.Packets) && !_writer.TryPlace(in step, held.Packets))
        {
            return false;
        }

        Held = held;
        return true;
    }

    /// <summary>The tables this one is merged with where they are, once it is; null for any other.</summary>
    internal HeldTables? Held { get; private set; }

    /// <summary>The bytes of a block of its state, for its writer's lists.</summary>
    internal Span<byte> Bytes(Block block) => _space!.Bytes(block);

    /// <summary>
    /// Takes the groups of packet <paramref name="packet"/> of every table of <paramref name="held"/>, where they are: all of
    /// them, or, when this table finds no room or one of those goes to pages meanwhile, none, and again. A table that goes on
    /// for want of room has the others laid out.
    /// </summary>
    internal async ValueTask TakeHeldAsync(HeldTables held, int packet, CancellationToken cancellationToken)
    {
        for (int again = 0; ; again++)
        {
            if (again == MostAgain)
            {
                await held.LayOutAsync(cancellationToken).ConfigureAwait(false);
            }

            try
            {
                if (await TryTakeHeldAsync(held, packet, cancellationToken).ConfigureAwait(false))
                {
                    return;
                }
            }
            catch (VortexMemoryException) when (again < MostAgain)
            {
                again = MostAgain - 1;
            }
        }
    }

    private async ValueTask<bool> TryTakeHeldAsync(HeldTables held, int packet, CancellationToken cancellationToken)
    {
        // Laid out meanwhile, what it took is let go of: it is in the tables still, or in their pages.
        LeaveOthers(true);
        _isTaking = true;
        _isDropped = false;
        int layouts = held.Layouts;
        for (int i = 0; i < held.Tables.Length;)
        {
            AggregationPartition other = held.Tables[i];
            using (Step step = await _space!.StepAsync(cancellationToken))
            {
                if (_isDropped)
                {
                    return false;
                }

                if (other._space!.TryShare())
                {
                    bool isTaken;
                    try
                    {
                        isTaken = other._writer is null || TryTakeIn(other, other._writer.GroupsOf(packet, ref _heldGroups), isEarlier: false, follows: false);
                    }
                    finally
                    {
                        other._space.EndShare();
                    }

                    if (!isTaken)
                    {
                        Drop();
                        return false;
                    }

                    i++;
                    if (i < held.Tables.Length)
                    {
                        continue;
                    }

                    if (!held.TryTake(packet, layouts))
                    {
                        Drop();
                        return false;
                    }

                    LeaveOthers(false);
                    _isTaking = false;
                    return true;
                }
            }

            // It is being laid out: its pages are to be complete before they are read.
            await other.SettleAsync(cancellationToken).ConfigureAwait(false);
        }

        return true;
    }

    /// <summary>
    /// Takes the groups of the tables <paramref name="held"/>, and their states but the distinct values, which are counted a
    /// share at a time (<see cref="CountHeldAsync"/>): the number here of each table's groups, none for one that went to pages.
    /// </summary>
    internal async ValueTask<int[][]> TakeStatesAsync(HeldTables held, CancellationToken cancellationToken)
    {
        int[][] maps = new int[held.Tables.Length][];
        for (int again = 0; ; again++)
        {
            if (again == MostAgain)
            {
                await held.LayOutAsync(cancellationToken).ConfigureAwait(false);
            }

            await EndPassAsync(last: true, cancellationToken).ConfigureAwait(false);
            LeaveOthers(true);
            int layouts = held.Layouts;
            int taken = 0;
            while (taken < maps.Length && await TryTakeGroupsAsync(held.Tables[taken], cancellationToken).ConfigureAwait(false) is { } map)
            {
                maps[taken++] = map;
            }

            if (taken == maps.Length && held.TryTakeStates(layouts))
            {
                LeaveOthers(false);
                return maps;
            }

            using Step step = await _space!.StepAsync(cancellationToken);
            Drop();
        }
    }

    /// <summary>The number here of each group of <paramref name="other"/>, taken in where it is; null when this table found no room.</summary>
    private async ValueTask<int[]?> TryTakeGroupsAsync(AggregationPartition other, CancellationToken cancellationToken)
    {
        while (true)
        {
            using (Step step = await _space!.StepAsync(cancellationToken))
            {
                if (other._space!.TryShare())
                {
                    try
                    {
                        ReadOnlySpan<int> all = other.Known == 0 ? default : other.Every();
                        return TryTakeIn(other, all, isEarlier: false, follows: false) ? [.. _followMap.AsSpan(0, all.Length)] : null;
                    }
                    finally
                    {
                        other._space.EndShare();
                    }
                }
            }

            await other.SettleAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The groups of <paramref name="whole"/>, under the numbers they have there, without their states: for shares of their
    /// values to be counted here.
    /// </summary>
    internal async ValueTask NumberAsAsync(AggregationPartition whole, CancellationToken cancellationToken)
    {
        await whole.PinAsync(cancellationToken).ConfigureAwait(false);
        while (true)
        {
            using Step step = await _space!.StepAsync(cancellationToken);
            try
            {
                Begin();
                if (whole.Keys is { } keys)
                {
                    ReadOnlySpan<int> all = whole.Every();
                    Scratch.Grow(ref _followMap, Math.Max(1, all.Length));
                    keys.MergeInto(Keys!, all, _followMap.AsSpan(0, all.Length));
                }

                EnsureGroups(Keys?.Count ?? 1);
                return;
            }
            catch (NoRoomException)
            {
                // Numbered again at the next step, those there are as they were.
                continue;
            }
        }
    }

    /// <summary>
    /// Adds the distinct values of packet <paramref name="packet"/> of the tables <paramref name="held"/>, where they are, the
    /// groups of table <c>t</c> under the numbers <c>maps[t]</c> has: all of them, or none and again, as <see cref="TakeHeldAsync"/>.
    /// </summary>
    internal async ValueTask CountHeldAsync(HeldTables held, int packet, int[][] maps, CancellationToken cancellationToken)
    {
        HashShare share = held.Packets.ShareOf(packet);
        ShareFrom(share.Bits);
        for (int again = 0; ; again++)
        {
            if (again == MostAgain || PacketParts.IsLarge(held.Packets, packet, Work!))
            {
                // Its pages alone are cut in smaller shares: what the tables have of it goes with them.
                await held.LayOutAsync(cancellationToken).ConfigureAwait(false);
            }

            int layouts = held.Layouts;
            bool isRefused = false;
            try
            {
                for (int i = 0; i < maps.Length && !isRefused;)
                {
                    AggregationPartition other = held.Tables[i];
                    using (Step step = await _space!.StepAsync(cancellationToken))
                    {
                        if (other._space!.TryShare())
                        {
                            try
                            {
                                isRefused = other.Known > 0 && !TryCountShare(other, maps[i], share);
                            }
                            finally
                            {
                                other._space.EndShare();
                            }

                            i++;
                            continue;
                        }
                    }

                    await other.SettleAsync(cancellationToken).ConfigureAwait(false);
                }
            }
            catch (VortexMemoryException) when (again < MostAgain)
            {
                isRefused = true;
                again = MostAgain - 1;
            }

            if (!isRefused && held.TryTake(packet, layouts))
            {
                return;
            }

            foreach (AggregateSlot slot in Slots)
            {
                slot.DropShare();
            }
        }
    }

    private bool TryCountShare(AggregationPartition other, ReadOnlySpan<int> map, HashShare share)
    {
        try
        {
            for (int i = 0; i < Slots.Length; i++)
            {
                if (Slots[i].CountsPairs)
                {
                    Slots[i].MergeShare(other.Slots[i], map, share);
                }
            }

            return true;
        }
        catch (NoRoomException)
        {
            return false;
        }
    }

    // The times a packet is taken again from tables where they are before they are laid out: it grew past what the memory has
    // twice, and from their pages it can be cut.
    private const int MostAgain = 2;

    /// <summary>Until nobody lays the table out; or at once, behind the flows that wait for a core, when it was held for an instant.</summary>
    private async ValueTask SettleAsync(CancellationToken cancellationToken)
    {
        if (!_space!.IsGiving)
        {
            await Execution.Lanes.YieldBehind();
            return;
        }

        using Step step = await _space!.StepAsync(cancellationToken);
    }

    /// <summary>What is merged into the table stays as it is where it comes from, or no more (<see cref="AggregateSlot.LeavesOther"/>).</summary>
    private void LeaveOthers(bool leaves)
    {
        foreach (AggregateSlot slot in Slots)
        {
            slot.LeavesOther = leaves;
        }
    }

    /// <summary>What the table took of others is let go of, within a step: it is taken again.</summary>
    private void Drop()
    {
        ReturnTables();
        Renew(goesOn: false);
        _done.AsSpan().Clear();
        _isDropped = true;
    }

    // The groups of the packet in a table that numbers its values whole.
    private ScratchBlock<int> _heldGroups;

    // Whether the table takes groups of tables that keep them until it has them all, and whether it was let go of meanwhile.
    private bool _isTaking;
    private bool _isDropped;

    /// <summary>
    /// The next chunk of <paramref name="aside"/>, which a table read laid out in order, in place of the groups held; false past
    /// the last.
    /// </summary>
    internal async ValueTask<bool> NextChunkAsync(Packets aside, CancellationToken cancellationToken)
    {
        using (Step step = await _space!.StepAsync(cancellationToken))
        {
            _isRead = false;
            _chunked = true;
            ReturnTables();
            Renew();
            Array.ForEach(Slots, static slot => slot.PassDone(last: true));
        }

        return aside.Of(0).Pages is { } pages && await AbsorbNextAsync(pages, one: true, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Lays out what is left of the table: no row and no group is to come.</summary>
    internal ValueTask EmptyAsync(CancellationToken cancellationToken) => _space!.EmptyAsync(cancellationToken);

    /// <summary>
    /// The table stays in memory, read outside any step, until <see cref="Unpin()"/>: its groups alone, those of a span no row met
    /// dropped. The lane that calls this is the one that reads it from then on.
    /// </summary>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <param name="keepsUnmet">Whether those of a span no row met stay for now: whoever reads it leaves them out.</param>
    internal async ValueTask PinAsync(CancellationToken cancellationToken, bool keepsUnmet = false)
    {
        if (_space is null)
        {
            return;
        }

        while (true)
        {
            using Step step = await _space.StepAsync(cancellationToken);
            try
            {
                Begin();
                if (!keepsUnmet)
                {
                    DropUnmet();
                }

                _space.IsPinned = true;
                return;
            }
            catch (NoRoomException)
            {
                // Dropped at the next step.
                continue;
            }
        }
    }

    /// <summary>The table may be laid out again, whole: nobody chose among its groups.</summary>
    internal void Unpin()
    {
        if (_space is not null)
        {
            _isRead = false;
            _space.IsPinned = false;
        }
    }

    /// <summary>
    /// The table is read no more until it is pinned again: it may go meanwhile, the groups <paramref name="from"/> to
    /// <paramref name="to"/> of <paramref name="groups"/>, which are left to read, and no other.
    /// </summary>
    internal void Unpin(Block<int> groups, int from, int to)
    {
        if (_space is not null)
        {
            (_isRead, _rest, _restFrom, _restTo) = (true, groups, from, to);
            _space.IsPinned = false;
        }
    }

    /// <summary>
    /// Where the groups that went to pages are, for who reads or merges them from now on; null when none went. Of a table that
    /// is pinned, or empty: another may be on its way there.
    /// </summary>
    internal Packets? TakeAside()
    {
        Packets? aside = _isLaidOut ? _aside : null;
        _aside = null;
        _isLaidOut = false;
        return aside;
    }


    /// <summary>Part of the groups of <paramref name="other"/>, which this table takes in, went to the pages both share.</summary>
    internal void SharesAside(AggregationPartition other) => _isLaidOut |= other._isLaidOut;

    /// <summary>
    /// The distinct values of one share are counted, and forgotten; after the <paramref name="last"/> share, the counts are all
    /// that is left of them.
    /// </summary>
    internal async ValueTask EndPassAsync(bool last, CancellationToken cancellationToken)
    {
        while (true)
        {
            using Step step = await _space!.StepAsync(cancellationToken);
            try
            {
                Begin();
                EndPass(last);
                return;
            }
            catch (NoRoomException)
            {
                // Begun at the next step.
                continue;
            }
        }
    }

    private void EndPass(bool last)
    {
        foreach (AggregateSlot slot in Slots)
        {
            slot.PassDone(last);
        }
    }

    /// <summary>The values to come are those of one share of <paramref name="bits"/> bits. Of a table that holds none.</summary>
    internal void ShareFrom(int bits)
    {
        _shared = bits;
        Array.ForEach(Slots, slot => slot.ShareFrom(bits));
    }

    /// <summary>
    /// An empty table of the same groups for a packet of <paramref name="of"/>: one that outgrows the memory is cut by the bits
    /// of the hash past those. With <paramref name="counts"/>, one that counts share after share of the values, and stays.
    /// </summary>
    /// <param name="of">The packets.</param>
    /// <param name="counts">Whether it counts the values of shares, one after the other.</param>
    /// <param name="packet">The one it is for, when they are runs of values.</param>
    internal AggregationPartition ForPacket(Packets of, bool counts = false, int packet = 0)
    {
        AggregationPartition table = Alike();
        if (of.Runs is { } runs)
        {
            table.Keys = Keys!.ForRun(runs, packet, table._arrays);
        }

        table._depth = of.ByValue || of.Part >= 0 ? 0 : of.Depth + of.Bits;
        table._counts = counts;
        if (counts)
        {
            foreach (AggregateSlot slot in table.Slots)
            {
                slot.CountShares(isOne: table.Keys is null);
            }
        }

        return table;
    }

    /// <summary>An empty table that cuts share <paramref name="share"/> of the values of <paramref name="of"/> again.</summary>
    internal AggregationPartition ForPacket(Packets of, int share)
    {
        AggregationPartition table = Alike();
        HashShare cut = of.ShareOf(share);
        table._aside = new Packets(Work!, Packets.DeeperBits, cut.Bits, cut.Prefix, byValue: true);
        table.ShareFrom(cut.Bits);
        return table;
    }


    /// <summary>What the operators read of the groups it holds, all of them, pinned or within a step.</summary>
    internal AggregationOutcome Outcome(Room? room)
    {
        if (_closed.IsDefault)
        {
            return AggregationOutcome.Of(_plan, Slots, Keys, room, _chunked);
        }

        _outcome = _outcome is { IsCurrent: true } last ? last : AggregationOutcome.Of(this);
        _outcome.Take(_closed.AsSpan(0, _closedCount), room);
        return _outcome;
    }

    /// <summary>
    /// The stream is done with the table, but for <paramref name="groups"/>, which are complete and all it gives, in that order:
    /// the open ones were taken in by the table of the rows to come. It is laid out in pages like any other from here on.
    /// </summary>
    /// <remarks>Of a table that is pinned.</remarks>
    internal void Close(ReadOnlySpan<int> groups)
    {
        _closed = Buffers.Blocks.Rent<int>(groups.Length);
        _closedCount = groups.Length;
        groups.CopyTo(_closed);
        Streams = false;
        (_componentKeys, _idleComponents) = (null, _componentKeys);
    }

    /// <summary>
    /// Empties the table of a stream whose closed groups were all given, for the rows to come: a batch then costs no object, the
    /// blocks of the last one serve it. False when it went to pages, or holds more than a page, which serves others better.
    /// </summary>
    internal bool TryRestart()
    {
        if (_space is not { } space || _disposed || !space.TryHold())
        {
            return false;
        }

        try
        {
            if (_isLaidOut || Present > Work!.PageBytes)
            {
                return false;
            }

            Buffers.Blocks.Return(_closed);
            _closed = default;
            (_isRead, _rest) = (false, default);
            Keep([], carry: false);
            _idleComponents?.Keep([]);
            (_componentKeys, _idleComponents) = (_idleComponents, null);
            _componentsKnown = 0;
            _edges.Clear();
            LastValueGroup = -1;
            Front = -1;
            Streams = true;
            return true;
        }
        finally
        {
            space.EndHold();
        }
    }

    /// <summary>
    /// The table goes on with the rows <paramref name="before"/> was at, whose counts it adds to its own: the blocks settled ahead
    /// of them. Its key blocks come with the groups it takes in (<see cref="TakeInAsync"/>).
    /// </summary>
    internal void GoOn(AggregationPartition before)
    {
        (_settling, _settledNext, _settledEnd) = (before._settling, before._settledNext, before._settledEnd);
        _rowsFolded = before._rowsFolded;
        ActiveTicks = before.ActiveTicks;

        // Less what a table that took other rows before counts already (TryRestart).
        (_pastGrowth, _pastBlocks) = (default, default);
        (long arrays, long bytes, long copied) = Growth;
        (long grown, long grownBytes, long grownCopied) = before.Growth;
        _pastGrowth = (grown - arrays, grownBytes - bytes, grownCopied - copied);
        (long range, long code, long hashed) = Blocks;
        _pastBlocks = (-range, -code, -hashed);
    }

    /// <summary>Takes the groups of <paramref name="other"/>, a lane's that is pinned and read no more, which is let go of.</summary>
    internal async ValueTask MergeAsync(AggregationPartition other, CancellationToken cancellationToken)
    {
        await TakeInAsync(other, groups: null, isEarlier: false, cancellationToken).ConfigureAwait(false);
        other.Dispose();
    }

    /// <summary>
    /// Takes <paramref name="groups"/> of <paramref name="other"/> in, every one by default, in as many steps as it takes: each
    /// becomes the group of its key here, the new ones numbered after those there were, in the order given. A stream's table
    /// also takes the last value the other met.
    /// </summary>
    /// <param name="other">A table that is pinned.</param>
    /// <param name="groups">Some of its groups, ascending; null for all.</param>
    /// <param name="isEarlier">Whether its rows came before this one's, rather than after.</param>
    /// <param name="cancellationToken">Cancels the waits for memory.</param>
    internal async ValueTask TakeInAsync(AggregationPartition other, BlockSlice<int>? groups, bool isEarlier, CancellationToken cancellationToken)
    {
        if (_space is null)
        {
            _ = TryTakeIn(other, groups is { } all ? all.Span : other.Every(), isEarlier);
            return;
        }

        // Pinned, it is this lane that reads it from here on.
        other._space?.Use();

        while (true)
        {
            using Step step = await _space.StepAsync(cancellationToken);
            if (IsLost || TryTakeIn(other, groups is { } some ? some.Span : other.Every(), isEarlier))
            {
                return;
            }
        }
    }

    /// <summary>Gives everything back: its tables to the pool, and what it holds to the engine.</summary>
    public void Dispose() => _ = TryEnd();

    /// <summary>
    /// <see cref="Dispose"/>; false when it is being laid out meanwhile: the groups its reader chose are still read then, and
    /// their block goes back to no pool.
    /// </summary>
    internal bool TryEnd()
    {
        if (_space is not { } space)
        {
            Release();
            return true;
        }

        bool atRest = !_disposed && space.TryHold();
        _disposed = true;
        if (atRest)
        {
            // Nobody lays it out meanwhile: its blocks serve the next query. Otherwise they go with who does.
            Release();
            space.EndHold();
        }

        space.Dispose();
        return atRest;
    }

    /// <inheritdoc/>
    bool ISpillable.ToPages(in Step step)
    {
        if (_disposed || _writer is not { IsUnderWay: true })
        {
            if (Streams && !_disposed)
            {
                // Its rows are read again by a pass that lays its groups out.
                ReturnTables();
                Renew();
                IsLost = true;
                return true;
            }

            if (_disposed || !CanLayOut)
            {
                return true;
            }

            if (_isTaking)
            {
                Drop();
                return true;
            }

            if (Known == 0)
            {
                // No group has a state: the keys met are met again.
                ReturnTables();
                Renew();
                return true;
            }

            if (_isRead && _restFrom >= _restTo)
            {
                // Its reader has every group: nothing of it is to come back.
                Emptied();
                return true;
            }

            if (_isRead)
            {
                // Its groups are complete: of the distinct values, the counts are all its reader wants.
                EndPass(last: true);
            }
        }

        _writer ??= new PacketWriter(this);
        return _writer.Write(in step, _aside ??= NewAside());
    }

    /// <summary>
    /// The groups that go to pages, when not all of them do: those left to read, in their order; or those of a span some row
    /// met. A block of the pool, which the caller gives back.
    /// </summary>
    internal Block<int> ToLayOut()
    {
        if (_isRead)
        {
            Block<int> rest = Buffers.Blocks.Rent<int>(_restTo - _restFrom);
            _rest.AsSpan(_restFrom, _restTo - _restFrom).CopyTo(rest);
            return rest;
        }

        return Keys?.Met(out int count) is { IsDefault: false } met ? met.WithLength(count) : default;
    }

    /// <summary>The table is laid out: it starts again from an empty one, which hashes its keys.</summary>
    internal void Emptied()
    {
        _isLaidOut = true;
        (long range, long code, long hashed) = Keys?.Blocks ?? default;
        _pastBlocks = (_pastBlocks.ByRange + range, _pastBlocks.ByCode + code, _pastBlocks.Hashed + hashed);
        _top = Top is { FirstMet: true } ? null : _top;
        ReturnTables();
        Renew();
    }

    /// <summary>
    /// How many of <paramref name="groups"/>, from the first on, have fewer distinct values than <paramref name="most"/> bytes
    /// of them: all, or those before one that goes alone.
    /// </summary>
    internal int FirstHeavy(ReadOnlySpan<int> groups, int most)
    {
        foreach (AggregateSlot slot in Slots)
        {
            if (!slot.CountsPairs)
            {
                continue;
            }

            for (int i = 0; i < groups.Length; i++)
            {
                if (slot.PairBytes(groups[i]) > most)
                {
                    groups = groups[..i];
                }
            }
        }

        return groups.Length;
    }

    /// <summary>Writes the keys of <paramref name="groups"/>, then their states, an aggregate after the other: what <see cref="AbsorbAsync"/> takes back.</summary>
    internal void WriteChunk(ReadOnlySpan<int> groups, SpillBuffer buffer)
    {
        Keys?.WriteKeys(groups, buffer);
        Records?.Write(groups, buffer);
        for (int i = 0; i < Slots.Length; i++)
        {
            if (_inputs[i] != Settled && Slots[i].StateBytes == 0)
            {
                Slots[i].WriteStates(groups, buffer);
            }
        }
    }

    /// <summary>
    /// Writes one group whose distinct values go in several chunks: its key; its other states with <paramref name="states"/>,
    /// or those of no row; and of the values of <paramref name="share"/>, <paramref name="most"/> bytes an aggregate, from
    /// where <paramref name="cursors"/> say.
    /// </summary>
    /// <returns>Whether values are left, for another chunk.</returns>
    internal bool WriteSome(int group, SpillBuffer buffer, HashShare share, bool states, int most, Span<long> cursors)
    {
        ReadOnlySpan<int> one = [group];
        Keys?.WriteKeys(one, buffer);
        if (!states && _none is null)
        {
            _none = NewSlots(_plan, _settledSlots, _source, out _noRecords);
            Array.ForEach(_none, static slot => slot.EnsureGroups(1));
            _noRecords?.EnsureGroups(1);
        }

        if (states)
        {
            Records?.Write(one, buffer);
        }
        else
        {
            _noRecords?.Write([0], buffer);
        }

        bool more = false;
        for (int i = 0; i < Slots.Length; i++)
        {
            if (_inputs[i] == Settled || Slots[i].StateBytes != 0)
            {
                continue;
            }

            if (Slots[i].CountsPairs)
            {
                Slots[i].WriteSome(group, buffer, share, most, ref cursors[i]);
                more |= cursors[i] >= 0;
            }
            else if (states)
            {
                Slots[i].WriteStates(one, buffer);
            }
            else
            {
                _none![i].WriteStates([0], buffer);
            }
        }

        return more;
    }

    /// <summary>What a table that never goes to pages alone knows before its first step: a table of one group makes its state then.</summary>
    private void Begin()
    {
        if (_begun)
        {
            return;
        }

        if (Keys is null)
        {
            for (int i = 0; i < Slots.Length; i++)
            {
                if (_inputs[i] != Settled)
                {
                    Slots[i].Ungrouped();
                }
            }

            EnsureGroups(1);
        }

        _begun = true;
    }

    internal AggregationPartition Alike() =>
        new AggregationPartition(_plan, _settledSlots, _columns, _inputs, sorted: false, source: _source, keys: Keys?.ForSpill(null), work: Work).Hashed();

    /// <summary>Its keys in the memory of its own state, before it has any.</summary>
    private AggregationPartition Hashed()
    {
        Keys = Keys?.ForSpill(_arrays);
        return this;
    }

    /// <summary>
    /// Empty tables in the place of those that went. A batch, or a merge, may be halfway: what the states that count how far
    /// they went took of it went with them, and the new ones go on from there.
    /// </summary>
    /// <param name="goesOn">Whether what was halfway goes on; false for what begins again.</param>
    private void Renew(bool goesOn = true)
    {
        AggregateSlot[] gone = Slots;
        Slots = NewSlots(_plan, _settledSlots, _source, out GroupRecords? records, _arrays);
        for (int i = 0; i < gone.Length; i++)
        {
            if (goesOn)
            {
                Slots[i].GoOn(gone[i]);
            }

            Slots[i].ShareFrom(_shared);
        }

        Records = records;
        if (_lays)
        {
            MayLay();
        }

        Keys = Keys?.ForSpill(_arrays);
        _begun = false;
        Known = 0;
        _takenFrom = -1;
        _twins = null;

        // What the top knew of the groups by their numbers. The next one met may have rows in the pages: it stays open.
        LastValueGroup = -1;
        TopFrontier = -1;
        JudgedGroups = 0;
        _edges.Clear();
        _opening = Top is { Closed: true };
    }

    /// <summary>
    /// Where the table goes: the lanes' packets; for one being read, its groups in order; for one being merged, packets by the
    /// bits of the hash past its own, or shares of the values of its groups when these weigh more than a cut of the groups
    /// could divide.
    /// </summary>
    private Packets NewAside()
    {
        if (_isRead)
        {
            // Its reader's alone, whatever the lanes of its pass share: it finds what it had not read, in its order.
            return new Packets(Work!, bits: 0, isInOrder: true);
        }

        if (Shared is { } shared)
        {
            return shared.For(this);
        }

        return CountsByValue ? new Packets(Work!, Packets.DeeperBits, byValue: true) : new Packets(Work!, Packets.DeeperBits, _depth);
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

    private bool TryFinish()
    {
        try
        {
            Begin();
            Finish();
            return true;
        }
        catch (NoRoomException)
        {
            return false;
        }
    }

    /// <summary>Absorbs the next page of <paramref name="spool"/>, or with <paramref name="one"/> its next chunk; false past the last.</summary>
    private async ValueTask<bool> AbsorbNextAsync(Spool spool, bool one, CancellationToken cancellationToken)
    {
        if (_page.IsEmpty)
        {
            SpooledPage page = await spool.TakeAsync(_space!, cancellationToken).ConfigureAwait(false);
            if (page.IsNone)
            {
                return false;
            }

            (_page, _pageUsed, _pageAt) = (page.Page, page.Used, 0);
        }

        while (!_page.IsEmpty)
        {
            (int length, int groups) = (0, 0);
            using (Step step = await _space!.StepAsync(cancellationToken))
            {
                if (TryAbsorb(in step, one, out length, out groups) && one)
                {
                    return true;
                }
            }

            if (length > 0)
            {
                await AbsorbLargeAsync(spool, length, groups, cancellationToken).ConfigureAwait(false);
                if (one)
                {
                    return true;
                }
            }
        }

        return true;
    }

    /// <summary>
    /// Absorbs what it can of the page, or one chunk of it; whether one was. A chunk that goes on past the page is left, its
    /// <paramref name="length"/> and its <paramref name="groups"/> told.
    /// </summary>
    private bool TryAbsorb(in Step step, bool one, out int length, out int groups)
    {
        bool absorbed = false;
        length = 0;
        groups = 0;
        try
        {
            Begin();
            while (_pageAt < _pageUsed && !(one && absorbed))
            {
                ReadOnlySpan<byte> page = step.Span(_page)[_pageAt.._pageUsed];
                int bytes = MemoryMarshal.Read<int>(page);
                int count = MemoryMarshal.Read<int>(page[sizeof(int)..]);
                if (Packets.ChunkHead + (long)bytes > page.Length)
                {
                    (length, groups) = (bytes, count);
                    return absorbed;
                }

                AbsorbChunk(page.Slice(Packets.ChunkHead, bytes), count);
                absorbed = true;
                _pageAt += Packets.ChunkHead + bytes;
            }
        }
        catch (NoRoomException)
        {
            return absorbed;
        }

        if (_pageAt == _pageUsed)
        {
            step.Return(ref _page);
        }

        return absorbed;
    }

    /// <summary>Absorbs a chunk that lies over several pages, from the one held on: brought together first.</summary>
    private async ValueTask AbsorbLargeAsync(Spool spool, int length, int groups, CancellationToken cancellationToken)
    {
        while (_chunk.IsEmpty)
        {
            using Step step = await _space!.StepAsync(cancellationToken);
            _ = step.TryRent(length, out _chunk);
        }

        _pageAt += Packets.ChunkHead;
        for (int at = 0; at < length;)
        {
            if (_page.IsEmpty)
            {
                SpooledPage page = await spool.TakeAsync(_space!, cancellationToken).ConfigureAwait(false);
                (_page, _pageUsed, _pageAt) = (page.Page, page.Used, 0);
            }

            using Step step = await _space!.StepAsync(cancellationToken);
            int copied = Math.Min(length - at, _pageUsed - _pageAt);
            step.Span(_page).Slice(_pageAt, copied).CopyTo(step.Span(_chunk)[at..]);
            at += copied;
            _pageAt += copied;
            if (_pageAt == _pageUsed)
            {
                step.Return(ref _page);
            }
        }

        while (!_chunk.IsEmpty)
        {
            using Step step = await _space!.StepAsync(cancellationToken);
            try
            {
                Begin();
                AbsorbChunk(step.Span(_chunk), groups);
                step.Return(ref _chunk);
            }
            catch (NoRoomException)
            {
                // Absorbed at the next step, from where this one stopped.
                continue;
            }
        }
    }

    /// <summary>
    /// Merges the <paramref name="count"/> groups <paramref name="bytes"/> hold. Refused room halfway, the same chunk comes
    /// again: its keys are met again, and the aggregates merged are not a second time.
    /// </summary>
    private void AbsorbChunk(ReadOnlySpan<byte> bytes, int count)
    {
        SpillReader reader = new SpillReader(bytes);
        Scratch.Grow(ref _chunkGroups, count);
        Span<int> into = _chunkGroups.AsSpan(0, count);
        if (Keys is null)
        {
            into.Clear();
        }
        else
        {
            Keys.ReadKeys(ref reader, into);
        }

        EnsureGroups(Keys?.Count ?? 1);
        if (!_chunkRead)
        {
            _chunkSlots ??= NewSlots(_plan, _settledSlots, _source, out _chunkRecords, _arrays);
            AggregateSlot[] read = _chunkSlots;
            _chunkRecords?.Read(ref reader, count);
            for (int i = 0; i < read.Length; i++)
            {
                if (_inputs[i] != Settled && read[i].StateBytes == 0)
                {
                    read[i].Clear();
                    if (_chunked)
                    {
                        read[i].PassDone(last: true);
                    }

                    read[i].ReadStates(ref reader, count);
                }
            }

            _chunkRead = true;
        }

        MergeStates(_chunkSlots!, records: null, Numbers.Upto(count), into);
        _chunkRead = false;
    }

    /// <summary>All its groups, for <see cref="TryTakeIn"/>.</summary>
    private ReadOnlySpan<int> Every()
    {
        int[]? numbers = null;
        return Numbers.Upto(Keys?.Count ?? 1, ref numbers);
    }

    /// <summary>
    /// Takes the groups <paramref name="from"/> of <paramref name="other"/>, within a step of this table; false when it is
    /// refused room, to be made again. With <paramref name="follows"/>, a stream's, the last value the other met too.
    /// </summary>
    private bool TryTakeIn(AggregationPartition other, ReadOnlySpan<int> from, bool isEarlier, bool follows = true)
    {
        if (from.IsEmpty)
        {
            return true;
        }

        try
        {
            Begin();
            Scratch.Grow(ref _followMap, from.Length);
            Span<int> map = _followMap.AsSpan(0, from.Length);
            if (Keys is null)
            {
                map[0] = 0;
            }
            else
            {
                _takenFrom = _takenFrom < 0 ? Keys.Count : _takenFrom;
                other.Keys!.MergeInto(Keys, from, map);
            }

            EnsureGroups(Keys?.Count ?? 1);
            MergeStates(other.Slots, other.Records, from, map);
            if (follows && (_streaming >= 0 || other.LastValueGroup >= 0))
            {
                TakeLastValue(other, from, map, isEarlier);
            }

            _pastBlocks = (_pastBlocks.ByRange + other._pastBlocks.ByRange, _pastBlocks.ByCode + other._pastBlocks.ByCode, _pastBlocks.Hashed + other._pastBlocks.Hashed);
            _takenFrom = -1;
            return true;
        }
        catch (NoRoomException)
        {
            return false;
        }
    }

    /// <summary>
    /// The last value met once the groups <paramref name="from"/> of <paramref name="other"/> are the groups
    /// <paramref name="map"/> here, and the component of each: the other's, whose rows came after, or before
    /// (<paramref name="isEarlier"/>) when this table met none.
    /// </summary>
    private void TakeLastValue(AggregationPartition other, ReadOnlySpan<int> from, ReadOnlySpan<int> map, bool isEarlier)
    {
        if (_componentKeys is null)
        {
            int at = other.LastValueGroup < 0 ? -1 : from.IndexOf(other.LastValueGroup);
            int last = at < 0 ? -1 : map[at];
            if (isEarlier)
            {
                // A value this table did not meet comes before every one it did, and took the last number.
                Front = last >= _takenFrom ? last : -1;
                LastValueGroup = LastValueGroup < 0 ? last : LastValueGroup;
                return;
            }

            LastValueGroup = last < 0 ? LastValueGroup : last;
            return;
        }

        // The values of the component the groups hold, and no other: those of the groups a stream gave are not to come again.
        GroupKeys components = other._componentKeys!;
        Scratch.Grow(ref _followComponents, components.Count);
        Span<int> taken = _followComponents.AsSpan(0, components.Count);
        if (from.Length == other.Keys!.Count)
        {
            components.MergeInto(_componentKeys, Numbers.Upto(taken.Length), taken);
        }
        else
        {
            taken.Fill(-1);
            foreach (int group in from)
            {
                taken[other._componentOf[group]] = 0;
            }

            for (int c = 0; c < taken.Length; c++)
            {
                if (taken[c] == 0)
                {
                    components.MergeInto(_componentKeys, [c], taken.Slice(c, 1));
                }
            }
        }

        Scratch.GrowKeeping(ref _componentOf, Keys!.Count);
        for (int i = 0; i < from.Length; i++)
        {
            if (map[i] >= _takenFrom)
            {
                _componentOf[map[i]] = taken[other._componentOf[from[i]]];
            }
        }

        _componentsKnown = Keys.Count;
        int met = other.LastValueGroup < 0 ? -1 : taken[other.LastValueGroup];
        LastValueGroup = met < 0 ? LastValueGroup : met;
    }

    /// <summary>
    /// Merges the states of groups <paramref name="from"/> of <paramref name="other"/> into <paramref name="into"/>: those that
    /// grow first, each marked once merged, for the next attempt to pass over. The others' lie in <paramref name="records"/>.
    /// </summary>
    private void MergeStates(AggregateSlot[] other, GroupRecords? records, ReadOnlySpan<int> from, ReadOnlySpan<int> into)
    {
        for (int i = 0; i < Slots.Length; i++)
        {
            if (_inputs[i] != Settled && Slots[i].Grows && !_done[i])
            {
                int merged = Slots[i].Folded;
                Slots[i].MergeFrom(other[i], from[merged..], into[merged..]);
                Slots[i].Folded = 0;
                _done[i] = true;
            }
        }

        // Refused nothing any more. The records of the other's groups lie all over its table: asked of the caches a few at a time.
        while (!from.IsEmpty)
        {
            int count = Math.Min(MergedAtOnce, from.Length);
            records?.Fetch(from[..count]);
            for (int i = 0; i < Slots.Length; i++)
            {
                if (_inputs[i] != Settled && !Slots[i].Grows)
                {
                    Slots[i].MergeFrom(other[i], from[..count], into[..count]);
                }
            }

            from = from[count..];
            into = into[count..];
        }

        _done.AsSpan().Clear();
    }

    /// <summary>The groups whose records a merge asks the caches for together.</summary>
    private const int MergedAtOnce = 64;

    /// <summary>
    /// Room for the states of <paramref name="groups"/> groups. Refused, the new ones have none yet, and no row folded: their
    /// keys alone are known, and only those before them are laid out (<see cref="Known"/>).
    /// </summary>
    private void EnsureGroups(int groups)
    {
        foreach (AggregateSlot slot in Slots)
        {
            slot.EnsureGroups(groups);
        }

        Known = Math.Max(Known, groups);
    }

    /// <summary>The groups that have states, the first ones.</summary>
    internal int Known { get; private set; }

    /// <summary>The rows past which the first of them tell how many values a key has.</summary>
    internal const long JudgedRows = 65_536;

    /// <summary>
    /// The groups, nulls included, the statistics bound the key of a streaming group by to at most for
    /// its slots to take the shape of few groups (<see cref="AggregateSlot.FewGroups"/>): a distinct
    /// count's set by group, which costs an object and 32 slots a group where pairs cost none, and which
    /// the groups a batch closes leave to those it opens. Measured at one lane, the distinct users of each
    /// of 365 days over 20M visits took 155 ms in sets, 221 in pairs. A group by that
    /// waits for the end of its pass keeps pairs: on a key of 10³ values over 4M rows, a thousand sets a
    /// lane, each doubling from 32 slots, took ×1.05 the pairs' time at one lane and ×2.2 at fourteen,
    /// their arrays a third of a gigabyte a query.
    /// </summary>
    internal const long FewGroups = 4_096;

    /// <summary>Whether the statistics bound every column of the key, and their product, nulls included, to <see cref="FewGroups"/> at most.</summary>
    private static bool Few(KeyFacts? facts)
    {
        if (facts is not { } known || known.Bounds.Length == 0)
        {
            return false;
        }

        long groups = 1;
        foreach (KeyBounds? bounds in known.Bounds)
        {
            if (bounds is not { } span || span.Max < span.Min || (ulong)(span.Max - span.Min) >= FewGroups)
            {
                return false;
            }

            groups *= span.Max - span.Min + 2;
            if (groups > FewGroups)
            {
                return false;
            }
        }

        return true;
    }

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
    /// Lets go of the groups and of what folded them: every block of the pool goes back to it, for the next query. The
    /// partition is read no more.
    /// </summary>
    internal void Release()
    {
        ReturnTables();
        _componentKeys?.Release();
        _idleComponents?.Release();
        (_componentKeys, _idleComponents, _outcome) = (null, null, null);
        Keys = null;
        Slots = [];
        Records = null;
        _chunkRecords?.Release();
        foreach (AggregateSlot slot in _chunkSlots ?? [])
        {
            if (Array.IndexOf(_settledSlots, slot) < 0)
            {
                slot.Release();
            }
        }

        _chunkSlots = null;
        _arrays?.LetGo();
        GiveBackRowGroups();
        LetFiltersGo();
        Scratch.Return(ref _narrowed);
        Scratch.Return(ref _keptRows);
        Scratch.Return(ref _gatheredFrom);
        Scratch.Return(ref _componentOf);
        Scratch.Return(ref _componentRows);
        Scratch.Return(ref _followMap);
        Scratch.Return(ref _followComponents);
        Scratch.Return(ref _heldGroups);
        Scratch.Return(ref _chunkGroups);
        _ranges.Release();
        _componentRanges.Release();
    }

    /// <summary>
    /// The arrays of the lane's keys, records and slots back to the pool in the middle of the pass, its groups in pages or
    /// held by another, for the tables made after them: but for the settled slots, which every lane shares.
    /// </summary>
    /// <remarks>
    /// Their bytes alone given back, the arrays went to the collector: 32 group bys by texts under 1 GiB made 4 GiB of them
    /// again, each a table that had just been let go.
    /// </remarks>
    private void ReturnTables()
    {
        Buffers.Blocks.Return(_closed);
        _closed = default;
        Keys?.Release();
        Records?.Release();
        for (int i = 0; i < Slots.Length; i++)
        {
            if (!ReferenceEquals(Slots[i], _settledSlots[i]))
            {
                Slots[i].Release();
            }
        }
    }

    /// <summary>A slot for each aggregate of the plan: the settled one, or a new one.</summary>
    internal static AggregateSlot[] NewSlots(AggregationPlan plan, AggregateSlot?[] settled, ScanSource? source) =>
        NewSlots(plan, settled, source, out _);

    /// <summary>
    /// The arrays of slots <see cref="NewSlots(AggregationPlan, AggregateSlot?[], ScanSource?, out GroupRecords?, TableArrays?, RecordLayout?)"/>
    /// made on an account, back to it: the records they share, once, and what each keeps of its own.
    /// </summary>
    internal static void ReleaseSlots(AggregateSlot[] slots)
    {
        GroupRecords? released = null;
        foreach (AggregateSlot slot in slots)
        {
            if (slot.Bound is { } records && !ReferenceEquals(records, released))
            {
                records.Release();
                released = records;
            }

            slot.Release();
        }
    }

    /// <summary>
    /// A slot for each aggregate of the plan, the settled one or a new one, the new ones whose states
    /// hold no reference sharing <paramref name="records"/>, a record a group, laid out as
    /// <paramref name="layout"/> says when the caller knows it already: a core's, the same for each of
    /// its sub-tables, whose four objects each made again.
    /// </summary>
    internal static AggregateSlot[] NewSlots(
        AggregationPlan plan, AggregateSlot?[] settled, ScanSource? source, out GroupRecords? records, TableArrays? account = null, RecordLayout? layout = null)
    {
        AggregateSlot[] slots = new AggregateSlot[settled.Length];
        for (int i = 0; i < settled.Length; i++)
        {
            if (settled[i] is { } answer)
            {
                slots[i] = answer;
                continue;
            }

            slots[i] = plan.Aggregates[i].Create(source, plan.MeanRead[i]);
            if (account is not null)
            {
                slots[i].Govern(account);
            }
        }

        records = null;
        if ((layout ?? RecordLayout.Of(slots)) is { } laid)
        {
            records = new GroupRecords(laid, account);
            for (int i = 0; i < slots.Length; i++)
            {
                if (laid.Offsets[i] >= 0)
                {
                    slots[i].Bind(records, laid.Offsets[i]);
                }
            }
        }

        return slots;
    }

    /// <summary>The time the partition's passes took, in <see cref="Stopwatch"/> ticks: the lane's active time.</summary>
    internal long ActiveTicks { get; set; }
    /// <summary>The ranges of rows the partition read.</summary>
    internal int Ranges { get; set; }
    /// <summary>The partition's groups when its last pass ended, before any merge.</summary>
    internal int GroupsAtEnd { get; set; }
    /// <summary>
    /// The group of the last row read whose key is not null, or -1: the group a key that streams
    /// keeps open; on a composite key, the group of the streaming component's value. Read
    /// <see cref="Backward"/>, the group of the batch's first such row, its smallest key.
    /// </summary>
    internal int LastValueGroup { get; private set; } = -1;

    /// <summary>
    /// Whether the batches come last one first, each in file order, on a key sorted ascending: the
    /// group a batch leaves open is then that of its first row, whose key the batches before it in
    /// the file may still hold.
    /// </summary>
    internal bool Backward { get; init; }
    /// <summary>The value of the streaming component a group holds, as the number <see cref="LastValueGroup"/> is: the group itself on a key of one column.</summary>
    internal int ComponentOf(int group) => _componentKeys is null ? group : _componentOf[group];

    /// <summary>Appends the value of the streaming component the open groups hold to <paramref name="store"/>.</summary>
    internal void AppendOpen(Writing.ColumnStore store) => (_componentKeys ?? Keys!).Append(0, store, [LastValueGroup]);

    /// <summary>The number of the streaming component's null, or -1.</summary>
    internal int ComponentNull => (_componentKeys ?? Keys!).NullNumber;

    /// <summary>
    /// Keeps the groups <paramref name="groups"/> alone, keys and states, numbered again from 0 in
    /// their order, the indexes keeping their size: a top's best groups.
    /// </summary>
    internal void Keep(ReadOnlySpan<int> groups) => Keep(groups, carry: false);

    /// <summary>
    /// <see cref="Keep(ReadOnlySpan{int})"/>, the indexes making room for as many groups as those that go
    /// (<see cref="GroupKeys.Carry"/>): as many come after them.
    /// </summary>
    internal void Carry(ReadOnlySpan<int> groups) => Keep(groups, carry: true);

    private void Keep(ReadOnlySpan<int> groups, bool carry)
    {
        LastValueGroup = groups.IndexOf(LastValueGroup);

        // The first and the last group of a range are kept, all of them: their new numbers ascend as their old ones did.
        for (int i = 0; i < _edges.Count; i++)
        {
            _edges[i] = groups.BinarySearch(_edges[i]);
        }

        if (carry)
        {
            Keys!.Carry(groups);
        }
        else
        {
            Keys!.Keep(groups);
        }

        Records?.Keep(groups);
        foreach (AggregateSlot slot in Slots)
        {
            slot.Keep(groups);
        }

        Known = groups.Length;
    }

    /// <summary>
    /// Hands the partition the blocks the zone maps settled within <paramref name="rows"/>, its
    /// own: each is folded when the rows before it are, before the batch after it, or at the end.
    /// </summary>
    internal void Settle(ZoneSettling settling, RowRange rows)
    {
        _settling = settling;
        (_settledNext, _settledEnd) = settling.Within(rows);
    }

    /// <summary>The first groups of an order on the key the query takes, which the partition keeps alone as it goes; null to keep every group.</summary>
    internal KeyTop? Top
    {
        get => _top;
        init
        {
            _top = value;
            _opening = value is { Closed: true };
        }
    }

    private KeyTop? _top;

    /// <summary>Whether a top of the groups first met dropped one, whose rows are lost.</summary>
    internal bool HasDropped { get; set; }

    // On a top of closed groups: whether the range the partition reads has met no value yet, whose first group is then one a
    // range before may hold rows of; the first and the last group of each range it met, ascending; those and the ones open
    // at the last batch's end (OpenGroups); and the rows folded when it last judged its groups.
    private bool _opening;
    private readonly List<int> _edges = [];
    private readonly List<int> _open = [];
    private long _judgedAt;

    /// <summary>The rows folded since a top of closed groups last judged them.</summary>
    internal long RowsSinceTrim => _rowsFolded - _judgedAt;

    /// <summary>The groups a top of closed groups judged and kept, the first ones: those from there on it has not judged.</summary>
    internal int JudgedGroups { get; private set; }
    /// <summary>
    /// Keeps the groups <paramref name="kept"/> alone, ascending, which a top of closed groups judged, and the open ones. The
    /// one the last batch ended in is judged once it closes: the last numbered, unless a range began or ended in it.
    /// </summary>
    internal void Judged(ReadOnlySpan<int> kept)
    {
        Keep(kept, carry: true);
        JudgedGroups = LastValueGroup < 0 || _edges.BinarySearch(LastValueGroup) >= 0 ? kept.Length : LastValueGroup;
        _judgedAt = _rowsFolded;
    }

    /// <summary>
    /// The groups of a sorted key whose rows other ranges may hold, or the next batch, ascending: the first and the last of
    /// each range read, the one the last batch ended in, and the null.
    /// </summary>
    internal ReadOnlySpan<int> OpenGroups()
    {
        _open.Clear();
        _open.AddRange(_edges);
        Mark(_open, LastValueGroup);
        Mark(_open, Keys!.NullNumber);
        return System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_open);
    }

    /// <summary>Puts <paramref name="group"/> in its place among <paramref name="groups"/>, ascending, when it is a group and is not there yet.</summary>
    private static void Mark(List<int> groups, int group)
    {
        int at = group < 0 ? 0 : groups.BinarySearch(group);
        if (at < 0)
        {
            groups.Insert(~at, group);
        }
    }

    /// <summary>
    /// Whether a key numbered by value may number its span whole (<see cref="GroupKeys.NumberWhole"/>): a
    /// lane of a group by's pass, whose groups no one reads before its rows are folded but through
    /// <see cref="DropUnmet"/>; never with a top or a key that streams.
    /// </summary>
    internal bool NumbersWhole { get; init; }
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
    /// them outweighs the rows each lane folds, and their tables, a span a lane, what the lanes would hold of their own rows.
    /// </summary>
    private const int DenseGroupsPerRow = 4;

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
        if (DenseRows < 0 || Top is not null || _componentKeys is not null || RecordBytes() is not (>= 0 and long bytes)
            || Keys is not { NumberedByValue: true, ValueSpan: { } known } keys || (Lanes > 1 && known.Span * (ulong)Lanes > (ulong)DenseRows * DenseGroupsPerRow))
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
    /// The groups of a span numbered whole that no row met, dropped, keys and states: before anyone else
    /// reads the partition's groups, or lays them out in pages. Its key numbers values as they first come from then on.
    /// </summary>
    internal void DropUnmet()
    {
        if (Keys?.Met(out int count) is { IsDefault: false } met)
        {
            Keep(met.AsSpan(0, count));
            GroupsAtEnd = count;
            Buffers.Blocks.Return(met);
        }
    }

    /// <summary>
    /// The lane folds no more rows: the group of each row back to the pool now, where it went
    /// back with the partition's release, which the partition a merge in series keeps as the result
    /// never has: the next query's lane made another, half a megabyte.
    /// </summary>
    internal void FoldsNoMore()
    {
        // What it takes in from here on is counted where it is.
        _lays = false;
        foreach (AggregateSlot slot in Slots)
        {
            slot.MayLay(takes: null);
        }

        GiveBackRowGroups();
        LetFiltersGo();
    }

    // The filters a top of closed groups passes its groups through, by operator, with what they read them into: made once
    // for every judging of the lane, where each made another.
    private GroupSelection.GroupFilterRun?[] _filters = [];

    /// <summary>The lane's own run of <paramref name="filter"/>, the operator <paramref name="at"/> of <paramref name="query"/>.</summary>
    internal GroupSelection.GroupFilterRun FilterRun(AggregationQuery query, int at, GroupFilter filter)
    {
        if (_filters.Length == 0)
        {
            _filters = new GroupSelection.GroupFilterRun?[query.Operators.Length];
        }

        return _filters[at] ??= new GroupSelection.GroupFilterRun(query, filter, MemoryAccount.Kept);
    }

    private void LetFiltersGo()
    {
        foreach (GroupSelection.GroupFilterRun? run in _filters)
        {
            run?.Dispose();
        }

        _filters = [];
    }

    /// <summary>The groups the partition held at most when its top trimmed them.</summary>
    internal int PeakGroups { get; set; }
    /// <summary>Those of them the top counted among the groups its lanes held, at the end of a range before.</summary>
    internal int PeakCounted { get; set; }
    /// <summary>The worst of the groups the top kept at its last trim, which no row past it joins; -1 before.</summary>
    internal int TopFrontier { get; set; } = -1;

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

    /// <summary>
    /// Folds a batch of states (<see cref="RecordBatch.CarriesStates"/>), which only a pass that asked
    /// for them (<see cref="StateRequest"/>) is sent: its key columns, read through the functions the rows'
    /// are, by the names a batch of states gives them (<see cref="StateRequest.KeyField"/>), give each row
    /// its group, and each slot folds its aggregate's states, a row standing for the rows of the data it
    /// counts, to the bits those rows would have given.
    /// </summary>
    private void ProcessStates(RecordBatch batch)
    {
        int rows = batch.RowCount;
        if (rows == 0 || batch.SelectedRows == 0)
        {
            return;
        }

        if (_componentKeys is not null || _settling is not null || Top is not null || _masks is not null)
        {
            throw new InvalidOperationException("A batch of states reached a pass that streams, settles, takes a top or filters an aggregate, which asks for none.");
        }

        // The key table numbers its groups as they come: numbering them by value is judged on a first
        // batch of rows, which this pass may never see first.
        _wholeJudged = true;
        CanonicalArena arena = batch.Arena;
        int root = batch.RootIndex;
        ReadOnlySpan<ulong> selection = batch.SelectionWords;
        if (_rowGroups.Length < rows)
        {
            RentRowGroups(rows);
        }

        Span<int> groups = _rowGroups.AsSpan(0, rows);
        if (Keys is null)
        {
            groups.Clear();
        }
        else
        {
            for (int c = 0; c < _keyCount; c++)
            {
                // A partial's keys are as the functions gave them, under names of their places.
                FieldExpr key = batch.KeysApplied ? StateRequest.PartialField(c) : StateRequest.KeyField(_columns[c].Field);
                int node = FilterEvaluator.Resolve(arena, root, key, rows);
                while (arena.RecordRef(node).Kind == CanonicalKind.Extension)
                {
                    node = arena.GetNode(node).StorageIndex;
                }

                _nodes[c] = node;
            }

            _ranges.Clear();
            if (Keys.Assign(arena, _nodes.AsSpan(0, _keyCount), rows, selection, _rowGroups, _ranges))
            {
                for (int r = 0; r < _ranges.Count; r++)
                {
                    groups[_ranges.StartAt(r).._ranges.EndAt(r)].Fill(_ranges.GroupAt(r));
                }
            }
        }

        int count = Keys?.Count ?? 1;
        EnsureGroups(count);

        ReadOnlySpan<long> stood = StateColumn(arena, root, StateNames.Rows);
        if (!_readied)
        {
            _batch++;
            _startRow = batch.StartRow;
            _readied = true;
        }

        // Those whose states grow first: refused room, the others are folded once, at the end.
        for (int at = 0; at < 2 * Slots.Length; at++)
        {
            int i = at % Slots.Length;
            if (_inputs[i] == Settled || Slots[i].Grows != at < Slots.Length || _done[i])
            {
                continue;
            }

            if (StateRequest.FoldsValues(_plan.Aggregates[i].Kind))
            {
                // A table of sketches holds the sketch of the column's values in each row, in place of the column, which
                // an approximate count merges.
                int column = _inputs[i];
                _distinctColumns ??= new byte[]?[Slots.Length];
                byte[] sketches = _distinctColumns[i] ??= StateNames.DistinctOf(StateRequest.NameOf(_columns[column].Field));
                if (Sketched(arena, root, sketches, stood, out StateInput distinct))
                {
                    if (_plan.Aggregates[i].Kind != AggregateKind.ApproximateCountDistinct || !Slots[i].StepStates(in distinct, selection, groups))
                    {
                        throw new InvalidOperationException($"A batch of distinct sketches reached the aggregate {_plan.Aggregates[i].Kind}, which folds none.");
                    }

                    Folded(i);
                    continue;
                }

                // A distinct count folds the column the states are keyed by, a value a row of states: the values the
                // rows hold, each met once or more, which a distinct count does not tell apart.
                int node = FilterEvaluator.Resolve(arena, root, StateRequest.KeyField(_columns[column].Field), rows);
                while (arena.RecordRef(node).Kind == CanonicalKind.Extension)
                {
                    node = arena.GetNode(node).StorageIndex;
                }

                _nodes[column] = node;
                Slots[i].StepRows(Input(_batch, arena, i, rows, selection).Window(Slots[i].Folded, rows), groups);
                Folded(i);
                continue;
            }

            StateNames? names = null;
            if (_plan.Aggregates[i].Input is { } measured)
            {
                _stateNames ??= new StateNames?[Slots.Length];
                names = _stateNames[i] ??= new StateNames(StateRequest.NameOf(measured.Field));
            }

            StateInput input = StatesOf(arena, root, names, stood, sketched: _plan.Aggregates[i].Kind is AggregateKind.Distribution or AggregateKind.Quantile);
            if (!Slots[i].StepStates(in input, selection, groups))
            {
                throw new InvalidOperationException($"A batch of states reached the aggregate {_plan.Aggregates[i].Kind}, which folds none.");
            }

            Folded(i);
        }

        _rowsFolded += rows;
        Unready();
    }

    /// <summary>
    /// The group of each of the first <paramref name="rows"/> rows of the last batch of states the partition folded: what an
    /// estimate sums by stratum beside the states the partition merges.
    /// </summary>
    internal ReadOnlySpan<int> StateGroups(int rows) => _rowGroups.AsSpan(0, rows);

    /// <summary>
    /// The states of the aggregate whose measure's columns <paramref name="names"/> names in a batch of states, and with
    /// <paramref name="sketched"/>, a distribution's, its sketches; the rows alone for a count of rows.
    /// </summary>
    private static StateInput StatesOf(CanonicalArena arena, int root, StateNames? names, ReadOnlySpan<long> rows, bool sketched)
    {
        if (names is null)
        {
            return new StateInput { Rows = rows };
        }

        CanonicalNode batch = arena.GetNode(root);
        bool floats = batch.DType.IndexOfField(names.FloatSums[0]) >= 0;

        // The columns MeasureLayout.Names lists, found one at a time by their names in UTF-8, made once for the partition.
        byte[][] sum = floats ? names.FloatSums : names.IntegerSums;

        // A table of sketches holds each measure's besides its states, a binary column of them, which a distribution alone
        // looks for.
        StateInput sketches = default;
        bool sketch = sketched && Sketched(arena, root, names.Sketch, rows, out sketches);
        return new StateInput
        {
            Rows = rows,
            Values = StateColumn(arena, root, names.Values),
            Sum0 = StateColumn(arena, root, sum[0]),
            Sum1 = StateColumn(arena, root, sum[1]),
            Sum2 = floats ? StateColumn(arena, root, sum[2]) : default,
            Sum3 = floats ? StateColumn(arena, root, sum[3]) : default,
            Sum4 = floats ? StateColumn(arena, root, sum[4]) : default,
            Least = StateColumn(arena, root, names.Least),
            Greatest = StateColumn(arena, root, names.Greatest),
            Floats = floats,
            SketchViews = sketch ? sketches.SketchViews : default,
            SketchData = sketch ? sketches.SketchData : default,
        };
    }

    /// <summary>
    /// The sketches of the binary column <paramref name="name"/> of a batch of states, beside the rows each row of states
    /// stands for, when the batch holds the column.
    /// </summary>
    private static bool Sketched(CanonicalArena arena, int root, ReadOnlySpan<byte> name, ReadOnlySpan<long> rows, out StateInput sketches)
    {
        CanonicalNode batch = arena.GetNode(root);
        int field = batch.DType.IndexOfField(name);
        if (field < 0)
        {
            sketches = default;
            return false;
        }

        CanonicalNode column = arena.GetNode(EncodedForms.Canonical(arena, batch.GetFieldIndex(field)));
        if (column.Kind != CanonicalKind.VarBinView)
        {
            throw new InvalidOperationException($"The column '{System.Text.Encoding.UTF8.GetString(name)}' of a batch of states is not binary.");
        }

        sketches = new StateInput { Rows = rows, SketchViews = column.Views.Span, SketchData = column.DataBuffers };
        return true;
    }

    /// <summary>The 64-bit integers of the field <paramref name="name"/> of a batch of states.</summary>
    private static ReadOnlySpan<long> StateColumn(CanonicalArena arena, int root, ReadOnlySpan<byte> name)
    {
        CanonicalNode batch = arena.GetNode(root);
        int field = batch.DType.IndexOfField(name);
        if (field < 0)
        {
            throw new InvalidOperationException($"A batch of states holds no column '{System.Text.Encoding.UTF8.GetString(name)}'.");
        }

        CanonicalNode column = arena.GetNode(batch.GetFieldIndex(field));
        if (column.Kind != CanonicalKind.Primitive || column.PType != PType.I64)
        {
            throw new InvalidOperationException($"The column '{System.Text.Encoding.UTF8.GetString(name)}' of a batch of states is not 64-bit integers.");
        }

        return column.Values.Cast<long>();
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
        long number = _batch;
        CanonicalArena arena = batch.Arena;
        ReadOnlySpan<ulong> selection = _selected switch
        {
            Selected.Narrowed => _narrowed.AsSpan(0, (rows + 63) >> 6),
            Selected.All => default,
            _ => batch.SelectionWords,
        };

        if (Keys is null)
        {
            FoldOne(number, arena, rows, selection);
            _rowsFolded += Math.Min(rows, PartOf(batch));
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
            _rowsFolded += Math.Min(rows, PartOf(batch));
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
            Span<int> fill = _rowGroups.AsSpan(0, rows);
            for (int r = 0; r < _ranges.Count; r++)
            {
                fill[_ranges.StartAt(r).._ranges.EndAt(r)].Fill(_ranges.GroupAt(r));
            }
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

            _rowsFolded += Math.Min(rows, PartOf(batch));
            Unready();
            return;
        }

        // An aggregate folds a batch's ranges in one call. Ranges this short, a key in runs of
        // seven rows, are folded row by row by an aggregate a range costs more than its rows.
        bool shortRanges = (long)_ranges.Count * ShortRange > batch.SelectedRows;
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
                Span<int> fill = _rowGroups.AsSpan(0, rows);
                for (int r = 0; r < _ranges.Count; r++)
                {
                    fill[_ranges.StartAt(r).._ranges.EndAt(r)].Fill(_ranges.GroupAt(r));
                }

                filled = true;
            }

            slot.StepRows(input, _rowGroups.AsSpan(0, rows));
        }

        _rowsFolded += Math.Min(rows, PartOf(batch));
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
            int node = FilterEvaluator.Resolve(arena, root, _columns[c].Field, rows);
            while (arena.RecordRef(node).Kind == CanonicalKind.Extension)
            {
                node = arena.GetNode(node).StorageIndex;
            }

            _nodes[c] = node;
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
                    Span<int> fill = _rowGroups.AsSpan(0, rows);
                    for (int r = 0; r < _ranges.Count; r++)
                    {
                        fill[_ranges.StartAt(r).._ranges.EndAt(r)].Fill(_ranges.GroupAt(r));
                    }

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
            Span<int> rowComponents = _componentRows.AsSpan(0, rows);
            for (int r = 0; r < _componentRanges.Count; r++)
            {
                rowComponents[_componentRanges.StartAt(r).._componentRanges.EndAt(r)].Fill(_componentRanges.GroupAt(r));
            }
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
    /// The group the last value of an earlier table became here when it was new, which comes before the others though it took
    /// the last number; -1 for none.
    /// </summary>
    internal int Front { get; private set; } = -1;

    /// <summary>The input of an aggregate settled before the scan, which is never stepped.</summary>
    internal const int Settled = -2;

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
