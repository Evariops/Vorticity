using System;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace Vorticity.Execution;

/// <summary>
/// The helpers of one owner, a writer or a scan: loops that last as long as it does and run the work it offers, each on a
/// lane of the session's while it runs some, parked otherwise, holding neither a thread nor a lane.
/// </summary>
/// <remarks>
/// <para>
/// For work that comes ready more often than a start per piece would bear: the blocks of a writer's line, its chunks
/// compressed ahead, a scan's pages. A loop is started once, with the first call that needs it, and awaited as the crew
/// ends. Woken, it goes on on the pool, takes a lane free then, runs the work queued one claim after another without going
/// back to the pool, and parks again once it finds none, or at a claim's end when work that holds no lane waits for one
/// (<see cref="LaneBudget.Waiting"/>). One that finds no lane free as it wakes parks at once.
/// </para>
/// <para>
/// No more loops are woken than lanes are free, and a crew whose work waits while none is asks its lane budget for the next
/// lane given back (<see cref="LaneBudget.Want"/>). What holds a lane never waits for another: a loop takes one free now or
/// parks, and the owner, which offered the work, takes back what no loop took to run it itself
/// (<see cref="TryWithdraw"/>).
/// </para>
/// <para>
/// The loops run under the execution context the owner had when it made the crew, whichever flow wakes them: the activity
/// current then is current in every piece of work they run, but not the owner's lane, which is none of theirs.
/// </para>
/// <para>
/// The queue is one lock, taken once per claim, never per row.
/// </para>
/// </remarks>
internal sealed class LaneCrew
{
    private static readonly ContextCallback StartLoop = static state => ((Helper)state!).Start();

    private readonly Lock _gate = new Lock();

    // The loops parked, the last parked on top; a slot never used holds null, its loop made as it is first taken.
    private readonly Helper?[] _idle;
    private readonly ExecutionContext? _context;

    // What the end awaits, made then when a loop is still to stop: closed by the last loop to stop.
    private LaneSignal<bool>? _stopped;
    private CrewWork? _head;
    private CrewWork? _tail;
    private int _idleCount;
    private int _queued;
    private int _urgent;
    private int _pending;
    private int _live;
    private bool _ending;

    /// <summary>The crew after this one among those that want a lane, under the lane budget's lock.</summary>
    internal LaneCrew? NextWanting;

    /// <summary>Whether the crew is among those that want a lane, under the lane budget's lock.</summary>
    internal bool Wanting;

    /// <param name="lanes">The lanes the loops compute on, shared with everything else of the session.</param>
    /// <param name="helpers">The loops at most: the owner's degree less the owner's own lane.</param>
    /// <param name="context">
    /// The context the loops run under: the owner's with its activity current (<see cref="VortexTelemetry.Within"/>), or
    /// null for the caller's as the crew is made.
    /// </param>
    internal LaneCrew(LaneBudget lanes, int helpers, ExecutionContext? context = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(helpers);
        Lanes = lanes;
        _idle = new Helper?[helpers];
        _idleCount = helpers;
        _context = context is null && ExecutionContext.IsFlowSuppressed() ? null : HeldLane.Within(context, null);
    }

    /// <summary>The lanes the loops compute on.</summary>
    internal LaneBudget Lanes { get; }

    /// <summary>Whether work offered as urgent waits in the queue, which a loop running a long claim leaves room for.</summary>
    internal bool HasUrgent => Volatile.Read(ref _urgent) > 0;

    /// <summary>
    /// Queues <paramref name="work"/> for <paramref name="claims"/> loops at most, and wakes as many as lanes are free now; the
    /// claims left wait for lanes given back. A work still queued stays where it is, and only more loops wake for it.
    /// <paramref name="urgent"/> work goes ahead of the queue: a page a column will read next, before the fields that read
    /// it.
    /// </summary>
    internal void Offer(CrewWork work, int claims, bool urgent = false)
    {
        lock (_gate)
        {
            if (!work.Queued)
            {
                work.Queued = true;
                work.Urgent = urgent;
                if (urgent)
                {
                    work.Previous = null;
                    work.Next = _head;
                    if (_head is { } head)
                    {
                        head.Previous = work;
                    }
                    else
                    {
                        _tail = work;
                    }

                    _head = work;
                    _urgent++;
                }
                else
                {
                    work.Previous = _tail;
                    work.Next = null;
                    if (_tail is { } tail)
                    {
                        tail.Next = work;
                    }
                    else
                    {
                        _head = work;
                    }

                    _tail = work;
                }

                _queued++;
            }
        }

        Wake(claims);
    }

    /// <summary>
    /// Takes <paramref name="work"/> off the queue, for its owner to run what is left of it on its own lane: false once a loop
    /// took its last claim, or once it left the queue.
    /// </summary>
    internal bool TryWithdraw(CrewWork work)
    {
        lock (_gate)
        {
            if (!work.Queued)
            {
                return false;
            }

            Unlink(work);
            return true;
        }
    }

    /// <summary>
    /// A lane was given back while the crew wanted one: a loop wakes on it when work is queued. False when none is, its owner
    /// having taken its work back meanwhile: the lane is the next crew's.
    /// </summary>
    internal bool LaneFreed()
    {
        if (Volatile.Read(ref _queued) == 0)
        {
            return false;
        }

        Wake(1);
        return true;
    }

    /// <summary>
    /// Stops the loops, those at work as they park, and waits for every one started to stop: completed at once, with no
    /// async state, when none is left. The owner calls it once it is through with the work it offered.
    /// </summary>
    internal ValueTask EndAsync()
    {
        int idle;
        LaneSignal<bool>? stopped = null;
        lock (_gate)
        {
            if (_ending)
            {
                return default;
            }

            _ending = true;
            idle = _idleCount;
            _idleCount = 0;
            if (_live > 0)
            {
                stopped = _stopped = new LaneSignal<bool>();
            }
        }

        Lanes.Unwant(this);
        for (int i = 0; i < idle; i++)
        {
            _idle[i]?.Stop();
        }

        return stopped is null ? default : stopped.WaitAsync();
    }

    /// <summary>A loop stopped: the last of them once the crew ends lets the end go on.</summary>
    private void LoopEnded()
    {
        LaneSignal<bool>? last = null;
        lock (_gate)
        {
            if (--_live == 0 && _ending)
            {
                last = _stopped;
            }
        }

        last?.Set(true);
    }

    /// <summary>
    /// Wakes <paramref name="wanted"/> loops at most while work is queued, no more than the lanes free now that no loop woken
    /// already will take: a loop takes its lane as it wakes, so that one the pool runs late holds none. With no lane free,
    /// the crew asks for the next given back, and looks once more for one given back as it asked.
    /// </summary>
    private void Wake(int wanted)
    {
        bool lookedAgain = false;
        while (wanted > 0 && Volatile.Read(ref _queued) > 0)
        {
            Helper? helper = null;
            lock (_gate)
            {
                if (_ending || _queued == 0 || _idleCount == 0)
                {
                    return;
                }

                if (Lanes.Lanes - Lanes.Held - _pending > 0)
                {
                    helper = _idle[--_idleCount] ??= new Helper(this);
                    _pending++;
                    if (!helper.Started)
                    {
                        // Counted as it is taken, so that an end meanwhile waits for it.
                        helper.Started = true;
                        _live++;
                    }
                }
            }

            if (helper is not null)
            {
                Lanes.NoteWoken();
                helper.Call();
                wanted--;
                continue;
            }

            Lanes.Want(this);
            if (lookedAgain || Lanes.Held >= Lanes.Lanes)
            {
                return;
            }

            lookedAgain = true;
        }
    }

    /// <summary>
    /// A loop's turn, on a lane it takes as it wakes: the queued work's claims, one after another, until none is left. No
    /// lane free by then, it parks at once. Whether the loop goes on, false once the crew ends.
    /// </summary>
    private bool Run(Helper helper)
    {
        bool goesOn = true;
        if (!Lanes.TryEnter(out long entered))
        {
            lock (_gate)
            {
                _pending--;
                goesOn = Park(helper);
            }

            // The lane it woke for went to another meanwhile: the crew asks for the next one given back.
            if (goesOn && Volatile.Read(ref _queued) > 0)
            {
                Wake(1);
            }

            return goesOn;
        }

        lock (_gate)
        {
            _pending--;
        }

        CrewWork? signal = null;
        try
        {
            while (true)
            {
                CrewWork? work = null;
                long ticket = 0;
                lock (_gate)
                {
                    while (_head is { } head)
                    {
                        if (head.TryClaim(out bool more, out ticket))
                        {
                            if (!more)
                            {
                                Unlink(head);
                            }

                            work = head;
                            break;
                        }

                        Unlink(head);
                    }

                    if (work is null)
                    {
                        goesOn = Park(helper);
                    }
                }

                if (work is null)
                {
                    break;
                }

                bool awaited = work.Run(ticket);
                Lanes.NoteEntryRun();
                if (awaited)
                {
                    // The work's owner awaits it and holds its own lane: this one goes back first, then the owner is told,
                    // whose flow the pool queues on this thread, which the loop leaves to it as it parks.
                    lock (_gate)
                    {
                        goesOn = Park(helper);
                    }

                    signal = work;
                    break;
                }

                if (Lanes.Waiting > 0)
                {
                    // Work that holds no lane waits for one: this one goes to it at the claim's end, and the claims left take
                    // the next lane given back.
                    Lanes.NoteYield();
                    lock (_gate)
                    {
                        goesOn = Park(helper);
                    }

                    break;
                }
            }
        }
        finally
        {
            Lanes.Exit(entered);
        }

        if (goesOn && Volatile.Read(ref _queued) > 0)
        {
            Wake(1);
        }

        signal?.Signal();
        return goesOn;
    }

    /// <summary>Puts <paramref name="helper"/> back among the idle, under the lock: false once the crew ends, which stops its loop.</summary>
    private bool Park(Helper helper)
    {
        if (_ending)
        {
            return false;
        }

        _idle[_idleCount++] = helper;
        return true;
    }

    private void Unlink(CrewWork work)
    {
        if (work.Previous is { } previous)
        {
            previous.Next = work.Next;
        }
        else
        {
            _head = work.Next;
        }

        if (work.Next is { } next)
        {
            next.Previous = work.Previous;
        }
        else
        {
            _tail = work.Previous;
        }

        work.Previous = null;
        work.Next = null;
        work.Queued = false;
        _queued--;
        if (work.Urgent)
        {
            work.Urgent = false;
            _urgent--;
        }
    }

    /// <summary>One loop of the crew, and what wakes it.</summary>
    private sealed class Helper(LaneCrew crew)
    {
        // What the loop awaits while parked: true to run a turn, false to stop. Its flow goes on on the pool.
        private readonly LaneSignal<bool> _called = new LaneSignal<bool>();

        /// <summary>Whether the loop was started, or is about to be by the call that took it: under the crew's lock.</summary>
        internal bool Started;

        /// <summary>The loop, started with its first call, whose end the crew counts rather than awaits.</summary>
        internal Task? Loop { get; private set; }

        /// <summary>Wakes the loop for a turn, starting it under the owner's context the first time.</summary>
        internal void Call()
        {
            if (Loop is null)
            {
                if (crew._context is { } context)
                {
                    ExecutionContext.Run(context, StartLoop, this);
                }
                else if (ExecutionContext.IsFlowSuppressed())
                {
                    Start();
                }
                else
                {
                    using (ExecutionContext.SuppressFlow())
                    {
                        Start();
                    }
                }
            }

            _called.Set(true);
        }

        /// <summary>Stops the loop, parked, if it started; parked, it was started by a call that completed.</summary>
        internal void Stop()
        {
            if (Started)
            {
                _called.Set(false);
            }
        }

        /// <summary>Starts the loop, which parks at once: under the context current now, which it keeps.</summary>
        internal void Start() => Loop = LoopAsync();

        private async Task LoopAsync()
        {
            try
            {
                while (await _called.ResultAsync().ConfigureAwait(false))
                {
                    // Opened again before the turn can park the loop, where the next call closes it.
                    _called.Reset();
                    if (!crew.Run(this))
                    {
                        break;
                    }
                }
            }
            catch (Exception error)
            {
                // A claim threw, against its contract, on a loop nobody awaits: the process ends on it, as it did on a thread
                // of the pool, rather than the crew going on a loop short and the owner of the claim waiting for a signal no
                // loop will close.
                Environment.FailFast("A claim of a crew's work threw, which its contract forbids.", error);
            }

            crew.LoopEnded();
        }
    }
}

/// <summary>
/// Work offered to a <see cref="LaneCrew"/>: synchronous, run by the loops that claim it, each on the lane it holds, or by
/// its owner on its own.
/// </summary>
/// <remarks>
/// Linked into the crew's queue by its own fields, so that offering it allocates nothing: a work is queued once at a time,
/// and offered again once it left the queue.
/// </remarks>
internal abstract class CrewWork
{
    /// <summary>The work before this one in the crew's queue, under the crew's lock.</summary>
    internal CrewWork? Previous;

    /// <summary>The work after this one in the crew's queue, under the crew's lock.</summary>
    internal CrewWork? Next;

    /// <summary>Whether the work is in the queue, under the crew's lock.</summary>
    internal bool Queued;

    /// <summary>Whether the work was queued ahead of the others, under the crew's lock.</summary>
    internal bool Urgent;

    /// <summary>
    /// Under the crew's lock: a claim of the work for the loop that will <see cref="Run"/> it, and whether the work stays
    /// queued for another; false when it wants no more loops, which takes it off the queue.
    /// </summary>
    internal abstract bool TryClaim(out bool more, out long ticket);

    /// <summary>Runs the claim <paramref name="ticket"/> names, on the lane of the loop that took it. Never throws.</summary>
    /// <returns>
    /// Whether the claim ended the work while its owner awaits it: the loop gives its lane back, then <see cref="Signal"/>s
    /// the owner, whose flow goes on on the pool under the owner's own lane.
    /// </returns>
    internal abstract bool Run(long ticket);

    /// <summary>Completes what the owner awaits, once the loop that ended the work gave its lane back.</summary>
    internal abstract void Signal();
}

/// <summary>
/// A piece of synchronous work its owner offers now and needs later, run once: by a loop of its crew, or by the owner on its
/// own lane when no loop took it yet (<see cref="RunOrWaitAsync"/>).
/// </summary>
/// <remarks>
/// Kept by its owner and offered again once done, so that a unit in steady state allocates nothing. Its failure is thrown
/// to whoever awaits it.
/// </remarks>
internal abstract class AheadUnit : CrewWork
{
    private const int Running = 0;
    private const int Awaited = 1;
    private const int Done = 2;

    // What the owner awaits, closed by the loop that ran the unit once it gave its lane back: the owner goes on on the pool.
    private readonly LaneSignal<bool> _done = new LaneSignal<bool>();
    private Exception? _error;
    private int _state = Done;

    /// <summary>The unit's work.</summary>
    protected abstract void Execute();

    /// <summary>
    /// Called once the unit's result is set, whoever ran it: from here on the unit may be offered again, so what lets its
    /// owner go on to offer it again goes here rather than in <see cref="Execute"/>.
    /// </summary>
    /// <remarks>
    /// It must not throw: the result is set already, so nobody awaits what it would throw, and a loop that runs it holds a
    /// lane of the session's. What may fail goes in <see cref="Execute"/>, whose failure the unit keeps for its owner.
    /// </remarks>
    protected virtual void Ended()
    {
    }

    /// <summary>Offers the unit to <paramref name="crew"/>, for one loop.</summary>
    internal void Offer(LaneCrew crew)
    {
        _error = null;
        _done.Reset();
        Volatile.Write(ref _state, Running);
        crew.Offer(this, 1);
    }

    /// <summary>
    /// The unit done: run here, on the caller's lane, when no loop took it yet, completed then with no async state; else
    /// awaited, its loop at work on it. Rethrows its failure.
    /// </summary>
    internal ValueTask RunOrWaitAsync(LaneCrew crew)
    {
        if (crew.TryWithdraw(this))
        {
            Complete();
            Exception? error = _error;
            Volatile.Write(ref _state, Done);
            Close();
            Ended();
            return error is null ? default : ValueTask.FromException(error);
        }

        // Awaited while its loop runs it: the loop gives its lane back before it completes the wait. Done already, the wait
        // completes at once.
        Interlocked.CompareExchange(ref _state, Awaited, Running);
        return HeldLane.AwaitAsync(_done.WaitAsync());
    }

    internal override bool TryClaim(out bool more, out long ticket)
    {
        more = false;
        ticket = 0;
        return true;
    }

    internal override bool Run(long ticket)
    {
        Complete();
        if (Interlocked.Exchange(ref _state, Done) == Awaited)
        {
            return true;
        }

        Close();
        Ended();
        return false;
    }

    internal override void Signal()
    {
        Close();
        Ended();
    }

    /// <summary>Runs the unit's work, its failure kept for whoever awaits it.</summary>
    private void Complete()
    {
        try
        {
            Execute();
        }
        catch (Exception error)
        {
            _error = error;
        }
    }

    /// <summary>Closes what the owner awaits: its failure, or done.</summary>
    private void Close()
    {
        if (_error is { } error)
        {
            _done.Fail(error);
        }
        else
        {
            _done.Set(true);
        }
    }
}

/// <summary>A piece of work cut into items that run in any order, on any lane.</summary>
internal interface IPieceWork
{
    /// <summary>Runs item <paramref name="item"/> of the piece <paramref name="piece"/> runs, once, on the lane that claimed it.</summary>
    void Run(CrewPiece piece, int item);
}

/// <summary>
/// Runs the items of one piece of work on its caller and on the loops of its crew beside it, and completes once every item
/// has run: what a writer spreads over its degree, block after block.
/// </summary>
/// <remarks>
/// <para>
/// Rented by an owner, used by it alone, and given back for the next one. The piece is offered to the crew for as many
/// loops as the owner's degree allows beside its caller, and the caller claims items as well; once it has run every item
/// left, it takes the piece off the queue and awaits every loop that joined to leave, the last of which completes the
/// piece. A loop that claimed the piece late finds it closed and touches nothing; one that claimed a piece since reused
/// finds a ticket of another and leaves. No thread waits: the caller's is free while the loops finish, and it awaits only
/// items a loop has claimed and is running, since it claims every item left itself.
/// </para>
/// <para>
/// A loop runs a claim of the piece on a lane it holds: an owner never computes on more threads than its degree, and a piece
/// whose lanes are all taken runs on its caller alone. One piece runs at a time.
/// </para>
/// </remarks>
internal sealed class CrewPiece : CrewWork
{
    /// <summary>The pieces kept for later owners: what a few owners at once hold, one each.</summary>
    private const int Kept = 8;

    private static readonly CrewPiece?[] Pool = new CrewPiece?[Kept];
    private static readonly Lock Gate = new Lock();
    private static int _pooled;

    // What the caller awaits once it has run every item left: closed by the last loop to leave, the piece closed.
    private readonly LaneSignal<bool> _left = new LaneSignal<bool>();
    private int[] _items = [];
    private IPieceWork? _work;
    private int _count;
    private int _next;
    private int _active;
    private int _awaiting;
    private int _claims;
    private long _generation;
    private bool _running;
    private volatile bool _open;
    private Exception? _error;

    private CrewPiece()
    {
    }

    /// <summary>The lanes a piece may run on, the calling one included.</summary>
    internal int Lanes { get; private set; }

    /// <summary>The crew whose loops join a piece; null for a piece that runs on its caller alone.</summary>
    internal LaneCrew? Crew { get; private set; }

    /// <summary>What the piece running reads, as its caller passed it: an object and a number.</summary>
    internal object? State { get; private set; }

    /// <inheritdoc cref="State"/>
    internal int Value { get; private set; }

    /// <summary>
    /// Room for <paramref name="count"/> numbers describing the next piece's items, kept from one piece to the next and
    /// read back through <see cref="Item"/>.
    /// </summary>
    internal Span<int> Items(int count)
    {
        if (_items.Length < count)
        {
            _items = new int[count];
        }

        return _items.AsSpan(0, count);
    }

    /// <summary>Number <paramref name="index"/> of those <see cref="Items"/> holds.</summary>
    internal int Item(int index) => _items[index];

    /// <summary>A piece an earlier owner gave back, or a new one, for pieces of <paramref name="lanes"/> lanes on <paramref name="crew"/>.</summary>
    /// <param name="crew">The crew whose loops join a piece; null runs every piece on its caller.</param>
    /// <param name="lanes">The lanes a piece may run on, the calling one included.</param>
    internal static CrewPiece Rent(LaneCrew? crew, int lanes)
    {
        CrewPiece? piece = null;
        lock (Gate)
        {
            if (_pooled > 0)
            {
                piece = Pool[--_pooled];
                Pool[_pooled] = null;
            }
        }

        piece ??= new CrewPiece();
        piece.Crew = crew;
        piece.Lanes = lanes;
        return piece;
    }

    /// <summary>Keeps <paramref name="piece"/> for a later owner, or lets it go past the bound.</summary>
    internal static void Return(CrewPiece piece)
    {
        piece.Crew = null;
        lock (Gate)
        {
            if (_pooled < Kept)
            {
                Pool[_pooled++] = piece;
            }
        }
    }

    /// <summary>
    /// Runs items <c>[0, count)</c> of <paramref name="work"/>, which read <paramref name="state"/> and
    /// <paramref name="value"/> back from the piece, and rethrows the first an item threw. Completes at once when no loop
    /// is still at work once the caller has run every item left; else once the last loop leaves, on the pool.
    /// </summary>
    /// <exception cref="InvalidOperationException">A piece is running already: an item started another.</exception>
    internal ValueTask RunAsync(IPieceWork work, int count, object? state = null, int value = 0)
    {
        if (_running)
        {
            throw new InvalidOperationException("A piece of work started another on the lanes it runs on.");
        }

        _running = true;
        State = state;
        Value = value;
        _work = work;
        _count = count;
        _next = 0;
        _error = null;
        _left.Reset();
        _generation++;
        _open = true;

        // Loops join on lanes they hold, as many as are free now and as the piece has items beside the caller's.
        int loops = Math.Min(Lanes - 1, count - 1);
        LaneCrew? crew = Crew;
        if (crew is not null && loops > 0)
        {
            Volatile.Write(ref _claims, loops);
            crew.Offer(this, loops);
        }

        // Every item claimed, the caller's done: the piece closes and leaves the queue. The loops that claimed it are counted
        // among the active as they claim, each of which leaves once its items are done; one that claimed it as it closed
        // finds it closed and touches nothing. The exchange is a full fence on both sides: the close cannot pass it, nor the
        // count's read after it, so a loop either is counted here or reads the piece closed, and the last to leave either
        // completes the piece or left it for the caller to. Two fences around a write cost 2.7 ns, the exchange 1.5.
        Work();
        _open = false;
        if (crew is not null && loops > 0)
        {
            crew.TryWithdraw(this);
        }

        Interlocked.Exchange(ref _awaiting, 1);
        if (Volatile.Read(ref _active) == 0 && Interlocked.CompareExchange(ref _awaiting, 0, 1) == 1)
        {
            if (Finish() is { } error)
            {
                ExceptionDispatchInfo.Throw(error);
            }

            return default;
        }

        return HeldLane.AwaitAsync(_left.WaitAsync());
    }

    internal override bool TryClaim(out bool more, out long ticket)
    {
        ticket = _generation;
        if (_claims <= 0)
        {
            more = false;
            return false;
        }

        _claims--;
        more = _claims > 0;
        Interlocked.Increment(ref _active);
        return true;
    }

    internal override bool Run(long ticket)
    {
        if (_open && ticket == Volatile.Read(ref _generation))
        {
            Work();
        }

        // The last to leave a piece its caller awaits completes it, once its lane is given back.
        return Interlocked.Decrement(ref _active) == 0 && Interlocked.CompareExchange(ref _awaiting, 0, 1) == 1;
    }

    internal override void Signal()
    {
        if (Finish() is { } error)
        {
            _left.Fail(error);
        }
        else
        {
            _left.Set(true);
        }
    }

    /// <summary>The piece ended, no loop at work on it: what it read let go, and the first failure of an item, if any.</summary>
    private Exception? Finish()
    {
        _work = null;
        State = null;
        _running = false;
        return _error;
    }

    private void Work()
    {
        IPieceWork work = _work!;
        int item;
        while ((item = Interlocked.Increment(ref _next) - 1) < _count)
        {
            try
            {
                work.Run(this, item);
            }
            catch (Exception error)
            {
                // The piece fails with its first error: the items no loop claimed yet are left, rather than run for a result
                // nobody takes, and every loop's next claim finds none.
                Interlocked.CompareExchange(ref _error, error, null);
                Volatile.Write(ref _next, _count);
            }
        }
    }
}
