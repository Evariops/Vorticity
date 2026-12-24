using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Aggregating;
using Vorticity.IO;
using Vorticity.Scanning;

namespace Vorticity.Dataset;

/// <summary>
/// Opens a question's objects ahead of the readers that come to them: the one way a dataset's objects are opened before
/// their turn. As many opens are held at once as the session reads at once, while what they hold stays within what a pass
/// reads ahead (<see cref="AggregationEngine.ReadAheadTarget"/>), reserved in the question's memory. A reader takes over the
/// lease of an object opened for it (<see cref="TakeAsync"/>), and an open that failed is the failure of the reader that takes it
/// alone; one nobody takes is given back with the opener (<see cref="DisposeAsync"/>). The opens are waits on the store: they
/// take no lane.
/// </summary>
/// <remarks>
/// <para>
/// Two drivers feed it. A walk opens the objects it hands over a window ahead of its consumer, one for the second object
/// then twice as many each time the consumer comes back (<c>DatasetScanBuilder.OpenedAheadAsync</c>): a question that stops
/// at its first objects opens few more. A question's pieces, which its lanes take from one queue, are planned at once in the
/// order the lanes take them (<see cref="Plan"/>), and each one a lane takes makes room for the next
/// (<see cref="DatasetScanSource.OpenAhead"/>).
/// </para>
/// <para>
/// Five mechanisms did this before, each with its bound: a walk of one lane, a count's lanes at a degree above one, which
/// held a lane for each object they waited for, the states that read rows, and none for an aggregation's pieces or a scan
/// of rows at a degree above one, whose objects were opened one after the other. Over 20 new objects behind a store at
/// 200 ms, an aggregation on two lanes waited ten round trips, one an object and lane.
/// </para>
/// <para>
/// An open that waits for nothing is no wait to have others beside: it is the work of the thread that asks for it, reading a
/// file the system holds in memory and parsing its footer, a tenth of a millisecond. Over a store that may answer so
/// (<see cref="CostProfile.AlwaysWaits"/>), the first such open is the last one ahead, and the lanes open the objects
/// left as they come to them. One flow opened them all: a delete of one identifier among 160 objects took 17 ms on four
/// lanes in place of 8 (2026-12-24).
/// </para>
/// </remarks>
internal sealed class ObjectOpener : IAsyncDisposable
{
    private readonly DatasetSnapshot _version;
    private readonly QueryMemory.Reservation _reserved;
    private readonly ScanCounters? _counters;
    private readonly CancellationToken _cancellationToken;
    private readonly long _wholeBytes;
    private readonly bool _alwaysWaits;
    private readonly Lock _gate = new Lock();
    private readonly Dictionary<string, Opening> _opened = new Dictionary<string, Opening>(StringComparer.Ordinal);

    // What the opens not yet taken hold, about (OpenedBytes).
    private long _holding;
    private int _inFlight;
    private int _mostInFlight;

    // A question's pieces' objects, in the order its lanes take them, and the next to open; null for a walk's opener. An
    // object a reader came to before it was opened is in _reached, and is not opened after.
    private List<(ObjectEntry Entry, bool Rows)>? _planned;
    private int _next;
    private HashSet<string>? _reached;
    private bool _ended;

    // Whether an open of an object the handle did not hold ended as it began, over a store that may answer so.
    private bool _answersAtOnce;

    private ObjectOpener(
        DatasetSnapshot version, QueryMemory.Reservation reserved, ScanCounters? counters, int most, CostProfile profile, CancellationToken cancellationToken)
    {
        _version = version;
        _reserved = reserved;
        _counters = counters;
        Most = most;
        _wholeBytes = ObjectCache.WholeBytesUnder(profile);
        _alwaysWaits = profile.AlwaysWaits;
        _cancellationToken = cancellationToken;
    }

    /// <summary>The opens held at once at most: the session's reads in flight.</summary>
    internal int Most { get; }

    /// <summary>Whether the opens held leave room for another, by what they hold: the count is the driver's to bound.</summary>
    internal bool HasRoom
    {
        get
        {
            lock (_gate)
            {
                return _holding < AggregationEngine.ReadAheadTarget;
            }
        }
    }

    /// <summary>
    /// An opener of <paramref name="version"/>'s objects under <paramref name="memory"/>, the question's, or a memory of its own
    /// for a scan of no question, noting its opens in flight in <paramref name="counters"/>; null over a store whose profile
    /// prices a request at no latency, or when the memory grants nothing: the objects are then opened at their turn.
    /// </summary>
    internal static ObjectOpener? Start(VortexDataset dataset, DatasetSnapshot version, QueryMemory? memory, ScanCounters? counters, CancellationToken cancellationToken)
    {
        if (dataset.Profile.Store.Latency <= TimeSpan.Zero)
        {
            return null;
        }

        QueryMemory held = memory ?? QueryMemory.Start(dataset.Session);
        if (!held.TryGrow(AggregationEngine.ReadAheadTarget))
        {
            if (memory is null)
            {
                held.Dispose();
            }

            return null;
        }

        return new ObjectOpener(
            version,
            new QueryMemory.Reservation(held, AggregationEngine.ReadAheadTarget, owned: memory is null),
            counters,
            Math.Max(1, dataset.Session.Options.MaxConcurrentReads),
            dataset.Profile,
            cancellationToken);
    }

    /// <summary>
    /// Starts the open of <paramref name="entry"/>, for a read of its rows or not (<paramref name="rows"/>); false when one is
    /// under way already, the store answers at once, or the opener has ended.
    /// </summary>
    internal bool Open(ObjectEntry entry, bool rows)
    {
        lock (_gate)
        {
            return !_ended && StartLocked(entry, rows);
        }
    }

    /// <summary>
    /// Plans the opens of a question's pieces' objects, <paramref name="order"/>, in the order its lanes take them, and starts
    /// as many as there is room for; each one a lane takes makes room for the next.
    /// </summary>
    internal void Plan(List<(ObjectEntry Entry, bool Rows)> order)
    {
        lock (_gate)
        {
            _planned = order;
            PumpLocked();
        }
    }

    /// <summary>The open of <paramref name="entry"/> this opener started, which the caller now owns; null for none.</summary>
    internal Task<ObjectLease>? TakeAsync(ObjectEntry entry)
    {
        lock (_gate)
        {
            if (_opened.Remove(entry.Key, out Opening? opened))
            {
                _holding -= opened.Bytes;
                PumpLocked();
#pragma warning disable VSTHRD003 // The opener hands over an open it started for the reader that now takes it.
                return opened.Lease;
#pragma warning restore VSTHRD003
            }

            // A reader that came first: its object is opened by its own rent, and not again ahead.
            if (_planned is not null)
            {
                (_reached ??= new HashSet<string>(StringComparer.Ordinal)).Add(entry.Key);
            }

            return null;
        }
    }

    /// <summary>Gives back the open of <paramref name="entry"/> no reader took, once it has its lease; nothing when none is held.</summary>
    internal ValueTask GiveBackAsync(ObjectEntry entry)
    {
        Task<ObjectLease> left;
        lock (_gate)
        {
            if (!_opened.Remove(entry.Key, out Opening? opened))
            {
                return ValueTask.CompletedTask;
            }

            _holding -= opened.Bytes;
            PumpLocked();
            left = opened.Lease;
        }

        return GiveBackAsync(left);
    }

    /// <summary>Gives back the lease <paramref name="opening"/> rents, once rented; an open that failed, nobody reached, holds nothing.</summary>
    internal static async ValueTask GiveBackAsync(Task<ObjectLease> opening)
    {
        // An open called off with the question that started it is no failure. One that failed opened an object nobody
        // reached: its failure, if it is one, is met by whoever reaches it, and counted here.
        await ((Task)opening).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (!opening.IsCompletedSuccessfully)
        {
            VortexTelemetry.Ended(opening, "dataset.give_back");
            return;
        }

#pragma warning disable VSTHRD003 // An open an opener started before its reader came, which hands it over: ended, awaited for its lease.
        ObjectLease lease = await opening.ConfigureAwait(false);
#pragma warning restore VSTHRD003
        await lease.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>Ends the opener: what no reader took is given back, its reservation goes, and its most opens in flight are noted.</summary>
    public async ValueTask DisposeAsync()
    {
        List<Task<ObjectLease>> left;
        lock (_gate)
        {
            if (_ended)
            {
                return;
            }

            _ended = true;
            left = new List<Task<ObjectLease>>(_opened.Count);
            foreach (Opening opened in _opened.Values)
            {
                left.Add(opened.Lease);
            }

            _opened.Clear();
            _holding = 0;
        }

        foreach (Task<ObjectLease> lease in left)
        {
            await GiveBackAsync(lease).ConfigureAwait(false);
        }

        _counters?.NoteOpensInFlight(Volatile.Read(ref _mostInFlight));
        _reserved.Dispose();
    }

    /// <summary>Starts the next planned opens while there is room: one at least while none is held.</summary>
    private void PumpLocked()
    {
        if (_planned is not { } planned || _ended)
        {
            return;
        }

        while (_next < planned.Count && !_answersAtOnce && (_opened.Count == 0 || (_opened.Count < Most && _holding < AggregationEngine.ReadAheadTarget)))
        {
            (ObjectEntry entry, bool rows) = planned[_next++];
            if (_reached?.Contains(entry.Key) != true)
            {
                StartLocked(entry, rows);
            }
        }
    }

    /// <summary>Starts the open of <paramref name="entry"/> under the gate; false when one is under way already, or the store answers at once.</summary>
    private bool StartLocked(ObjectEntry entry, bool rows)
    {
        if (_answersAtOnce || _opened.ContainsKey(entry.Key))
        {
            return false;
        }

        // An object the handle holds open is rented at once whatever its store.
        bool asks = !_alwaysWaits && !_version.HoldsOpen(entry);
        long bytes = OpenedBytes(entry, rows ? _wholeBytes : 0);
        Task<ObjectLease> renting = RentAsync(entry, rows);
        _opened.Add(entry.Key, new Opening(renting, bytes));
        _holding += bytes;
        _answersAtOnce = asks && renting.IsCompletedSuccessfully;
        return true;
    }

    /// <summary>The rent of <paramref name="entry"/>: one the handle answers at once takes no task of its own, nor counts in flight.</summary>
    private Task<ObjectLease> RentAsync(ObjectEntry entry, bool rows)
    {
        ValueTask<ObjectLease> renting = _version.RentAsync(entry, _cancellationToken, rows);
        return renting.IsCompleted ? renting.AsTask() : InFlightAsync(renting);
    }

    /// <summary>A rent on its way to the store, counted in flight until it ends.</summary>
    private async Task<ObjectLease> InFlightAsync(ValueTask<ObjectLease> renting)
    {
        int now = Interlocked.Increment(ref _inFlight);
        for (int most = Volatile.Read(ref _mostInFlight); now > most; most = Volatile.Read(ref _mostInFlight))
        {
            if (Interlocked.CompareExchange(ref _mostInFlight, now, most) == most)
            {
                break;
            }
        }

        try
        {
            return await renting.ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref _inFlight);
        }
    }

    /// <summary>
    /// What an object opened ahead holds, about: the tail its open reads, the object itself when small or when its open
    /// reads it whole (<paramref name="wholeBytes"/>), and its footer parsed (<see cref="ObjectCache.ParsedPerFooterByte"/>).
    /// </summary>
    private static long OpenedBytes(ObjectEntry entry, long wholeBytes) =>
        (entry.Bytes <= wholeBytes ? entry.Bytes : Math.Min(entry.Bytes, 1L << 16))
        + (ObjectCache.ParsedPerFooterByte * Math.Min(entry.Bytes, entry.FooterBytes > 0 ? entry.FooterBytes : 16L << 10));

    /// <summary>An open under way or done, and what it holds.</summary>
    private sealed record Opening(Task<ObjectLease> Lease, long Bytes);
}
