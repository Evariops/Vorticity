using System;
using System.Diagnostics;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Execution;
using Vorticity.Paging;

namespace Vorticity.Aggregating;

/// <summary>
/// A pass whose every row is folded: the tables of its lanes, and the packets they laid their groups out in when the memory
/// was short. Their groups are then joined, each met by several lanes: in one table, or a packet at a time.
/// </summary>
internal sealed class AggregationPass : IDisposable
{
    /// <summary>The groups the lanes hold together up to which one table takes the others', in series.</summary>
    private const int FewGroups = 65_536;

    /// <summary>The bytes of the tables one takes in series at most.</summary>
    private const long FewBytes = 32L << 20;

    /// <summary>The groups a packet is meant to hold, about: a table of them stays in the caches of a core.</summary>
    private const int PacketGroups = 32_768;

    /// <summary>The bytes of the lanes' tables a packet is meant to merge, about.</summary>
    private const long PacketBytes = 8L << 20;

    /// <summary>The values of a column for each packet, at least, for the packets to be cut by it: fewer would fill them unevenly.</summary>
    private const int ValuesPerPacket = 256;

    /// <summary>The bits of the most packets a pass that never lacked memory lays its groups out in.</summary>
    private const int MostBits = 9;

    private AggregationPartition?[] _tables;
    private readonly AggregationPlan _plan;
    private readonly VortexSession _session;
    private readonly Work _work;
    private readonly long _ended;
    private readonly int _lanes = 1;
    private Packets _packets = null!;
    private readonly PassPackets? _shared;

    // The tables that stay in memory for the packets to be merged from.
    private HeldTables? _held;

    // A table like the lanes', empty, once their groups are in packets.
    private AggregationPartition? _kind;
    private bool _kindTaken;

    /// <summary>A pass nothing was read for: <paramref name="answer"/> is what the statistics say.</summary>
    internal AggregationPass(AggregationOutcome answer, VortexSession session, Work work)
    {
        Answer = answer;
        _plan = answer.Plan;
        _session = session;
        _work = work;
        _tables = [];
    }

    /// <summary>The pass that filled <paramref name="tables"/>, a lane's each, which laid out in <paramref name="packets"/> what the memory did not hold.</summary>
    internal AggregationPass(AggregationPlan plan, AggregationPartition[] tables, PassPackets packets, VortexSession session, Work work)
    {
        _plan = plan;
        _tables = [.. tables];
        _lanes = tables.Length;
        _shared = packets;
        work.IsEnding = true;
        _session = session;
        _work = work;
        _ended = Stopwatch.GetTimestamp();
        AggregationRun.Lane[] lanes = new AggregationRun.Lane[tables.Length];
        long state = 0;
        (long range, long code, long hashed) = (0, 0, 0);
        for (int lane = 0; lane < lanes.Length; lane++)
        {
            AggregationPartition table = tables[lane];
            (long arrays, long bytes, long copied) = table.Growth;
            lanes[lane] = new AggregationRun.Lane(table.ActiveTicks, table.Ranges, table.GroupsAtEnd, table.RowsFolded, arrays, bytes, copied);
            state += table.Present;
            (long byRange, long byCode, long byHash) = table.Blocks;
            (range, code, hashed) = (range + byRange, code + byCode, hashed + byHash);
        }

        plan.LastRun = new AggregationRun(lanes, 0, 0, state);
        plan.LastKeyBlocks = (range, code, hashed);
    }

    /// <summary>What the statistics answered, when nothing was read.</summary>
    internal AggregationOutcome? Answer { get; }

    /// <summary>The table of the one group of an aggregation without a key, pinned, the caller's from now on.</summary>
    internal async ValueTask<AggregationPartition> OneAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            AggregationPartition table = await JoinAsync(cancellationToken).ConfigureAwait(false) ?? await CountAsync(cancellationToken).ConfigureAwait(false);
            await table.PinAsync(cancellationToken).ConfigureAwait(false);
            if (!table.HasAside)
            {
                return table;
            }

            // Its values went to pages before it was read.
            _tables = [table];
            table.Unpin();
        }
    }

    /// <summary>How many groups there are, a null's aside, of a pass with no aggregate: none of them is built.</summary>
    internal async ValueTask<long> CountGroupsAsync(CancellationToken cancellationToken)
    {
        if (await JoinAsync(cancellationToken).ConfigureAwait(false) is { } joined)
        {
            using (joined)
            {
                await joined.PinAsync(cancellationToken).ConfigureAwait(false);
                return ValuesOf(joined);
            }
        }

        AggregationPartition kind = _kind!;
        using RunTables? together = _shared?.TakeTogether();
        int[] next = [-1];
        long[] counted = new long[_work.Lanes(Math.Min(_lanes, _packets.Count))];
        await Lanes.ForAsync(
            _session.Lanes, counted.Length, counted.Length,
            async (lane, token) =>
            {
                AggregationPartition? table = null;
                try
                {
                    int packet;
                    while ((packet = Interlocked.Increment(ref next[0])) < _packets.Count)
                    {
                        if (together?.Take(packet) is { } ready)
                        {
                            table?.Dispose();
                            table = ready;
                        }
                        else if (table?.TryTurnTo(_packets) != true)
                        {
                            table?.Dispose();
                            table = kind.ForPacket(_packets, packet: packet);
                        }

                        counted[lane] += await CountGroupsAsync(kind, table, _held, _packets, packet, token).ConfigureAwait(false);
                    }
                }
                finally
                {
                    table?.Dispose();
                }
            },
            cancellationToken,
            _work).ConfigureAwait(false);
        long count = 0;
        foreach (long some in counted)
        {
            count += some;
        }

        _plan.LastRun = _plan.LastRun! with { MergeTicks = Stopwatch.GetTimestamp() - _ended, MergeParts = _packets.Count };
        return count;
    }

    /// <summary>The values of packet <paramref name="packet"/>, met in <paramref name="table"/>, empty; one that outgrows the memory is cut again.</summary>
    private static async ValueTask<long> CountGroupsAsync(
        AggregationPartition kind, AggregationPartition table, HeldTables? held, Packets of, int packet, CancellationToken cancellationToken)
    {
        if (held is not null)
        {
            await table.TakeHeldAsync(held, packet, cancellationToken).ConfigureAwait(false);
        }

        await table.AbsorbAsync(of, packet, cancellationToken).ConfigureAwait(false);
        of.LetGo(packet);
        await table.PinAsync(cancellationToken).ConfigureAwait(false);
        if (!table.HasAside)
        {
            long values = ValuesOf(table);
            table.Unpin(default, 0, 0);
            return values;
        }

        long count = 0;
        table.Unpin();
        await table.EmptyAsync(cancellationToken).ConfigureAwait(false);
        Packets deeper = table.TakeAside()!;
        for (int smaller = 0; smaller < deeper.Count; smaller++)
        {
            using AggregationPartition some = kind.ForPacket(deeper, packet: smaller);
            count += await CountGroupsAsync(kind, some, held: null, deeper, smaller, cancellationToken).ConfigureAwait(false);
        }

        return count;
    }

    private static long ValuesOf(AggregationPartition table) => table.GroupCount - (table.Keys!.NullNumber >= 0 ? 1 : 0);

    /// <summary>The rows of the groups of <paramref name="query"/>: of one table when they are few, or a packet of them at a time.</summary>
    internal async ValueTask<ResultParts> PartsAsync(AggregationQuery query, PartBuilder builder, CancellationToken cancellationToken)
    {
        if (Answer is { } answer)
        {
            return new AnswerParts(answer, new PartLane(builder, _work, whole: true));
        }

        AggregationPartition? table = await JoinAsync(cancellationToken).ConfigureAwait(false);
        if (table is null)
        {
            if (_held is { } held && _packets.HasManyGroups(_work.Limit))
            {
                await held.LayOutAsync(cancellationToken).ConfigureAwait(false);
                held.Dispose();
                _held = null;
            }

            _packets = _held is null ? await PacketParts.ByKeyAsync(_kind!, _packets, cancellationToken).ConfigureAwait(false) : _packets;
            if (!_packets.ByValue)
            {
                return Packed(_kind!, builder, cancellationToken);
            }

            table = await CountAsync(cancellationToken).ConfigureAwait(false);
        }

        return await WholeAsync(table, builder, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// One table of every group, the lanes' few put in the largest of them, the caller's from now on; null when they are many,
    /// or some went to pages: then all of them did (<see cref="_packets"/>).
    /// </summary>
    private async ValueTask<AggregationPartition?> JoinAsync(CancellationToken cancellationToken)
    {
        // Pinned, so that what is said of each stays true.
        foreach (AggregationPartition? table in _tables)
        {
            await table!.PinAsync(cancellationToken, keepsUnmet: true).ConfigureAwait(false);
        }

        if (!StaysWhole())
        {
            await LayOutAsync(cancellationToken).ConfigureAwait(false);
            return null;
        }

        foreach (AggregationPartition? table in _tables)
        {
            await table!.PinAsync(cancellationToken).ConfigureAwait(false);
        }

        int into = 0;
        for (int lane = 1; lane < _tables.Length; lane++)
        {
            into = _tables[lane]!.Present > _tables[into]!.Present ? lane : into;
        }

        AggregationPartition joined = _tables[into]!;
        _tables[into] = null;
        bool done = false;
        try
        {
            // It may go while it takes the others', which then follow it: a merge goes on where it was.
            joined.Unpin();
            long entries = 0;
            for (int lane = 0; lane < _tables.Length; lane++)
            {
                if (_tables[lane] is not { } other)
                {
                    continue;
                }

                if (other.RowsFolded > 0)
                {
                    entries += other.GroupCount;
                    await joined.MergeAsync(other, cancellationToken).ConfigureAwait(false);
                }

                other.Dispose();
                _tables[lane] = null;
            }

            _plan.LastRun = _plan.LastRun! with { MergeTicks = Stopwatch.GetTimestamp() - _ended, MergeEntries = entries };
            await joined.PinAsync(cancellationToken).ConfigureAwait(false);
            bool isWhole = !joined.HasAside;
            _plan.LastGroups = joined.GroupCount;
            _plan.Held(joined.GroupCount);
            joined.Unpin();
            done = isWhole;
            if (!isWhole)
            {
                await joined.EmptyAsync(cancellationToken).ConfigureAwait(false);
                _packets = joined.TakeAside()!;
                _kind = joined.Alike();
            }

            return isWhole ? joined : null;
        }
        finally
        {
            if (!done)
            {
                joined.Dispose();
            }
        }
    }

    /// <summary>
    /// The rows of <paramref name="table"/>, which holds every group: its reader is one lane, and the operators apply to all of
    /// its groups at once. With no room to choose among them beside it, its groups are read a packet at a time instead.
    /// </summary>
    private async ValueTask<ResultParts> WholeAsync(AggregationPartition table, PartBuilder builder, CancellationToken cancellationToken)
    {
        while (true)
        {
            PartLane lane = new PartLane(builder, _work, whole: true);
            TableRows rows = new TableRows(table, lane);
            AggregationPartition? kind = null;
            bool kept = false;
            try
            {
                if (await rows.TryChooseAsync(cancellationToken).ConfigureAwait(false))
                {
                    kept = true;
                    return new TableParts(rows, lane);
                }

                _packets = await rows.CutAsync(cancellationToken).ConfigureAwait(false);
                kind = table.Alike();
                _packets = await PacketParts.ByKeyAsync(kind, _packets, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                if (!kept)
                {
                    await rows.DisposeAsync().ConfigureAwait(false);
                    lane.Dispose();
                }
            }

            if (!_packets.ByValue)
            {
                return Packed(kind, builder, cancellationToken);
            }

            // The distinct values of a few groups, or of the only one, left: they are counted a share at a time.
            using (kind)
            {
                table = await PacketParts.CountAsync(kind, _packets, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Lets go of the tables nobody took.</summary>
    public void Dispose()
    {
        foreach (AggregationPartition? table in _tables)
        {
            table?.Dispose();
        }

        _held?.Dispose();
        _shared?.TakeTogether()?.Dispose();
        if (!_kindTaken)
        {
            _kind?.Dispose();
        }
    }

    /// <summary>
    /// Whether one table is to hold every group: one lane's alone, those of lanes that hold few of them, or the best each, or
    /// those that cannot be laid out in pages. Not once some of them were. Of tables that are pinned.
    /// </summary>
    private bool StaysWhole()
    {
        long groups = 0;
        long bytes = 0;
        long most = 0;
        if (_shared?.Together is not null || Array.Exists(_tables, static table => table!.HasAside || table.IsLaid))
        {
            return false;
        }

        foreach (AggregationPartition? table in _tables)
        {
            if ((table!.Top is not null || !table.CanLayOut) && table.RowsFolded > 0)
            {
                return true;
            }

            // One no row was folded into holds nothing to merge.
            if (table.RowsFolded > 0)
            {
                groups += table.GroupCount;
                bytes += table.Present;
                most = Math.Max(most, table.Present);
            }
        }

        return _tables.Length == 1 || bytes == most || (groups <= FewGroups && bytes - most <= Math.Min(_work.Sure / 2, FewBytes));
    }

    private ResultParts Packed(AggregationPartition kind, PartBuilder builder, CancellationToken cancellationToken)
    {
        _kindTaken |= ReferenceEquals(kind, _kind);
        int lanes = _work.Lanes(_lanes);
        RunTables? together = _shared?.TakeTogether();
        _plan.LastRun = _plan.LastRun! with { MergeParts = _packets.Count, IsTogether = together is not null };
        _plan.LastGroups = 0;
        HeldTables? held = _held;
        _held = null;
        return new PacketParts(kind, _packets, held, together, builder, lanes, _session.Lanes, _ended, cancellationToken);
    }

    /// <summary>
    /// The runs of values the tables' keys are cut by, when all of them number their <paramref name="groups"/> groups together
    /// by value over one span, which they fill well enough; null otherwise.
    /// </summary>
    private static ValueRuns? RunsOf(AggregationPartition?[] tables, long groups)
    {
        (long Least, ulong Span)? span = tables[0]!.Keys!.ValueSpan;
        return span is { } known && known.Span <= int.MaxValue && known.Span / SparseRun <= (ulong)groups && Array.TrueForAll(tables, table => table!.Keys!.ValueSpan == span)
            ? new ValueRuns(known.Least, known.Span, ValueRuns.CachedShift)
            : null;
    }

    /// <summary>The values of the span for each group the tables hold past which a run holds too few to be worth a packet.</summary>
    private const int SparseRun = 16;

    /// <summary>
    /// The groups of every lane by packet, listed side by side: in the packets the first of them began, or in as many as the
    /// groups fill. The tables stay in memory, for the packets to be merged from; one there is no room to list goes to pages.
    /// </summary>
    private async ValueTask LayOutAsync(CancellationToken cancellationToken)
    {
        long groups = 0;
        long bytes = 0;
        long entries = 0;
        foreach (AggregationPartition? table in _tables)
        {
            groups += table!.GroupCount;
            bytes += table.Present;
            entries += table.GroupsAtEnd;
        }

        _kind ??= _tables[0]!.Alike();
        _packets = _shared!.Settled ?? _shared.Settle(NewPackets(groups, bytes));
        foreach (AggregationPartition? table in _tables)
        {
            table!.Shared = _shared;
            if (_packets.ByValue)
            {
                await table.PinAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        // From here on another may ask one to go: where they all go is settled.
        foreach (AggregationPartition? table in _tables)
        {
            table!.Unpin();
        }

        _plan.LastRun = _plan.LastRun! with { MergeEntries = entries };
        AggregationPartition[] tables = Array.ConvertAll(_tables, static table => table!);

        // Folded together, the packets have tables already, which no merge may let go of to begin again: what little the lanes had
        // of their own before comes to them by pages, a chunk after the other.
        HeldTables? held = _held = _shared.Together is null ? new HeldTables(tables, _packets) : null;
        await Lanes.ForAsync(
            _session.Lanes, tables.Length, tables.Length,
            async (lane, token) =>
            {
                if (held is null)
                {
                    await tables[lane].EmptyAsync(token).ConfigureAwait(false);
                    return;
                }

                await tables[lane].HoldAsync(held, token).ConfigureAwait(false);
            },
            cancellationToken,
            _work).ConfigureAwait(false);
        if (held is null)
        {
            Array.ForEach(tables, static table => table.Dispose());
        }

        _tables = [];
    }

    /// <summary>
    /// The packets for tables none of which was laid out: by value when a few groups have many distinct ones; by runs of an
    /// integer key's values, or by its hash, as many as the groups and their bytes fill.
    /// </summary>
    private Packets NewPackets(long groups, long bytes)
    {
        if (Array.Exists(_tables, static table => table!.CountsByValue))
        {
            return new Packets(_work, LaidPairs<int>.PartBits, byValue: true);
        }

        if (RunsOf(_tables, groups) is { } runs)
        {
            return new Packets(_work, runs);
        }

        // Enough of them for each lane to have several, unless the groups are fewer.
        long worth = Math.Max(Math.Max(groups / PacketGroups, bytes / PacketBytes), 2L * _tables.Length);
        int bits = Math.Clamp(BitOperations.Log2((ulong)Math.Min(worth, Math.Max(1, groups / _tables.Length))) + 1, 1, MostBits);
        return new Packets(_work, bits, part: _tables[0]!.Keys!.WidestPart(ValuesPerPacket << bits));
    }

    /// <summary>
    /// The one group of an aggregation whose distinct values the lanes laid out, or are to: a share of them counted at a time
    /// on each lane, in a table of its own, then the counts of all of them added.
    /// </summary>
    private async ValueTask<AggregationPartition> CountAsync(CancellationToken cancellationToken)
    {
        AggregationPartition kind = _kind!;
        HeldTables? held = _held;
        AggregationPartition? whole = held is null ? null : kind.ForPacket(_packets, counts: true);
        AggregationPartition?[] counted = new AggregationPartition?[_work.Lanes(Math.Min(_lanes, _packets.Count))];
        int[] next = [-1];
        try
        {
            int[][] maps = whole is null ? [] : await whole.TakeStatesAsync(held!, cancellationToken).ConfigureAwait(false);
            await Lanes.ForAsync(
                _session.Lanes, counted.Length, counted.Length,
                async (lane, token) =>
                {
                    AggregationPartition table = counted[lane] = kind.ForPacket(_packets, counts: true);
                    if (whole is not null)
                    {
                        await table.NumberAsAsync(whole, token).ConfigureAwait(false);
                    }

                    int share;
                    while ((share = Interlocked.Increment(ref next[0])) < _packets.Count)
                    {
                        if (held is not null)
                        {
                            await table.CountHeldAsync(held, share, maps, token).ConfigureAwait(false);
                        }

                        await PacketParts.CountAsync(kind, table, _packets, share, token).ConfigureAwait(false);
                    }

                    await table.EndPassAsync(last: true, token).ConfigureAwait(false);
                },
                cancellationToken,
                _work).ConfigureAwait(false);
            AggregationPartition first = whole ?? counted[0]!;
            first.Unpin();
            for (int lane = whole is null ? 1 : 0; lane < counted.Length; lane++)
            {
                if (counted[lane] is { } other)
                {
                    await other.PinAsync(cancellationToken).ConfigureAwait(false);
                    await first.MergeAsync(other, cancellationToken).ConfigureAwait(false);
                    counted[lane] = null;
                }
            }

            _plan.LastRun = _plan.LastRun! with { MergeTicks = Stopwatch.GetTimestamp() - _ended, MergeParts = _packets.Count };
            _plan.LastGroups = first.GroupCount;
            _plan.Held(first.GroupCount);
            (counted[0], whole) = (null, null);
            return first;
        }
        finally
        {
            whole?.Dispose();
            foreach (AggregationPartition? table in counted)
            {
                table?.Dispose();
            }
        }
    }
}
