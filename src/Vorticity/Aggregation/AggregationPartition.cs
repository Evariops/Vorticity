using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Buffers;
using Vorticity.Execution;
using Vorticity.Layouts;
using Vorticity.Paging;
using Vorticity.Scanning;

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
internal sealed partial class AggregationPartition : ISpillable, IDisposable
{
    private readonly ColumnShape[] _columns;
    private readonly int[] _inputs;
    private readonly int _keyCount;
    private readonly int[] _nodes;

    // The column each aggregate takes its points in the order of, or -1; null when none does.
    private readonly int[]? _orders;

    /// <summary>The piece of the source the partition reads now, the range its lane took (<see cref="BatchInput.Piece"/>).</summary>
    internal int Piece { get; set; }

    // The filter of each aggregate, or -1, and the selection of each filter over the batch.
    private readonly int[] _filterOf;
    private readonly FilterMasks? _masks;
    private readonly GroupRanges _ranges = new GroupRanges();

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

    // The groups whose component is known (Components).
    private int _componentsKnown;

    // How the table goes to pages, where, and whether it did.
    private PacketWriter? _writer;

    /// <summary>
    /// What writes the table in pages, made within a step and nowhere else. Made by the lane between two steps while another
    /// question had the table laid out, a second one took the place of the first halfway: it began again, and the groups
    /// already in pages were there twice.
    /// </summary>
    private PacketWriter WriterIn(in Step step)
    {
        System.Diagnostics.Debug.Assert(step.Space == _space, "A table is written within a step of its own.");
        return _writer ??= new PacketWriter(this);
    }
    private Packets? _aside;
    private bool _isLaidOut;
    private int _depth;
    private bool _counts;
    private int _shared;
    private bool _chunked;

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
        if (plan.KeepsFrequent && Keys is { NumberedByValue: true, ValueSpan.Span: > 2UL * AggregationPlan.FrequentGroups } numbered)
        {
            // A table of every value of the span would forget none.
            Keys = numbered.ForSpill(_arrays);
            numbered.Release();
        }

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
        CountsPairs && (Keys is null || IsLaid || (Present / Math.Max(1, Keys.Count) > Math.Min(Work!.PageBytes / 4, HeavyGroup) && HasManyValues()));

    /// <summary>
    /// Whether its groups have many distinct values on the mean. A table that has just met its first ones holds a page for a few
    /// groups of a value each: taken for a few groups of many values, it had 200,000 groups counted in one table no memory held.
    /// </summary>
    private bool HasManyValues()
    {
        long values = 0;
        foreach (AggregateSlot slot in Slots)
        {
            for (int group = 0; slot.CountsPairs && group < Known; group++)
            {
                values += slot.ValuesOf(group);
            }
        }

        return values >= (long)ManyValuesEach * Math.Max(1, Known);
    }

    /// <summary>The distinct values of a group, on the mean, from which they are better cut than the groups are.</summary>
    private const int ManyValuesEach = 64;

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

        await DoAsync(
            static (table, keepsUnmet) =>
            {
                if (!keepsUnmet)
                {
                    table.DropUnmet();
                }

                table._space!.IsPinned = true;
            },
            keepsUnmet,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Does <paramref name="what"/> to the table within a step, <paramref name="on"/> told to it: again at the next one for as
    /// long as it finds no room, which it changes nothing for.
    /// </summary>
    private async ValueTask DoAsync<TOn>(Action<AggregationPartition, TOn> what, TOn on, CancellationToken cancellationToken)
    {
        while (true)
        {
            using Step step = await _space!.StepAsync(cancellationToken);
            try
            {
                Begin();
                what(this, on);
                return;
            }
            catch (NoRoomException)
            {
                // Done at the next step.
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

    /// <summary>Gives everything back: its tables to the pool, and what it holds to the engine.</summary>
    public void Dispose() => _ = TryEnd();

    /// <summary>
    /// <see cref="Dispose"/>; false when it is being laid out meanwhile: the groups its reader chose are still read then, and
    /// their block goes back to no pool.
    /// </summary>
    internal bool TryEnd()
    {
        if (_space is null)
        {
            Release();
            return true;
        }

        if (_disposed)
        {
            return false;
        }

        _disposed = true;
        return _space.Dispose(this, static table => table.Release());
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
                _writer?.Flush(in step);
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

        return WriterIn(in step).Write(in step, _aside ??= NewAside());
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
        _cut?.Release();
        _cut = null;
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
    /// <remarks>Within a step: one laid out meanwhile makes its aggregates again, as what folded rows.</remarks>
    internal async ValueTask FoldsNoMoreAsync(CancellationToken cancellationToken)
    {
        if (_space is null)
        {
            FoldsNoMore();
            return;
        }

        using Step step = await _space.StepAsync(cancellationToken);
        FoldsNoMore();
    }

    private void FoldsNoMore()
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
    /// The group the last value of an earlier table became here when it was new, which comes before the others though it took
    /// the last number; -1 for none.
    /// </summary>
    internal int Front { get; private set; } = -1;

    /// <summary>The input of an aggregate settled before the scan, which is never stepped.</summary>
    internal const int Settled = -2;
}
