using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Vorticity.Buffers;
using Vorticity.Execution;
using Vorticity.Paging;

namespace Vorticity.Aggregating;

/// <summary>The batches of a grouped result, as they are ready, in any order: its one reader takes them one after the other.</summary>
internal abstract class ResultParts
{
    /// <summary>Whether every operator of the query applied, its window with them, to all of the groups at once.</summary>
    internal virtual bool IsWhole => false;

    /// <summary>The next batch, which the reader gives back once read (<see cref="PartSlate.Give"/>); null past the last.</summary>
    internal abstract ValueTask<PartSlate?> NextAsync(CancellationToken cancellationToken);

    /// <summary>Stops the lanes that build ahead, and lets go of all they held.</summary>
    internal abstract ValueTask StopAsync();
}

/// <summary>The one group of an aggregation nothing was read for: the statistics answered it.</summary>
internal sealed class AnswerParts(AggregationOutcome answer, PartLane lane) : ResultParts
{
    private bool _given;

    internal override bool IsWhole => true;

    internal override async ValueTask<PartSlate?> NextAsync(CancellationToken cancellationToken)
    {
        if (_given)
        {
            return null;
        }

        _given = true;
        (Block<int> groups, int from, int to) = await lane.ChooseAsync(answer, chosen: false, cancellationToken).ConfigureAwait(false);
        return from < to ? await lane.BuildAsync(answer, groups, from, to, cuts: true, cancellationToken).ConfigureAwait(false) : null;
    }

    internal override ValueTask StopAsync()
    {
        answer.LetGo();
        lane.Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>The rows of one table that holds every group.</summary>
internal sealed class TableParts(TableRows rows, PartLane lane) : ResultParts
{
    internal override bool IsWhole => true;

    internal override ValueTask<PartSlate?> NextAsync(CancellationToken cancellationToken) => rows.NextAsync(cancellationToken);

    internal override async ValueTask StopAsync()
    {
        await rows.DisposeAsync().ConfigureAwait(false);
        lane.Dispose();
    }
}

/// <summary>
/// The packets of a group by, merged side by side, each into a table of its own, whose rows are given a batch at a time. A
/// lane has one packet at once, and one that outgrows the memory is cut again (<see cref="Packets.DeeperBits"/>).
/// </summary>
/// <remarks>
/// The reader is a lane as well: with nothing ready it merges the next packet itself, so that a result read on one core is
/// read on one core. A lane has one batch ready at once, and waits for the reader to take it with its table at rest: when
/// others lack room the engine has the batch let go of, which is made again when its turn comes, and the table laid out in
/// pages. A reader that stopped holds up nobody.
/// </remarks>
internal sealed class PacketParts : ResultParts
{
    private readonly AggregationPartition _kind;
    private readonly HeldTables? _held;
    private readonly RunTables? _together;
    private readonly Work _work;
    private readonly long _started;
    private readonly CancellationTokenSource _stopping;
    private readonly CancellationToken _token;
    private readonly Lock _gate = new Lock();

    // What is left to merge, the last cut first: pieces of one packet, whose pages are still in memory.
    private readonly Stack<(Packets Of, int Packet)> _left = [];

    private readonly Lane _own;
    private readonly List<Lane> _lanes = [];
    private readonly Channel<Lane>? _built;

    // The lanes beside the reader's, one more of which begins as one of the session's comes free, and their end, once nothing is
    // left for them to take.
    private readonly GrowingLanes? _crew;
    private Begun<int> _ending;
    private long _groups;
    private bool _stopped;

    /// <summary>
    /// The groups of <paramref name="packets"/>, merged into tables like <paramref name="kind"/> on <paramref name="lanes"/>
    /// lanes of <paramref name="budget"/>, the reader's one of them.
    /// </summary>
    /// <param name="kind">A table of the query's, empty.</param>
    /// <param name="packets">The packets every lane laid its groups out in.</param>
    /// <param name="held">The lanes' tables that hold groups of those packets still; null when none does.</param>
    /// <param name="together">The tables the lanes folded their rows into together, one a packet; null when each had its own.</param>
    /// <param name="builder">How the groups become batches.</param>
    /// <param name="lanes">The lanes, one at least.</param>
    /// <param name="budget">The session's lanes.</param>
    /// <param name="started">When the last row was read.</param>
    /// <param name="cancellationToken">Cancels the merge.</param>
    internal PacketParts(
        AggregationPartition kind, Packets packets, HeldTables? held, RunTables? together, PartBuilder builder, int lanes, LaneBudget budget, long started, CancellationToken cancellationToken)
    {
        _kind = kind;
        _held = held;
        _together = together;
        _work = kind.Work!;
        _started = started;
        _stopping = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _token = _stopping.Token;
        _own = new Lane(this, new PartLane(builder, _work, whole: false));
        for (int packet = packets.Count - 1; packet >= 0; packet--)
        {
            _left.Push((packets, packet));
        }

        int beside = Math.Min(lanes, _left.Count) - 1;
        if (beside <= 0)
        {
            return;
        }

        _built = Channel.CreateBounded<Lane>(new BoundedChannelOptions(beside) { SingleReader = true });
        for (int lane = 0; lane < beside; lane++)
        {
            _lanes.Add(new Lane(this, new PartLane(builder, _work, whole: false)));
        }

        _crew = new GrowingLanes(budget, beside, lane => PublishAsync(_lanes[lane], _built.Writer), HasMore, _work);
        _crew.Begin();
    }

    /// <summary>Whether a packet is left that no lane took.</summary>
    private bool HasMore()
    {
        lock (_gate)
        {
            return _left.Count > 0 && !_stopping.IsCancellationRequested;
        }
    }

    internal override async ValueTask<PartSlate?> NextAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            if (_built is not null && _built.Reader.TryRead(out Lane? ready))
            {
                return await ready.TakeAsync(cancellationToken).ConfigureAwait(false);
            }

            _crew?.Grow();
            if (await _own.NextAsync(cancellationToken).ConfigureAwait(false) is { } own)
            {
                return own;
            }

            if (_built is null)
            {
                return null;
            }

            End();
            if (!await HeldLane.AwaitAsync(_built.Reader.WaitToReadAsync(cancellationToken)).ConfigureAwait(false))
            {
                return null;
            }
        }
    }

    internal override async ValueTask StopAsync()
    {
        if (_stopped)
        {
            return;
        }

        _stopped = true;
        await _stopping.CancelAsync().ConfigureAwait(false);
        if (_built is { } built)
        {
            End();
            while (await WaitAsync(built.Reader).ConfigureAwait(false))
            {
                while (built.Reader.TryRead(out Lane? ready))
                {
                    ready.Stop();
                }
            }

            _ = await _ending.TakeAsync().ConfigureAwait(false);
            _crew!.Dispose();
        }

        await _own.DisposeAsync().ConfigureAwait(false);
        foreach (Lane lane in _lanes)
        {
            await lane.DisposeAsync().ConfigureAwait(false);
        }

        _kind.Dispose();
        _held?.Dispose();
        _together?.Dispose();
        _stopping.Dispose();
    }

    /// <summary>Whether a lane has more to say; a failure is not told a reader that stopped, but to the log.</summary>
    private static async ValueTask<bool> WaitAsync(ChannelReader<Lane> built)
    {
        try
        {
            return await built.WaitToReadAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception failure) when (failure is not OutOfMemoryException)
        {
            VortexTelemetry.LetGo(failure, "aggregation.release");
            return false;
        }
    }

    private async Task PublishAsync(Lane lane, ChannelWriter<Lane> writer)
    {
        try
        {
            await MergeAllAsync(lane, writer).ConfigureAwait(false);
        }
        catch
        {
            // One lane's failure stops the others.
            await _stopping.CancelAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task MergeAllAsync(Lane lane, ChannelWriter<Lane> writer)
    {
        while (await lane.MakeReadyAsync(_token).ConfigureAwait(false))
        {
            _crew!.Grow();

            // There is a place for each lane, which has one batch ready.
            _ = writer.TryWrite(lane);
            await HeldLane.AwaitReaderAsync(lane.WhenTakenAsync(), _token).ConfigureAwait(false);

            // Others may wait for the core: a query's packets do not keep it from the first to the last.
            await Lanes.YieldBehind();
            await HeldLane.GiveWayAsync(_token).ConfigureAwait(false);
        }
    }

    /// <summary>No lane begins any more once those that run have ended, and their batches are the last.</summary>
    private void End()
    {
        if (!_ending.IsHeld)
        {
            _ending.Keep(CompleteAsync());
        }
    }

    private async ValueTask<int> CompleteAsync()
    {
        Exception? failure = null;
        try
        {
            await _crew!.EndedAsync().ConfigureAwait(false);
        }
        catch (Exception error)
        {
            failure = error;
        }

        _built!.Writer.TryComplete(failure);
        return 0;
    }

    /// <summary>The next table, merged, <paramref name="spare"/> when it serves again; null when no packet is left to take.</summary>
    private async ValueTask<AggregationPartition?> NextTableAsync(AggregationPartition? spare, CancellationToken cancellationToken)
    {
        while (true)
        {
            Packets? of;
            int packet;
            lock (_gate)
            {
                (of, packet) = _left.TryPop(out (Packets Of, int Packet) next) ? next : default;
            }

            // One the lanes filled for the packet is its own; one read to its end serves another that has none.
            AggregationPartition? ready = of is not null && _together?.Packets == of ? _together.Take(packet) : null;
            AggregationPartition? again = spare;
            spare = null;
            if (of is null || ready is not null || again?.TryTurnTo(of) != true)
            {
                again?.Dispose();
                again = ready;
            }

            if (of is null)
            {
                return null;
            }

            again ??= _kind.ForPacket(of, packet: packet);
            if (await MergeAsync(of, packet, again, cancellationToken).ConfigureAwait(false) is { } table)
            {
                return table;
            }
        }
    }

    /// <summary>Counts the groups of a table, in the query's metrics.</summary>
    private void Met(AggregationPartition table)
    {
        AggregationPlan plan = _kind.Plan;
        plan.Held(table.GroupCount);
        lock (_gate)
        {
            _groups += table.GroupCount;
            plan.LastGroups = _groups;
            if (_left.Count == 0 && plan.LastRun is { } run)
            {
                plan.LastRun = run with { MergeTicks = Stopwatch.GetTimestamp() - _started };
            }
        }
    }

    /// <summary>
    /// Merges a packet into <paramref name="table"/>, empty or with what the lanes folded there together, which is let go of but for the one returned; null when it is empty, or when the engine had the table laid out meanwhile: what it was
    /// cut in is then left to merge.
    /// </summary>
    private async ValueTask<AggregationPartition?> MergeAsync(Packets of, int packet, AggregationPartition table, CancellationToken cancellationToken)
    {
        AggregationPartition? merged = null;
        try
        {
            if (_held is { } held && held.Packets == of)
            {
                await table.TakeHeldAsync(held, packet, cancellationToken).ConfigureAwait(false);
            }

            await table.AbsorbAsync(of, packet, cancellationToken).ConfigureAwait(false);
            of.LetGo(packet);
            await table.PinAsync(cancellationToken).ConfigureAwait(false);
            bool isWhole = !table.HasAside;
            merged = isWhole && table.GroupCount > 0 ? table : null;
            table.Unpin();
            if (isWhole)
            {
                return merged;
            }

            await table.EmptyAsync(cancellationToken).ConfigureAwait(false);
            Packets aside = table.TakeAside()!;
            aside = await ByKeyAsync(_kind, aside, cancellationToken).ConfigureAwait(false);
            if (aside.ByValue)
            {
                merged = await CountAsync(_kind, aside, cancellationToken).ConfigureAwait(false);
                return merged;
            }

            Cut(aside);
            return null;
        }
        finally
        {
            if (!ReferenceEquals(merged, table))
            {
                table.Dispose();
            }
        }
    }

    /// <summary>Leaves the packets a table was cut in to be merged, before the others.</summary>
    private void Cut(Packets packets)
    {
        lock (_gate)
        {
            for (int packet = packets.Count - 1; packet >= 0; packet--)
            {
                _left.Push((packets, packet));
            }
        }
    }

    /// <summary>
    /// <paramref name="packets"/>, or when they cut the values of too many groups for one table to count, the same groups in packets
    /// by key, each of a part of the groups with all their values.
    /// </summary>
    /// <remarks>
    /// Values are cut for a few groups that have too many of them. The lanes settle for it on the groups they met first, which a key
    /// whose rows lie together makes few: twelve thousand of three hundred values each were cut again without end, each share having
    /// all their keys.
    /// </remarks>
    internal static async ValueTask<Packets> ByKeyAsync(AggregationPartition kind, Packets packets, CancellationToken cancellationToken)
    {
        if (!packets.HasManyGroups(kind.Work!.Limit) || packets.KeyDepth > MostDepth)
        {
            return packets;
        }

        using AggregationPartition table = kind.ByKey(packets);
        for (int share = 0; share < packets.Count; share++)
        {
            await table.AbsorbAsync(packets, share, cancellationToken).ConfigureAwait(false);
            packets.LetGo(share);
        }

        await table.EmptyAsync(cancellationToken).ConfigureAwait(false);
        return table.TakeAside()!;
    }

    /// <summary>
    /// The table of groups whose distinct values no memory holds at once: one share of the values of all of them after the
    /// other, each counted then forgotten.
    /// </summary>
    internal static async ValueTask<AggregationPartition> CountAsync(AggregationPartition kind, Packets shares, CancellationToken cancellationToken)
    {
        AggregationPartition counted = kind.ForPacket(shares, counts: true);
        bool done = false;
        try
        {
            for (int share = 0; share < shares.Count; share++)
            {
                await CountAsync(kind, counted, shares, share, cancellationToken).ConfigureAwait(false);
            }

            await counted.EndPassAsync(last: true, cancellationToken).ConfigureAwait(false);
            done = true;
            return counted;
        }
        finally
        {
            if (!done)
            {
                counted.Dispose();
            }
        }
    }

    /// <summary>Counts one share of the values into <paramref name="counted"/>; one too large for the memory is cut in shares first.</summary>
    internal static async ValueTask CountAsync(AggregationPartition kind, AggregationPartition counted, Packets shares, int share, CancellationToken cancellationToken)
    {
        if (!IsLarge(shares, share, counted.Work!) || shares.Depth + shares.Bits > MostDepth)
        {
            counted.ShareFrom(shares.Depth + shares.Bits);
            await counted.AbsorbAsync(shares, share, cancellationToken).ConfigureAwait(false);
            shares.LetGo(share);
            await counted.EndPassAsync(last: false, cancellationToken).ConfigureAwait(false);
            return;
        }

        using AggregationPartition cutter = kind.ForPacket(shares, share);
        await cutter.AbsorbAsync(shares, share, cancellationToken).ConfigureAwait(false);
        shares.LetGo(share);
        await cutter.EmptyAsync(cancellationToken).ConfigureAwait(false);
        Packets? deeper = cutter.TakeAside();
        for (int smaller = 0; smaller < (deeper?.Count ?? 0); smaller++)
        {
            await CountAsync(kind, counted, deeper!, smaller, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Whether the pages of a share hold more values than are counted at once: it is cut in smaller shares first.</summary>
    internal static bool IsLarge(Packets shares, int share, Work work) => shares.BytesOf(share) > work.Limit / 16;

    // The bits of a hash past which cutting again tells nothing apart.
    private const int MostDepth = 48;

    /// <summary>One lane: a table at a time, its rows a batch at a time.</summary>
    private sealed class Lane(PacketParts parts, PartLane builds) : IAsyncDisposable
    {
        private readonly Lock _gate = new Lock();
        private readonly LaneSignal<bool> _taken = new LaneSignal<bool>();
        private TableRows? _rows;

        // The batch ready for the reader, until it takes it or the engine has it let go of.
        private PartSlate? _ready;

        /// <summary>Makes the next batch ready ahead of the reader, whom the lane then waits for (<see cref="WhenTakenAsync"/>). False when no packet is left.</summary>
        internal async ValueTask<bool> MakeReadyAsync(CancellationToken cancellationToken)
        {
            if (await NextAsync(cancellationToken, isAhead: true).ConfigureAwait(false) is not { } slate)
            {
                return false;
            }

            _taken.Reset();
            lock (_gate)
            {
                _ready = slate;
            }

            builds.LetReadyGo ??= LetReadyGo;
            builds.Room.HoldAhead();
            return true;
        }

        /// <summary>Until the reader took the batch made ready.</summary>
        internal ValueTask WhenTakenAsync() => _taken.WaitAsync();

        /// <summary>The batch made ready, or made again here when it was let go of meanwhile; the lane then goes on. For the reader.</summary>
        internal async ValueTask<PartSlate> TakeAsync(CancellationToken cancellationToken)
        {
            try
            {
                PartSlate? slate;
                lock (_gate)
                {
                    (slate, _ready) = (_ready, null);
                }

                return slate ?? await _rows!.AgainAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _taken.Set(true);
            }
        }

        /// <summary>Lets the batch made ready go for good, and the lane go on, which is told to stop.</summary>
        internal void Stop()
        {
            LetReadyGo();
            _taken.Set(true);
        }

        /// <summary>Lets go of the batch made ready, on the flow of whoever lacks the room.</summary>
        private void LetReadyGo()
        {
            PartSlate? slate;
            lock (_gate)
            {
                (slate, _ready) = (_ready, null);
            }

            slate?.Release();
        }

        /// <summary>The next batch; null when no packet is left.</summary>
        internal async ValueTask<PartSlate?> NextAsync(CancellationToken cancellationToken, bool isAhead = false)
        {
            AggregationPartition? spare = null;
            while (true)
            {
                if (_rows is { } rows)
                {
                    if (await rows.NextAsync(cancellationToken, isAhead).ConfigureAwait(false) is { } slate)
                    {
                        return slate;
                    }

                    _rows = null;
                    spare = rows.TakeRead();
                    if (spare is null)
                    {
                        await rows.DisposeAsync().ConfigureAwait(false);
                    }
                }

                AggregationPartition? again = spare;
                spare = null;
                if (await parts.NextTableAsync(again, cancellationToken).ConfigureAwait(false) is not { } table)
                {
                    return null;
                }

                _rows = new TableRows(table, builds);
                if (await _rows.TryChooseAsync(cancellationToken).ConfigureAwait(false))
                {
                    parts.Met(table);
                    continue;
                }

                Packets packets = await ByKeyAsync(parts._kind, await _rows.CutAsync(cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
                TableRows cut = _rows;
                _rows = null;
                await cut.DisposeAsync().ConfigureAwait(false);
                if (!packets.ByValue)
                {
                    parts.Cut(packets);
                    continue;
                }

                _rows = new TableRows(await CountAsync(parts._kind, packets, cancellationToken).ConfigureAwait(false), builds);
                if (!await _rows.TryChooseAsync(cancellationToken).ConfigureAwait(false))
                {
                    throw new InvalidOperationException("A table of counts was cut, which holds nothing to cut.");
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (_rows is not null)
            {
                await _rows.DisposeAsync().ConfigureAwait(false);
                _rows = null;
            }

            builds.Dispose();
        }
    }
}
