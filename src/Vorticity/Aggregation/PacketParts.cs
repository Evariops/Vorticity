using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Vorticity.Execution;
using Vorticity.Paging;

namespace Vorticity.Aggregating;

/// <summary>The batches of a grouped result, as they are ready, in any order: its one reader takes them one after the other.</summary>
internal abstract class ResultParts
{
    /// <summary>The next batch, which the reader gives back once read (<see cref="PartSlate.Give"/>); null past the last.</summary>
    internal abstract ValueTask<PartSlate?> NextAsync(CancellationToken cancellationToken);

    /// <summary>Stops the lanes that build ahead, and lets go of all they held.</summary>
    internal abstract ValueTask StopAsync();
}

/// <summary>
/// The packets of a group by, merged side by side, each into a table of its own, whose rows are given a batch at a time. A
/// lane has one packet at once, and one that outgrows the memory is cut again (<see cref="Packets.DeeperBits"/>).
/// </summary>
/// <remarks>
/// The reader is a lane as well: with nothing ready it merges the next packet itself, so that a result read on one core is
/// read on one core. A lane whose batch nobody has taken yet waits with its table at rest: the engine lays it out in pages if
/// others lack room, and a reader that stopped holds up nobody.
/// </remarks>
internal sealed class PacketParts : ResultParts
{
    private readonly AggregationPartition _kind;
    private readonly Work _work;
    private readonly long _started;
    private readonly CancellationTokenSource _stopping;
    private readonly CancellationToken _token;
    private readonly Lock _gate = new Lock();

    // What is left to merge, the last cut first: pieces of one packet, whose pages are still in memory.
    private readonly Stack<(Packets Of, int Packet)> _left = [];
    private AggregationPartition? _ready;

    private readonly Lane _own;
    private readonly List<Lane> _lanes = [];
    private readonly ChannelReader<PartSlate>? _built;
    private readonly Task _running;
    private long _groups;
    private bool _stopped;

    /// <summary>The rows of <paramref name="table"/>, which holds every group; with <paramref name="whole"/>, every operator applies to it.</summary>
    internal PacketParts(AggregationPartition table, PartBuilder builder, bool whole, long started, CancellationToken cancellationToken)
        : this(table, table, null, builder, 0, null, whole, started, cancellationToken)
    {
    }

    /// <summary>
    /// The groups of <paramref name="packets"/>, merged into tables like <paramref name="kind"/> on <paramref name="lanes"/>
    /// lanes beside the reader's.
    /// </summary>
    internal PacketParts(
        AggregationPartition kind, Packets packets, PartBuilder builder, int lanes, LaneBudget budget, long started, CancellationToken cancellationToken)
        : this(kind, null, packets, builder, lanes, budget, whole: false, started, cancellationToken)
    {
    }

    private PacketParts(
        AggregationPartition kind, AggregationPartition? ready, Packets? packets, PartBuilder builder, int lanes, LaneBudget? budget, bool whole, long started,
        CancellationToken cancellationToken)
    {
        _kind = kind;
        _ready = ready;
        _work = kind.Work!;
        _started = started;
        _stopping = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _token = _stopping.Token;
        _own = new Lane(this, new PartLane(builder, _work, whole));
        for (int packet = (packets?.Count ?? 0) - 1; packet >= 0; packet--)
        {
            _left.Push((packets!, packet));
        }

        lanes = Math.Min(lanes, _left.Count - 1);
        if (lanes <= 0 || budget is null)
        {
            _running = Task.CompletedTask;
            return;
        }

        Channel<PartSlate> built = Channel.CreateBounded<PartSlate>(new BoundedChannelOptions(lanes) { SingleReader = true });
        _built = built.Reader;
        for (int lane = 0; lane < lanes; lane++)
        {
            _lanes.Add(new Lane(this, new PartLane(builder, _work, whole)));
        }

        Task[] running = Lanes.Start(budget, lanes, lane => new ValueTask(PublishAsync(_lanes[lane], built.Writer)));
        _running = CompleteAsync(running, built.Writer);
    }

    internal override async ValueTask<PartSlate?> NextAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            if (_built is not null && _built.TryRead(out PartSlate? ready))
            {
                return ready;
            }

            if (await _own.NextAsync(cancellationToken).ConfigureAwait(false) is { } own)
            {
                return own;
            }

            if (_built is null || !await HeldLane.AwaitAsync(_built.WaitToReadAsync(cancellationToken)).ConfigureAwait(false))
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
        while (_built is not null && await WaitAsync(_built).ConfigureAwait(false))
        {
            while (_built.TryRead(out PartSlate? ready))
            {
                ready.Release();
            }
        }

        await _running.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await _own.DisposeAsync().ConfigureAwait(false);
        foreach (Lane lane in _lanes)
        {
            await lane.DisposeAsync().ConfigureAwait(false);
        }

        _ready?.Dispose();
        _stopping.Dispose();
    }

    /// <summary>Whether a lane has more to say; a failure is not told a reader that stopped, but to the log.</summary>
    private static async ValueTask<bool> WaitAsync(ChannelReader<PartSlate> built)
    {
        try
        {
            return await built.WaitToReadAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception failure) when (failure is not OutOfMemoryException)
        {
            Diagnostics.VortexTelemetry.LetGo(failure, "aggregation.release");
            return false;
        }
    }

    private async Task PublishAsync(Lane lane, ChannelWriter<PartSlate> writer)
    {
        while (await lane.NextAsync(_token).ConfigureAwait(false) is { } slate)
        {
            bool given = false;
            try
            {
                await HeldLane.AwaitAsync(writer.WriteAsync(slate, _token)).ConfigureAwait(false);
                given = true;
            }
            finally
            {
                if (!given)
                {
                    slate.Release();
                }
            }

            // Others may wait for the core: a query's packets do not keep it from the first to the last.
            await Lanes.YieldBehind();
            await HeldLane.GiveWayAsync(_token).ConfigureAwait(false);
        }
    }

    private async Task CompleteAsync(Task[] lanes, ChannelWriter<PartSlate> writer)
    {
        Exception? failure = null;
        try
        {
            await AggregationEngine.GuardedAsync(lanes, _stopping).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            failure = error;
        }

        writer.TryComplete(failure);
    }

    /// <summary>The next table, merged; null when no packet is left to take.</summary>
    private async ValueTask<AggregationPartition?> NextTableAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            Packets of;
            int packet;
            lock (_gate)
            {
                if (_ready is { } ready)
                {
                    _ready = null;
                    Met(ready);
                    return ready;
                }

                if (!_left.TryPop(out (Packets Of, int Packet) next))
                {
                    return null;
                }

                (of, packet) = next;
            }

            if (await MergeAsync(of, packet, cancellationToken).ConfigureAwait(false) is { } table)
            {
                lock (_gate)
                {
                    Met(table);
                }

                return table;
            }
        }
    }

    /// <summary>Counts the groups of a table, in the query's metrics. Under the lock.</summary>
    private void Met(AggregationPartition table)
    {
        AggregationPlan plan = _kind.Plan;
        _groups += table.GroupCount;
        plan.LastGroups = _groups;
        plan.Held(_groups);
        if (_left.Count == 0 && plan.LastRun is { } run)
        {
            plan.LastRun = run with { MergeTicks = Stopwatch.GetTimestamp() - _started };
        }
    }

    /// <summary>
    /// Merges a packet into a table; null when it is empty, or when the engine had the table laid out meanwhile: what it was
    /// cut in is then left to merge.
    /// </summary>
    private async ValueTask<AggregationPartition?> MergeAsync(Packets of, int packet, CancellationToken cancellationToken)
    {
        AggregationPartition table = _kind.ForPacket(of);
        AggregationPartition? merged = null;
        try
        {
            await table.AbsorbAsync(of, packet, cancellationToken).ConfigureAwait(false);
            of.LetGo(packet);
            if (table.HasAside)
            {
                await table.EmptyAsync(cancellationToken).ConfigureAwait(false);
            }

            if (table.TakeAside() is not { } aside)
            {
                merged = table.GroupCount > 0 ? table : null;
                return merged;
            }

            if (aside.ByValue)
            {
                merged = await CountAsync(_kind, aside, cancellationToken).ConfigureAwait(false);
                return merged;
            }

            lock (_gate)
            {
                for (int deeper = aside.Count - 1; deeper >= 0; deeper--)
                {
                    _left.Push((aside, deeper));
                }
            }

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
        if (shares.BytesOf(share) <= counted.Work!.Limit / 16 || shares.Depth + shares.Bits > MostDepth)
        {
            await counted.AbsorbAsync(shares, share, cancellationToken).ConfigureAwait(false);
            shares.LetGo(share);
            counted.EndPass();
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

    // The bits of a hash past which cutting again tells nothing apart.
    private const int MostDepth = 48;

    /// <summary>One lane: a table at a time, its rows a batch at a time.</summary>
    private sealed class Lane(PacketParts parts, PartLane builds) : IAsyncDisposable
    {
        private TableRows? _rows;

        /// <summary>The next batch; null when no packet is left.</summary>
        internal async ValueTask<PartSlate?> NextAsync(CancellationToken cancellationToken)
        {
            while (true)
            {
                if (_rows is { } rows)
                {
                    if (await rows.NextAsync(cancellationToken).ConfigureAwait(false) is { } slate)
                    {
                        return slate;
                    }

                    _rows = null;
                    await rows.DisposeAsync().ConfigureAwait(false);
                }

                if (await parts.NextTableAsync(cancellationToken).ConfigureAwait(false) is not { } table)
                {
                    return null;
                }

                _rows = new TableRows(table, builds);
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (_rows is { } rows)
            {
                _rows = null;
                await rows.DisposeAsync().ConfigureAwait(false);
            }

            builds.Dispose();
        }
    }
}
