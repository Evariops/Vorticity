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
/// take no lane. For a question that says what it reads of an object, its first segments are read as part of its open, into
/// the session's cache, where the lane finds them.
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
/// <para>
/// Opened ahead alone, each object still cost the lane that came to it a round trip for its columns, which larger objects do
/// not hold in the tail their open reads: over 96 objects of 40 000 rows at 20 ms a request, a count on four lanes waited 24
/// round trips one after the other, 0.5 s (2026-12-24). The first segments go in the order the objects are taken while what
/// they and the opens hold stays within the bound; those of an object a reader comes to go at once.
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

    // The first reads of an object the question will make, null for none; the opens whose first reads wait for room, in the
    // order the objects were begun; and the objects open already found to have none left to make, one after the other.
    private readonly Func<PositionedObject, ObjectLease, CancellationToken, ValueTask<FirstReads?>>? _first;
    private readonly List<Opening> _waiting = [];
    private int _begun;
    private int _held;

    // What the opens not yet taken hold, about (OpenedBytes), and what their first reads do, each within a bound of its own.
    private long _holding;
    private long _reading;
    private int _inFlight;
    private int _mostInFlight;

    // A question's pieces' objects, in the order its lanes take them, and the next to open; null for a walk's opener. An
    // object a reader came to before it was opened is in _reached, and is not opened after.
    private List<PlannedOpen>? _planned;
    private int _next;
    private HashSet<string>? _reached;
    private bool _ended;

    // Whether an open of an object the handle did not hold ended as it began, over a store that may answer so.
    private bool _answersAtOnce;

    private ObjectOpener(
        DatasetSnapshot version, QueryMemory.Reservation reserved, ScanCounters? counters, int most, CostProfile profile,
        Func<PositionedObject, ObjectLease, CancellationToken, ValueTask<FirstReads?>>? first, CancellationToken cancellationToken)
    {
        _version = version;
        _reserved = reserved;
        _counters = counters;
        Most = most;
        _wholeBytes = ObjectCache.WholeBytesUnder(profile);
        _alwaysWaits = profile.AlwaysWaits;
        _first = first;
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
    /// <paramref name="first"/> gives the first reads the question makes of an object once open, null for none.
    /// </summary>
    internal static ObjectOpener? Start(
        VortexDataset dataset, DatasetSnapshot version, QueryMemory? memory, ScanCounters? counters, CancellationToken cancellationToken,
        Func<PositionedObject, ObjectLease, CancellationToken, ValueTask<FirstReads?>>? first = null)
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

        // The first reads hold as much again, and are left to the lanes when the memory does not grant it.
        bool reads = first is not null && dataset.Profile.AlwaysWaits && held.TryGrow(AggregationEngine.ReadAheadTarget);
        return new ObjectOpener(
            version,
            new QueryMemory.Reservation(held, reads ? 2 * AggregationEngine.ReadAheadTarget : AggregationEngine.ReadAheadTarget, owned: memory is null),
            counters,
            Math.Max(1, dataset.Session.Options.MaxConcurrentReads),
            dataset.Profile,
            reads ? first : null,
            cancellationToken);
    }

    /// <summary>
    /// Starts the open of <paramref name="held"/>, for a read of its rows or not (<paramref name="rows"/>), and with
    /// <paramref name="reads"/> the first reads the question makes of it; false when one is under way already, the store
    /// answers at once, or the opener has ended.
    /// </summary>
    internal bool Open(in PositionedObject held, bool rows, bool reads = false)
    {
        lock (_gate)
        {
            return !_ended && StartLocked(new PlannedOpen(held, rows, reads));
        }
    }

    /// <summary>
    /// Plans the opens of a question's pieces' objects, <paramref name="order"/>, in the order its lanes take them, and starts
    /// as many as there is room for; each one a lane takes makes room for the next.
    /// </summary>
    internal void Plan(List<PlannedOpen> order)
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
                LetGoLocked(opened, taken: true);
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

            LetGoLocked(opened, taken: false);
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
                opened.Room?.TrySetResult(false);
            }

            _opened.Clear();
            _waiting.Clear();
            _holding = 0;
            _reading = 0;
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
            PlannedOpen next = planned[_next++];
            if (_reached?.Contains(next.Held.Entry.Key) != true)
            {
                StartLocked(next);
            }
        }
    }

    /// <summary>Starts the open <paramref name="planned"/> under the gate; false when one is under way already, or the store answers at once.</summary>
    private bool StartLocked(in PlannedOpen planned)
    {
        ObjectEntry entry = planned.Held.Entry;
        if (_answersAtOnce || _opened.ContainsKey(entry.Key))
        {
            return false;
        }

        // An object the handle holds open is rented at once whatever its store, and one that comes whole with its open leaves
        // nothing to read.
        bool open = _version.HoldsOpen(entry);
        long whole = planned.Rows ? _wholeBytes : 0;
        Opening opening = new Opening(_begun++, OpenedBytes(entry, whole));
        _holding += opening.Bytes;
        _opened.Add(entry.Key, opening);
        bool reads = _first is not null && planned.Reads && entry.Bytes > Math.Max(whole, TailBytes) && (!open || _held < MostHeld);
        opening.Lease = RentAsync(planned, reads ? opening : null, open);
        _answersAtOnce = !_alwaysWaits && !open && opening.Lease.IsCompletedSuccessfully;
        return true;
    }

    /// <summary>
    /// The objects open already, one after the other, found to have nothing left to read before the opener looks at no other:
    /// a question asked again finds all it reads in the cache, and looking costs what planning the object's scan does.
    /// </summary>
    private const int MostHeld = 2;

    /// <summary>The bytes an open reads of the end of an object, and no more of one it is not worth reading whole.</summary>
    private const long TailBytes = 1L << 16;

    /// <summary>
    /// The rent of <paramref name="planned"/>, then its first reads when <paramref name="reads"/> is its opening: one the
    /// handle answers at once takes no task of its own, nor counts in flight.
    /// </summary>
    private Task<ObjectLease> RentAsync(in PlannedOpen planned, Opening? reads, bool open)
    {
        ValueTask<ObjectLease> renting = _version.RentAsync(planned.Held.Entry, _cancellationToken, planned.Rows);
        return reads is not null ? ReadAheadAsync(renting, planned.Held, reads, open) : renting.IsCompleted ? renting.AsTask() : InFlightAsync(renting);
    }

    /// <summary>
    /// The lease <paramref name="renting"/> gives, once the first reads the question makes of the object are in the session's
    /// cache; what fails of them the reader of the object meets, and waits for.
    /// </summary>
    private async Task<ObjectLease> ReadAheadAsync(ValueTask<ObjectLease> renting, PositionedObject held, Opening opening, bool open)
    {
        ObjectLease lease = await (renting.IsCompleted ? renting.AsTask() : InFlightAsync(renting)).ConfigureAwait(false);
        FirstReads? reads = null;
        try
        {
            reads = await _first!(held, lease, _cancellationToken).ConfigureAwait(false);
            if (open)
            {
                Volatile.Write(ref _held, reads is null ? Volatile.Read(ref _held) + 1 : 0);
            }

            if (reads is not null && await RoomAsync(opening, reads.Bytes).ConfigureAwait(false))
            {
                await reads.ReadAsync(_cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception failure)
        {
            if (!_cancellationToken.IsCancellationRequested)
            {
                VortexTelemetry.LetGo(failure, "dataset.read_ahead");
            }
        }
        finally
        {
            reads?.Dispose();
        }

        return lease;
    }

    /// <summary>
    /// Whether the first reads of <paramref name="opening"/>, of <paramref name="bytes"/>, are to be made, once what the opens
    /// hold leaves them room or a reader comes to the object; false for one given back.
    /// </summary>
    private ValueTask<bool> RoomAsync(Opening opening, long bytes)
    {
        lock (_gate)
        {
            if (_ended || opening.GivenBack)
            {
                return new ValueTask<bool>(false);
            }

            if (opening.Taken)
            {
                return new ValueTask<bool>(true);
            }

            opening.Reads = bytes;
            opening.Room = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int at = _waiting.Count;
            while (at > 0 && _waiting[at - 1].Order > opening.Order)
            {
                at--;
            }

            _waiting.Insert(at, opening);
            GrantLocked();
            return new ValueTask<bool>(opening.Room.Task);
        }
    }

    /// <summary>Grants the first reads that wait, the first object's first, while there is room: one at least while none is held.</summary>
    private void GrantLocked()
    {
        int granted = 0;
        for (; granted < _waiting.Count && (_reading == 0 || _reading + _waiting[granted].Reads <= AggregationEngine.ReadAheadTarget); granted++)
        {
            Opening next = _waiting[granted];
            _reading += next.Reads;
            next.Granted = true;
            next.Room!.TrySetResult(true);
        }

        _waiting.RemoveRange(0, granted);
    }

    /// <summary>
    /// What <paramref name="opened"/> held, let go under the gate, by a reader that <paramref name="taken"/> took it or as nobody
    /// did: its first reads that wait for room go at once for the reader, and never otherwise, and what follows has its room.
    /// </summary>
    private void LetGoLocked(Opening opened, bool taken)
    {
        _holding -= opened.Bytes;
        _reading -= opened.Granted ? opened.Reads : 0;
        opened.Taken = taken;
        opened.GivenBack = !taken;
        if (_waiting.Remove(opened))
        {
            opened.Room!.TrySetResult(taken);
        }

        GrantLocked();
        PumpLocked();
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
        (entry.Bytes <= wholeBytes ? entry.Bytes : Math.Min(entry.Bytes, TailBytes))
        + (ObjectCache.ParsedPerFooterByte * Math.Min(entry.Bytes, entry.FooterBytes > 0 ? entry.FooterBytes : 16L << 10));

    /// <summary>An open under way or done, the <paramref name="order"/>-th begun, and what it holds.</summary>
    private sealed class Opening(int order, long bytes)
    {
        internal int Order => order;

        internal Task<ObjectLease> Lease { get; set; } = null!;

        internal long Bytes => bytes;

        /// <summary>The bytes of its first reads, once known, and what they wait for until they are to be made, or not.</summary>
        internal long Reads { get; set; }

        internal TaskCompletionSource<bool>? Room { get; set; }

        /// <summary>Whether its first reads were given room while no reader had come.</summary>
        internal bool Granted { get; set; }

        /// <summary>Whether a reader took the lease over, or it was given back.</summary>
        internal bool Taken { get; set; }

        internal bool GivenBack { get; set; }
    }
}

/// <summary>An open to come (<see cref="ObjectOpener.Plan"/>).</summary>
/// <param name="Held">The object.</param>
/// <param name="Rows">Whether its rows are read, which has an open read a small object whole.</param>
/// <param name="Reads">Whether the first reads the question makes of it are made as part of its open.</param>
internal readonly record struct PlannedOpen(PositionedObject Held, bool Rows, bool Reads);
