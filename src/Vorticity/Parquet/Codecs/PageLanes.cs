using System;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Execution;
using Vorticity.Parquet.Metadata;

namespace Vorticity.Parquet.Codecs;

/// <summary>
/// The pages a scan or a writer lends its columns' codecs to, run by the loops of its crew: as many at once as its degree,
/// shared by every column, so that a wide file's columns and a narrow one's next pages alike keep them busy.
/// </summary>
/// <remarks>
/// A page is offered to the crew ahead of the rest of its work (<see cref="LaneCrew.Offer"/>, urgent): a loop takes the
/// pages waiting before the fields after them, which a loop at work on fields leaves room for between two of them
/// (<see cref="Waiting"/>).
/// </remarks>
internal sealed class PageLanes
{
    /// <summary>The most data pages a column reader keeps decompressed or decompressing ahead of the one it reads.</summary>
    internal const int Depth = 8;

    /// <summary>
    /// The decompressed bytes past which a column reader takes no further page ahead, though it takes
    /// one at least: eight of the megabyte pages other writers cut, as many as <see cref="Depth"/>.
    /// </summary>
    internal const int Bytes = 8 << 20;

    private readonly long _budget;
    private readonly LaneCrew _crew;
    private int _free;
    private long _ahead;

    /// <summary>
    /// Room for <paramref name="lanes"/> codecs at once, run by <paramref name="crew"/>'s loops, and the decompressed bytes
    /// all the scan's columns hold ahead: 2 MiB a lane, 48 MiB at least, six columns' worth of <see cref="Bytes"/>, so that a
    /// file's few columns of long text keep their pages ahead on few lanes as on many; a column's first page ahead may pass
    /// it. ClickBench's first file scanned in 34 ms on 8 lanes under 16 MiB, its four columns of text sharing two columns'
    /// worth, against 29 under 48.
    /// </summary>
    internal PageLanes(int lanes, LaneCrew crew)
    {
        _free = lanes;
        _crew = crew;
        _budget = Math.Max(48L << 20, lanes * (2L << 20));
    }

    /// <summary>
    /// Reserves <paramref name="size"/> decompressed bytes of the scan's for a page ahead: false when
    /// they would pass its budget, but for a column's <paramref name="first"/> page ahead.
    /// </summary>
    internal bool TryReserve(int size, bool first)
    {
        if (Interlocked.Add(ref _ahead, size) <= _budget || first)
        {
            return true;
        }

        Interlocked.Add(ref _ahead, -size);
        return false;
    }

    /// <summary>Gives back the bytes <see cref="TryReserve"/> reserved for a page ahead, read or dropped.</summary>
    internal void Unreserve(int size) => Interlocked.Add(ref _ahead, -size);

    /// <summary>
    /// The decompressed bytes from which a page of <paramref name="codec"/> is worth a lane: about ten
    /// microseconds of its decompression, which a hand-off to another thread costs. A smaller page is
    /// decompressed where it is read.
    /// </summary>
    internal static int Worth(CompressionCodec codec) => codec switch
    {
        CompressionCodec.Snappy or CompressionCodec.Lz4Raw => 64 << 10,
        CompressionCodec.Zstd => 16 << 10,
        _ => 4 << 10,
    };

    /// <summary>
    /// Takes room for a page's codec when the session has a lane free now, which a loop of the crew may run it on: false when
    /// the room is all taken, or no lane is free, and the column runs the codec itself. No lane is taken here: the loop that
    /// runs the page takes its own as it wakes.
    /// </summary>
    internal bool TryTake()
    {
        if (_crew.Lanes.Held >= _crew.Lanes.Lanes)
        {
            return false;
        }

        int free = Volatile.Read(ref _free);
        while (free > 0)
        {
            int seen = Interlocked.CompareExchange(ref _free, free - 1, free);
            if (seen == free)
            {
                return true;
            }

            free = seen;
        }

        return false;
    }

    /// <summary>Gives back the room <see cref="TryTake"/> took for a page.</summary>
    internal void Give() => Interlocked.Increment(ref _free);

    /// <summary>Whether a page waits for a loop, which a loop at work on fields leaves room for.</summary>
    internal bool Waiting => _crew.HasUrgent;

    /// <summary>Offers <paramref name="work"/> to the crew ahead of the rest, for one loop.</summary>
    internal void Post(LaneWork work) => _crew.Offer(work, 1, urgent: true);

    /// <summary>Takes <paramref name="work"/>, which its column claimed first, off the crew's queue, so that no loop claims it for nothing.</summary>
    internal void Withdraw(LaneWork work) => _crew.TryWithdraw(work);
}

/// <summary>
/// A page's codec, run by a loop of the crew of the <see cref="PageLanes"/> the column took room in for it, or by the column
/// itself when it comes to the page before a loop took it: whichever claims the work runs it. No thread waits for a lane:
/// the column awaits the loop running the page it takes next before a read (<see cref="JoinAsync"/>), and a read that meets
/// such a page where it cannot await does the work again itself; a page the column gives up while a loop runs it is the
/// loop's to give back once it finishes (<see cref="Abandon"/>).
/// </summary>
/// <param name="lanes">The room the column took for the work it queues, given back by whichever claims it.</param>
internal abstract class LaneWork(PageLanes lanes) : CrewWork
{
    // Who claimed the work, a loop or its column, and what became of it, in one word: a loop that finishes reads in the
    // same step whether the column awaits it or gave it up, and the column whether the loop has finished.
    private const int ByLane = 1;
    private const int ByColumn = 2;
    private const int Finished = 4;
    private const int Awaited = 8;
    private const int GivenUp = 16;

    // What the column awaits, made as it first awaits, closed by the loop as it finishes; its flow goes on on the pool, not
    // on the loop, which goes on with the pages after. Or what the loop calls as it finishes, on its own thread (OnFinished).
    private LaneSignal<bool>? _finished;
    private Action? _onFinished;
    private int _state;
    private bool _queued;

    /// <summary>What the work threw, which the column rethrows where it takes the page.</summary>
    internal ExceptionDispatchInfo? Error { get; private set; }

    /// <summary>Whether the work is done: run, by a loop or by the column.</summary>
    internal bool Done => (Volatile.Read(ref _state) & Finished) != 0;

    /// <summary>Whether a loop has begun the work and not yet finished it.</summary>
    internal bool Running => (Volatile.Read(ref _state) & (ByLane | Finished)) == ByLane;

    /// <summary>Queues the work in the room taken for it (<see cref="PageLanes.TryTake"/>), for a loop of the crew to run.</summary>
    internal void Queue()
    {
        _queued = true;
        lanes.Post(this);
    }

    internal override bool TryClaim(out bool more, out long ticket)
    {
        more = false;
        ticket = 0;
        return true;
    }

    /// <summary>A loop's run: the work, unless the column claimed it first.</summary>
    internal override bool Run(long ticket)
    {
        TryRun();
        return false;
    }

    /// <summary>Never called: the column awaits through <see cref="JoinAsync"/>, which the loop closes itself.</summary>
    internal override void Signal()
    {
    }

    /// <summary>Runs the work on a loop, unless the column has claimed it: false then.</summary>
    internal bool TryRun()
    {
        if (Interlocked.CompareExchange(ref _state, ByLane, 0) != 0)
        {
            return false;
        }

        Perform();
        int was = Interlocked.Or(ref _state, Finished);
        Free();
        if ((was & GivenUp) != 0)
        {
            Discard();
        }

        if ((was & Awaited) != 0)
        {
            if (_onFinished is { } resume)
            {
                _onFinished = null;
                resume();
            }
            else
            {
                _finished!.Set(true);
            }
        }

        return true;
    }

    /// <summary>
    /// The work done: here when no loop has begun it, true then; true once a loop has finished it; false while one runs it,
    /// which the column awaits before the read (<see cref="JoinAsync"/>) or does again itself.
    /// </summary>
    internal bool TryComplete()
    {
        if (Interlocked.CompareExchange(ref _state, ByColumn, 0) == 0)
        {
            Perform();
            Interlocked.Or(ref _state, Finished);
            Free();
            return true;
        }

        return Done;
    }

    /// <summary>
    /// Completes once the work is done: at once, with no async state, when it is, or when no loop has begun it, run here then;
    /// else as the loop running it finishes. The column's alone, one await at a time.
    /// </summary>
    internal ValueTask JoinAsync()
    {
        if (TryComplete())
        {
            return default;
        }

        // Made before the loop can read it as it finishes, which the fence of the mark below orders.
        LaneSignal<bool> finished = _finished ??= new LaneSignal<bool>();
        _onFinished = null;
        finished.Reset();
        int was = Interlocked.Or(ref _state, Awaited);
        return (was & Finished) != 0 ? default : finished.WaitAsync();
    }

    /// <summary>
    /// Calls <paramref name="resume"/> once the loop running the work finishes it, on that loop's thread, which has its result
    /// in its cache: something short, which the loop does before the pages after. False, nothing called, when the work is
    /// done already, or no loop had begun it and it ran here. The column's alone, one wait at a time.
    /// </summary>
    internal bool OnFinished(Action resume)
    {
        if (TryComplete())
        {
            return false;
        }

        // Set before the loop can read it as it finishes, and taken back when it had finished already.
        _onFinished = resume;
        if ((Interlocked.Or(ref _state, Awaited) & Finished) != 0)
        {
            _onFinished = null;
            return false;
        }

        return true;
    }

    /// <summary>
    /// The work given up, its result never taken: true when what it holds is the column's to give back now, no loop having
    /// begun it or one having finished it; false while a loop runs it, which gives it back as it finishes
    /// (<see cref="Discard"/>).
    /// </summary>
    internal bool Abandon()
    {
        if (Interlocked.CompareExchange(ref _state, ByColumn | Finished, 0) == 0)
        {
            Free();
            return true;
        }

        return (Interlocked.Or(ref _state, GivenUp) & Finished) != 0;
    }

    /// <summary>The codec's work, on whichever thread claimed it.</summary>
    protected abstract void Run();

    /// <summary>Gives back what the work holds, its result given up while a loop ran it: on that loop, as it finishes.</summary>
    protected abstract void Discard();

    /// <summary>
    /// Gives back the room a queued work took, once claimed. Claimed by its column, the work leaves the crew's queue too; a
    /// loop that claimed it meanwhile finds nothing to do.
    /// </summary>
    private void Free()
    {
        if (_queued)
        {
            lanes.Give();
            if ((Volatile.Read(ref _state) & ByColumn) != 0)
            {
                lanes.Withdraw(this);
            }
        }
    }

    /// <summary>Runs the work, keeping what it throws for the column.</summary>
    private void Perform()
    {
        try
        {
            Run();
        }
        catch (Exception exception)
        {
            Error = ExceptionDispatchInfo.Capture(exception);
        }
    }
}
