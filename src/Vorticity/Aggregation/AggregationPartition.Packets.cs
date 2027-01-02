using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Buffers;
using Vorticity.Execution;
using Vorticity.Paging;

namespace Vorticity.Aggregating;

// The table in pages and in packets: how it is written, taken back, and merged from where it is.
internal sealed partial class AggregationPartition
{
    // The groups its reader has left to take: those alone go to pages then, in that order.
    private bool _isRead;
    private Block<int> _rest;
    private int _restFrom;
    private int _restTo;

    // What the pages of a table read laid out in order come back by (NextChunkAsync).
    private ChunkReader? _chunks;

    // The states of the chunk being absorbed, read whole or not, and the group here of each of its groups.
    private AggregateSlot[]? _chunkSlots;
    private GroupRecords? _chunkRecords;
    private bool _chunkRead;
    private ScratchBlock<int> _chunkGroups;

    // A group of no row: what a group's later chunks write for the aggregates that went whole with its first.
    private AggregateSlot[]? _none;
    private GroupRecords? _noRecords;

    /// <summary>What comes next is written a share of the values at a time, <paramref name="share"/> now.</summary>
    internal void BeginShare(HashShare share)
    {
        foreach (AggregateSlot slot in Slots)
        {
            slot.BeginShare(share);
        }
    }

    /// <summary>
    /// Absorbs the groups of packet <paramref name="packet"/>, a chunk after the other: a group met before takes the states of
    /// the one absorbed.
    /// </summary>
    internal async ValueTask AbsorbAsync(Packets of, int packet, CancellationToken cancellationToken)
    {
        (Spool? pages, IReadOnlyList<Spool> large) = of.Of(packet);
        if (pages is not null)
        {
            await AbsorbAllAsync(new ChunkReader(pages), cancellationToken).ConfigureAwait(false);
        }

        foreach (Spool spool in large)
        {
            await AbsorbAllAsync(new ChunkReader(spool), cancellationToken).ConfigureAwait(false);
        }
    }

    private async ValueTask AbsorbAllAsync(ChunkReader from, CancellationToken cancellationToken)
    {
        while (await AbsorbNextAsync(from, isOne: false, cancellationToken).ConfigureAwait(false))
        {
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
        PacketWriter writer = WriterIn(in step);
        writer.Flush(in step);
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
            writer.Note(held.Packets);
            Held = held;
            return true;
        }

        if (Known > 0 && !writer.TryRuns(held.Packets) && !writer.TryPlace(in step, held.Packets))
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
    /// Takes the groups of packet <paramref name="packet"/> of every table of <paramref name="held"/>, where they are
    /// (<see cref="OverHeldAsync"/>).
    /// </summary>
    internal ValueTask TakeHeldAsync(HeldTables held, int packet, CancellationToken cancellationToken) => OverHeldAsync(
        held,
        table =>
        {
            AggregationPartition other = held.Tables[table];
            return other._writer is null || TryTakeIn(other, other._writer.GroupsOf(packet, ref _heldGroups), isEarlier: false, follows: false);
        },
        layouts => held.TryTake(packet, layouts),
        Drop,
        countsApart: false,
        isLarge: false,
        cancellationToken);

    /// <summary>
    /// Takes the groups of the tables <paramref name="held"/>, and their states but the distinct values, which are counted a
    /// share at a time (<see cref="CountHeldAsync"/>): the number here of each table's groups, none for one that went to pages.
    /// </summary>
    internal async ValueTask<int[][]> TakeStatesAsync(HeldTables held, CancellationToken cancellationToken)
    {
        int[][] maps = new int[held.Tables.Length][];
        await OverHeldAsync(
            held,
            table =>
            {
                AggregationPartition other = held.Tables[table];
                ReadOnlySpan<int> all = other.Known == 0 ? default : other.Every();
                bool isTaken = TryTakeIn(other, all, isEarlier: false, follows: false);
                maps[table] = isTaken ? [.. _followMap.AsSpan(0, all.Length)] : [];
                return isTaken;
            },
            held.TryTakeStates,
            Drop,
            countsApart: true,
            isLarge: false,
            cancellationToken).ConfigureAwait(false);
        return maps;
    }

    /// <summary>
    /// The groups of <paramref name="whole"/>, under the numbers they have there, without their states: for shares of their
    /// values to be counted here.
    /// </summary>
    internal async ValueTask NumberAsAsync(AggregationPartition whole, CancellationToken cancellationToken)
    {
        await whole.PinAsync(cancellationToken).ConfigureAwait(false);
        await DoAsync(
            static (table, whole) =>
            {
                if (whole.Keys is { } keys)
                {
                    ReadOnlySpan<int> all = whole.Every();
                    Scratch.Grow(ref table._followMap, Math.Max(1, all.Length));
                    keys.MergeInto(table.Keys!, all, table._followMap.AsSpan(0, all.Length));
                }

                table.EnsureGroups(table.Keys?.Count ?? 1);
            },
            whole,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Adds the distinct values of packet <paramref name="packet"/> of the tables <paramref name="held"/>, where they are, the
    /// groups of table <c>t</c> under the numbers <c>maps[t]</c> has (<see cref="OverHeldAsync"/>). A large one is counted from
    /// its pages alone, which are cut in smaller shares: what the tables have of it goes with them.
    /// </summary>
    internal ValueTask CountHeldAsync(HeldTables held, int packet, int[][] maps, CancellationToken cancellationToken)
    {
        HashShare share = held.Packets.ShareOf(packet);
        ShareFrom(share.Bits);
        return OverHeldAsync(
            held,
            table => held.Tables[table].Known == 0 || TryCountShare(held.Tables[table], maps[table], share),
            layouts => held.TryTake(packet, layouts),
            () => Array.ForEach(Slots, static slot => slot.DropShare()),
            countsApart: false,
            isLarge: PacketParts.IsLarge(held.Packets, packet, Work!),
            cancellationToken);
    }

    /// <summary>
    /// Goes over the tables of <paramref name="held"/> where they are, a step each, and takes part of every one, or of none:
    /// refused room, or one of them gone to pages meanwhile, it lets go of what it took and begins again. A table that goes on
    /// for want of room has the others laid out, and takes from their pages.
    /// </summary>
    /// <param name="held">The tables.</param>
    /// <param name="takes">Takes its part of the table of that number; false when it is refused room.</param>
    /// <param name="isAll">Whether every table was there from the layouts counted to now, and what was taken is this one's.</param>
    /// <param name="drops">Lets go of what was taken.</param>
    /// <param name="countsApart">Whether the distinct values stay where they are, this table holding their counts alone.</param>
    /// <param name="isLarge">Whether to take from their pages at once.</param>
    /// <param name="cancellationToken">Cancels the waits for memory.</param>
    private async ValueTask OverHeldAsync(
        HeldTables held, Func<int, bool> takes, Func<int, bool> isAll, Action drops, bool countsApart, bool isLarge, CancellationToken cancellationToken)
    {
        for (int again = isLarge ? MostAgain : 0; ; again++)
        {
            if (again == MostAgain)
            {
                await held.LayOutAsync(cancellationToken).ConfigureAwait(false);
            }

            if (countsApart)
            {
                await EndPassAsync(last: true, cancellationToken).ConfigureAwait(false);
            }

            int layouts = held.Layouts;
            try
            {
                using (Step step = await _space!.StepAsync(cancellationToken))
                {
                    // Laid out from here on, what it took is let go of: it is in the tables still, or in their pages.
                    LeaveOthers(true);
                    _isTaking = true;
                    _isDropped = false;
                }

                if (await TryOverHeldAsync(held, takes, () => isAll(layouts), drops, cancellationToken).ConfigureAwait(false))
                {
                    return;
                }
            }
            catch (VortexMemoryException) when (again < MostAgain)
            {
                // Never room for it beside the tables: they go, and what was taken of them.
                again = MostAgain - 1;
                await held.LayOutAsync(cancellationToken).ConfigureAwait(false);
                using Step step = await _space!.StepAsync(cancellationToken);
                drops();
            }
        }
    }

    private async ValueTask<bool> TryOverHeldAsync(HeldTables held, Func<int, bool> takes, Func<bool> isAll, Action drops, CancellationToken cancellationToken)
    {
        for (int table = 0; table < held.Tables.Length;)
        {
            AggregationPartition other = held.Tables[table];
            using (Step step = await _space!.StepAsync(cancellationToken))
            {
                if (_isDropped)
                {
                    return false;
                }

                if (other._space!.TryShare())
                {
                    try
                    {
                        if (!takes(table))
                        {
                            drops();
                            return false;
                        }
                    }
                    finally
                    {
                        other._space.EndShare();
                    }

                    table++;
                    continue;
                }
            }

            // It is being laid out: its pages are to be complete before they are read.
            await other.SettleAsync(cancellationToken).ConfigureAwait(false);
        }

        using Step last = await _space!.StepAsync(cancellationToken);
        if (_isDropped)
        {
            return false;
        }

        if (!isAll())
        {
            drops();
            return false;
        }

        LeaveOthers(false);
        _isTaking = false;
        return true;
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

        _chunks ??= aside.Of(0).Pages is { } pages ? new ChunkReader(pages) : null;
        return _chunks is not null && await AbsorbNextAsync(_chunks, isOne: true, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The distinct values of one share are counted, and forgotten; after the <paramref name="last"/> share, the counts are all
    /// that is left of them.
    /// </summary>
    internal ValueTask EndPassAsync(bool last, CancellationToken cancellationToken) =>
        DoAsync(static (table, last) => table.EndPass(last), last, cancellationToken);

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
            table.NumbersWhole = true;
        }

        table._depth = DepthUnder(of);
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

    private static int DepthUnder(Packets of) => of.ByValue || of.Part >= 0 ? 0 : of.Depth + of.Bits;

    /// <summary>
    /// Empties the table, which its reader read whole, for another packet of <paramref name="of"/>: its blocks serve it, and no
    /// object is made. False when it went to pages meanwhile, or when what it was is not what the packet asks for: runs of values
    /// each number their own, and a slot that counted its distinct values holds none any more.
    /// </summary>
    internal bool TryTurnTo(Packets of)
    {
        if (_space is not { } space || _disposed || of.Runs is not null || Keys is not { NumberedByValue: false } || !space.TryHold())
        {
            return false;
        }

        try
        {
            if (_isLaidOut || _counts || Top is not null)
            {
                return false;
            }

            (_isRead, _rest) = (false, default);
            Keep([], carry: false);
            _depth = DepthUnder(of);
            return true;
        }
        finally
        {
            space.EndHold();
        }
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

    /// <summary>An empty table that lays out by key what it takes of <paramref name="of"/>, packets by value (<see cref="PacketParts.ByKeyAsync"/>).</summary>
    internal AggregationPartition ByKey(Packets of)
    {
        AggregationPartition table = Alike();
        table._aside = new Packets(Work!, Packets.DeeperBits, of.KeyDepth);
        return table;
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

        return CountsByValue ? new Packets(Work!, Packets.DeeperBits, byValue: true) { KeyDepth = _depth } : new Packets(Work!, Packets.DeeperBits, _depth);
    }

    /// <summary>Absorbs the next chunk of <paramref name="from"/>, or all those of its next page; false past the last.</summary>
    private async ValueTask<bool> AbsorbNextAsync(ChunkReader from, bool isOne, CancellationToken cancellationToken)
    {
        while (true)
        {
            Task? landing;
            using (Step step = await _space!.StepAsync(cancellationToken))
            {
                if (TryAbsorb(in step, from, isOne, out landing) is { } absorbed)
                {
                    return absorbed;
                }
            }

            await Spool.LandedAsync(landing, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// <see cref="AbsorbNextAsync"/> within a step; null when a chunk is not in memory, or its groups found no room: it goes on
    /// at the next one, once <paramref name="landing"/> is over when there is one.
    /// </summary>
    private bool? TryAbsorb(in Step step, ChunkReader from, bool isOne, out Task? landing)
    {
        landing = null;
        try
        {
            Begin();
            while (true)
            {
                int groups = from.TryRead(in step, out landing);
                if (groups <= 0)
                {
                    return groups == 0 ? false : null;
                }

                AbsorbChunk(from.Chunk(in step), groups);
                from.Done(in step);
                if (isOne || !from.HasPage)
                {
                    return true;
                }
            }
        }
        catch (NoRoomException)
        {
            return null;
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
}
