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
    private const int PacketGroups = 65_536;

    /// <summary>The bits of the most packets a pass that never lacked memory lays its groups out in.</summary>
    private const int MostBits = 6;

    private readonly AggregationPartition?[] _tables;
    private readonly AggregationPlan _plan;
    private readonly VortexSession _session;
    private readonly Work _work;
    private readonly long _ended;
    private Packets _packets;

    /// <summary>A pass nothing was read for: <paramref name="answer"/> is what the statistics say.</summary>
    internal AggregationPass(AggregationOutcome answer, VortexSession session, Work work)
    {
        Answer = answer;
        _plan = answer.Plan;
        _session = session;
        _work = work;
        _tables = [];
        _packets = null!;
    }

    /// <summary>The pass that filled <paramref name="tables"/>, a lane's each, which laid out in <paramref name="packets"/> what the memory did not hold.</summary>
    internal AggregationPass(AggregationPlan plan, AggregationPartition[] tables, Packets packets, VortexSession session, Work work)
    {
        _plan = plan;
        _tables = [.. tables];
        _packets = packets;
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

    /// <summary>The one table that holds every group, the caller's from now on: an aggregation's without a key, or a few groups'.</summary>
    /// <exception cref="InvalidOperationException">The groups are many, or some went to pages: they are read a packet at a time (<see cref="PartsAsync"/>).</exception>
    internal async ValueTask<AggregationPartition> JoinAsync(CancellationToken cancellationToken)
    {
        if (_tables.Length > 1 && !StaysWhole())
        {
            if (_tables[0]!.Keys is not null)
            {
                throw new InvalidOperationException("The groups of a key are read a packet at a time.");
            }

            return await CountAsync(cancellationToken).ConfigureAwait(false);
        }

        if (_tables.Length == 1 && _tables[0]!.HasAside)
        {
            return await CountAsync(cancellationToken).ConfigureAwait(false);
        }

        // Into the largest of them, those that hold nothing left out.
        int into = 0;
        for (int lane = 1; lane < _tables.Length; lane++)
        {
            into = _tables[lane]!.Present > _tables[into]!.Present ? lane : into;
        }

        AggregationPartition joined = Taken(into);
        bool done = false;
        try
        {
            long entries = 0;
            for (int lane = 0; lane < _tables.Length; lane++)
            {
                if (_tables[lane] is not { } other)
                {
                    continue;
                }

                await other.PinAsync(cancellationToken).ConfigureAwait(false);
                entries += other.RowsFolded > 0 ? other.GroupCount : 0;
                if (other.RowsFolded > 0)
                {
                    await joined.MergeAsync(other, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    other.Dispose();
                }

                _tables[lane] = null;
            }

            _plan.LastRun = _plan.LastRun! with { MergeTicks = Stopwatch.GetTimestamp() - _ended, MergeEntries = entries };
            _plan.LastGroups = joined.GroupCount;
            _plan.Held(joined.GroupCount);
            done = true;
            return joined;
        }
        finally
        {
            if (!done)
            {
                joined.Dispose();
            }
        }
    }

    /// <summary>The rows of the groups of <paramref name="query"/>: of one table when they are few, or a packet of them at a time.</summary>
    internal async ValueTask<ResultParts> PartsAsync(AggregationQuery query, PartBuilder builder, CancellationToken cancellationToken)
    {
        if (Answer is { } answer)
        {
            return new AnswerParts(answer, new PartLane(builder, _work, whole: true));
        }

        bool grouped = _tables[0]!.Keys is not null;
        if (!grouped || StaysWhole())
        {
            return await WholeAsync(await JoinAsync(cancellationToken).ConfigureAwait(false), builder, cancellationToken).ConfigureAwait(false);
        }

        await LayOutAsync(cancellationToken).ConfigureAwait(false);
        return Packed(_tables[0]!.Alike(), builder, cancellationToken);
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
    }

    /// <summary>
    /// Whether one table is to hold every group: one lane's alone, those of lanes that hold few of them, or those that cannot
    /// be laid out in pages. Not once some of them were.
    /// </summary>
    private bool StaysWhole()
    {
        long groups = 0;
        long bytes = 0;
        long most = 0;
        foreach (AggregationPartition? table in _tables)
        {
            if (table!.HasAside)
            {
                return false;
            }

            if (!table.CanLayOut && table.RowsFolded > 0)
            {
                return true;
            }

            groups += table.GroupCount;
            bytes += table.Present;
            most = Math.Max(most, table.Present);
        }

        return _tables.Length == 1 || (groups <= FewGroups && bytes - most <= Math.Min(_work.Limit / 4, FewBytes));
    }

    private ResultParts Packed(AggregationPartition kind, PartBuilder builder, CancellationToken cancellationToken)
    {
        int lanes = _work.Lanes(Math.Max(_tables.Length, 1), AggregationEngine.LanePages);
        _plan.LastRun = _plan.LastRun! with { MergeParts = _packets.Count };
        return new PacketParts(kind, _packets, builder, lanes, _session.Lanes, _ended, cancellationToken);
    }

    /// <summary>Every lane lays its groups out, side by side: in the packets the first of them began, or in as many as the groups fill.</summary>
    private async ValueTask LayOutAsync(CancellationToken cancellationToken)
    {
        long groups = 0;
        bool begun = false;
        long entries = 0;
        foreach (AggregationPartition? table in _tables)
        {
            groups += table!.GroupCount;
            begun |= table.HasAside;
            entries += table.GroupsAtEnd;
        }

        if (!begun && _tables[0]!.Keys is not null)
        {
            int bits = Math.Clamp(BitOperations.Log2((ulong)Math.Max(1, groups / PacketGroups)) + 1, 1, MostBits);
            _packets = new Packets(_work, bits);
            foreach (AggregationPartition? table in _tables)
            {
                table!.Shared = _packets;
            }
        }

        _plan.LastRun = _plan.LastRun! with { MergeEntries = entries };
        await Lanes.ForAsync(
            _session.Lanes, _tables.Length, _tables.Length, (lane, token) => _tables[lane]!.EmptyAsync(token), cancellationToken).ConfigureAwait(false);
        foreach (AggregationPartition? table in _tables)
        {
            _ = table!.TakeAside();
        }
    }

    /// <summary>
    /// The one group of an aggregation whose distinct values the lanes laid out, or are to: a share of them counted at a time
    /// on each lane, in a table of its own, then the counts of all of them added.
    /// </summary>
    private async ValueTask<AggregationPartition> CountAsync(CancellationToken cancellationToken)
    {
        await LayOutAsync(cancellationToken).ConfigureAwait(false);
        AggregationPartition kind = _tables[0]!;
        AggregationPartition?[] counted = new AggregationPartition?[_work.Lanes(Math.Min(_tables.Length, _packets.Count), AggregationEngine.LanePages)];
        int[] next = [-1];
        try
        {
            await Lanes.ForAsync(
                _session.Lanes, counted.Length, counted.Length,
                async (lane, token) =>
                {
                    AggregationPartition table = counted[lane] = kind.ForPacket(_packets, counts: true);
                    int share;
                    while ((share = Interlocked.Increment(ref next[0])) < _packets.Count)
                    {
                        await PacketParts.CountAsync(kind, table, _packets, share, token).ConfigureAwait(false);
                    }

                    table.EndCounts();
                },
                cancellationToken).ConfigureAwait(false);
            AggregationPartition first = counted[0]!;
            for (int lane = 1; lane < counted.Length; lane++)
            {
                if (counted[lane] is { } other)
                {
                    await other.PinAsync(cancellationToken).ConfigureAwait(false);
                    await first.MergeAsync(other, cancellationToken).ConfigureAwait(false);
                    counted[lane] = null;
                }
            }

            _plan.LastRun = _plan.LastRun! with { MergeTicks = Stopwatch.GetTimestamp() - _ended, MergeParts = _packets.Count };
            _plan.LastGroups = 1;
            _plan.Held(1);
            counted[0] = null;
            return first;
        }
        finally
        {
            foreach (AggregationPartition? table in counted)
            {
                table?.Dispose();
            }
        }
    }

    private AggregationPartition Taken(int lane)
    {
        AggregationPartition table = _tables[lane]!;
        _tables[lane] = null;
        return table;
    }
}
