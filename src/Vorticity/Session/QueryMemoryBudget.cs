using System;
using System.Runtime;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Buffers;
using Vorticity.Execution;

namespace Vorticity;

/// <summary>
/// The memory the work of the sessions that share it may hold at once: the segments their scans read and
/// the batches built from them, the tables of their queries' groups, lane by lane, and the parts their
/// merges build; given as a session's <see cref="VortexSessionOptions.JobMemoryBudget"/>, what its
/// writers and its datasets' background work hold. A host makes one and gives it to each session it
/// shares through <see cref="VortexSessionOptions.MemoryBudget"/>; a session given none shares the
/// process's, whose ceiling is what the process's limit leaves past the rest of its memory.
/// </summary>
/// <remarks>
/// <para>
/// A query reserves in its budget, and the budget in the process's: the sum of the ceilings the host
/// sets may pass its limits, the process's ceiling stays the last guard. A query that needs more than
/// its budget has left writes what it can to the scratch and waits for what the others give back, the
/// first to begin first; once none of them goes on, it goes on by what the budget keeps aside of its
/// ceiling for that, an eighth of a megabyte for each core and half of one more, a quarter of the
/// ceiling at most, and nothing of its first megabyte. Only what no work can cut goes past the ceiling,
/// one text larger than it, within the process's limit. What can do neither fails with a <see cref="VortexMemoryException"/>, everything
/// it held given back.
/// </para>
/// <para>
/// The budget belongs to the host: a session disposed leaves it to the sessions that share it. What a
/// query delivers once its groups are merged, its result, is the caller's, and no longer counted.
/// </para>
/// </remarks>
public sealed class QueryMemoryBudget
{
    /// <summary>
    /// The share of the ceiling, one in this many, within which the reservations have the memory kept let go of that much
    /// above its floors before they need it, and the least a reservation short of room has it let go of. A quarter, an
    /// eighth and a sixteenth compacted the backlog bench in 53 to 56 s under 2 GiB, at a peak resident of 1 174, 1 191 and
    /// 1 368 MiB (2026-11-16).
    /// </summary>
    private const int KeptMarginShare = 8;

    /// <summary>
    /// The share of a container's limit, one in this many, the process keeps as a margin: what the container uses past
    /// its last reading, a timer's period at most. What no reservation and no holder of kept memory counted grew by 155 MiB
    /// in a second at most, while a backlog compacted under 2 GiB, whose eighth is 256 MiB, and by 150 MiB under 4 GiB
    /// (measured 2026-11-16).
    /// </summary>
    private const int ContainerMarginShare = 8;

    /// <summary>
    /// How often the process's budget reads its container's memory again, in milliseconds: within a second, what nothing
    /// counts grows by less than the margin (<see cref="ContainerMarginShare"/>, measured 2026-11-16).
    /// </summary>
    internal const int ContainerReadMilliseconds = 1_000;

    // What the process used against its limit at the last reading: a container's, or the limit the host set or the
    // machine's memory, with what leaves the process no more room than the machine has (VortexMemory.Weigh); null when
    // nothing tells it but the collector.
    private static ContainerMemory? s_reading = VortexMemory.Read();

    /// <summary>
    /// The share of the process's limit, one in this many, the jobs' own budget holds by default (<see cref="Jobs"/>). A
    /// backlog of 9 million metric records compacted in 6 jobs and 60 s under 2 GiB at a half, 10 jobs and 68 s at a third;
    /// under 4 GiB, 3 jobs and 50 s, 5 jobs and 60 s. The whole limit made one job of 41 s under 4 GiB but 7 jobs and 93 s
    /// under 2 GiB, the rest of the process held in what the collector leaves: a host whose process runs jobs alone gives
    /// them more through <see cref="VortexSessionOptions.JobMemoryBudget"/> from 4 GiB up (measured 2026-11-16).
    /// </summary>
    internal const int JobsShare = 2;

    // The budget this one reserves in too: the process's, or a parent's of a fixed ceiling; null for the process's own.
    private readonly QueryMemoryBudget? _process;

    // The host's ceiling, less what is kept aside of it (AsideOf); the process's limit, less a margin, for the process's
    // own. What its queries hold, the most they held at once, and the queries that hold memory under it now.
    private readonly long _ceiling;
    private readonly long _aside;
    private long _reserved;
    private long _peak;
    private int _active;

    // A budget whose ceiling is a share of the process's limit, one in this many of it, read again as the limit moves; 0 for
    // a ceiling of its own. What it reserves asks the process too, as any budget's does.
    private readonly int _share;

    // Whether a reservation was refused since the budget was made: what tells a job that ran out of its budget.
    private int _refused;

    // A child funded by a reservation its parent granted (MemoryGrant): the grant's bytes, which the parent counts for it
    // already, and what is left of them, which the child's first reservations take before they ask the parent; -1 once
    // closed (CloseGrant); 0 for any other budget.
    private readonly long _granted;
    private long _grantLeft;

    // The reservations that wait for room (ReserveAsync, TurnAsync), in the order what asked them began (Waiter.Began), and
    // how many: served in it as the work under the budget gives memory back.
    private readonly Lock _waitGate = new Lock();
    private Waiter? _firstWaiter;
    private Waiter? _lastWaiter;
    private int _waiting;

    // The process's own: the bytes the queries' tables hold, as last measured; the rest of the
    // process, read after the last full collection; what the queries let go since, still in the heap;
    // whether a collection is being asked for, and the full collection after which the last one asked
    // for left the collector holding what it held.
    private long _measured;
    private Rest _rest = new Rest(-1, -1, -1, -1, 0, 0, 0, 0);
    private long _pending;

    // The fewest bytes measured since the rest was last read from a collection: never more than what was measured when the
    // collector ran, which happened since. The heap a collection read, less what is measured when the budget reads it, left
    // the rest out by what the queries took between the two: 145 MiB in the heap, 227 measured by then, a rest read as none,
    // and eight queries under a heap held to 512 MiB were granted what the next collection found taken (2026-11-16).
    // What a reading falls back on when it cannot tell what was measured when the collector ran: several collections since
    // the rest was last read, or a background one, whose numbers are its end's (_measuredAtCollection).
    private long _measuredLow;

    // What the work measured when the collector last ran: the measure as the first move after that collection found it,
    // nothing having moved in between, and the count of collections of any generation it saw then (NoteCollection); -1
    // before any is noted. The fewest bytes measured since the reading before, taken off the heap instead, counted as
    // the rest's the blocks a job took back since its low: a low of 210 MiB between two slices of a consolidation, 361 to
    // 481 MiB measured at the collection, 201 MiB of rest too many, and a process that left its work 127 MiB counted
    // itself 138 MiB past its ceiling 20 ms later; a lane of the job's writer was refused a block (2026-11-22).
    private readonly Lock _noteGate = new Lock();
    private long _measuredAtCollection;
    private int _notedCollections = -1;

    // Taken by every writer of the rest: a give-back that wrote the rest it read before a collection's was read put the
    // collection's number back, and the next reservation read the same collection again, its let go and its reuse lost.
    private readonly object _restGate = new object();

    // The bytes measured work took back since the last full collection from what the pool keeps, parked or free in its slabs,
    // less those it gave back for the pool to keep: the rest's no more, or the rest's again when below zero. Read as none
    // below zero, the blocks a writer gave back went uncounted until the next collection, and a writer under a limit of 1 GiB
    // was granted a block of 64 MiB the heap had no room for, beside 252 MiB of them (2026-11-16).
    private long _reused;

    // Held by the thread that asks for a collection, while it runs: another that finds it taken waits on it, as it would on
    // the collection itself, and reserves against what the collection left.
    private readonly Lock _collecting = new Lock();
    private int _futile = -1;

    // The count of collections at which the reservations nearing the ceiling last had the memory kept let go of a share.
    private int _keptGivenAt = -1;

    // The process's own: what its container used, or its machine outside one, past what the registry knows, at
    // its last reading; and the timer that reads it again, made once something holds the process.
    private long _containerRest;
    private Timer? _containerTimer;

    /// <summary>A budget under which the queries of its sessions hold <paramref name="ceilingBytes"/> at most, together.</summary>
    /// <param name="ceilingBytes">The bytes they may hold at once.</param>
    /// <exception cref="ArgumentOutOfRangeException">The ceiling is not positive.</exception>
    public QueryMemoryBudget(long ceilingBytes)
        : this(ceilingBytes - AsideOf(ceilingBytes), Process)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(ceilingBytes);
        _aside = AsideOf(ceilingBytes);
    }

    /// <summary>
    /// What a host's budget of <paramref name="ceilingBytes"/> keeps aside of them, granted to no work that asks: what the work
    /// that goes on takes without asking, to end a batch begun or to write its groups to the scratch (<see cref="Force"/>,
    /// <see cref="Count"/>). A page of 128 KiB for each core, whose lane has one batch begun, and 512 KiB for the scratch's; a
    /// quarter of a small budget at most, and nothing of its first megabyte, which a question of a few groups lives on.
    /// </summary>
    /// <remarks>
    /// Taken past the ceiling, those pages had eight lanes under a budget of 4 MiB hold 4.6: a budget is what the process gives
    /// its questions, and what they hold stays within it.
    /// </remarks>
    private static long AsideOf(long ceilingBytes) =>
        Math.Clamp(ceilingBytes - (1L << 20), 0, Math.Min(Math.Max(0, ceilingBytes / 4), (512L << 10) + (Environment.ProcessorCount * (128L << 10))));

    /// <summary>
    /// A budget under <paramref name="process"/> rather than the process's own, or the process's own when
    /// null. Internal for the tests: a parent of a fixed ceiling holds two budgets under it as the
    /// process does, without the process's ceiling, which moves with what the rest of the process holds.
    /// </summary>
    internal QueryMemoryBudget(long ceilingBytes, QueryMemoryBudget? process)
        : this(ceilingBytes, process, share: 0)
    {
    }

    /// <summary>
    /// The budget of the jobs: <paramref name="share"/>, one in this many of the process's limit, read again as the limit
    /// moves. What it reserves asks the process too, which weighs it against the rest of its memory.
    /// </summary>
    private QueryMemoryBudget(int share)
        : this(0, Process, share)
    {
    }

    private QueryMemoryBudget(long ceilingBytes, QueryMemoryBudget? process, int share, long granted = 0)
    {
        _ceiling = ceilingBytes;
        _process = process;
        _share = share;
        _granted = granted;
        _grantLeft = granted;
        Account = new BudgetAccount(this, process is null ? "library's own work" : "work", refuses: share > 0);
        if (process is null && Volatile.Read(ref s_reading) is not null)
        {
            Watch();
        }
    }

    /// <summary>
    /// Reads again what the process uses against its limit, once the host set one (<see cref="VortexMemory.SetLimit"/>), and
    /// from then on each second: the process's own budget alone.
    /// </summary>
    internal void ReadMemory()
    {
        Volatile.Write(ref s_reading, VortexMemory.Read());
        if (_process is null && Volatile.Read(ref s_reading) is not null)
        {
            Watch();
        }
    }

    /// <summary>
    /// Reads the process's memory now, and starts the timer that reads it again off the threads that reserve, once. Made with
    /// no flow of the thread that starts it: its locals are no business of the timer's.
    /// </summary>
    private void Watch()
    {
        ReadContainer();
        if (Volatile.Read(ref _containerTimer) is not null)
        {
            return;
        }

        Timer timer;
        using (ExecutionContext.SuppressFlow())
        {
            timer = new Timer(static budget => ((QueryMemoryBudget)budget!).ReadContainer(), this, Timeout.Infinite, Timeout.Infinite);
        }

        if (Interlocked.CompareExchange(ref _containerTimer, timer, null) is null)
        {
            timer.Change(ContainerReadMilliseconds, ContainerReadMilliseconds);
        }
        else
        {
            timer.Dispose();
        }
    }

    /// <summary>
    /// The account of the work under the budget that is not a query and gives its blocks back itself, in a <c>finally</c> or
    /// at its own end: for the process's own, a sealed read's buffers, a sealing sink's frame, an index builder's rents.
    /// </summary>
    internal BudgetAccount Account { get; }

    /// <summary>
    /// The bytes the queries under the budget may hold at once: the host's ceiling; for the process's
    /// own, what its limit leaves past the rest of its memory, which moves as the process does.
    /// </summary>
    public long CeilingBytes => _process is null ? Available() : OwnCeiling + _aside;

    /// <summary>What the budget grants the work that asks: its ceiling less what it keeps aside of it (<see cref="AsideOf"/>).</summary>
    internal long GrantedBytes => _process is null ? Available() : OwnCeiling;

    /// <summary>What the queries under the budget may be granted as things stand: by it, or by the process's when that is less.</summary>
    internal long LeastCeiling => _process is null ? GrantedBytes : Math.Min(GrantedBytes, _process.LeastCeiling);

    /// <summary>What each query under the budget may count on: as much as each of the others that hold memory under it, or under the process's when that is less.</summary>
    internal long LeastShare
    {
        get
        {
            long share = GrantedBytes / Math.Max(1, ActiveQueries);
            return _process is null ? share : Math.Min(share, _process.LeastShare);
        }
    }

    /// <summary>What a child grants at most: its share of the process's limit as it stands, or the ceiling it was given less what it keeps aside.</summary>
    private long OwnCeiling => _share > 0 ? ProcessLimit() / _share : _ceiling;

    /// <summary>
    /// Whether a block the work under the budget rents may never pass its ceiling: an account under it refuses the block
    /// rather than count it past (<see cref="QueryMemoryBudget.Force"/>), and the work that asked gives way. What a
    /// compaction job's budget is, whose blocks are its whole memory.
    /// </summary>
    internal bool Hard { get; init; }

    /// <summary>Whether a reservation under the budget was refused since it was made.</summary>
    internal bool WasRefused => Volatile.Read(ref _refused) != 0;

    /// <summary>The bytes they hold now.</summary>
    public long ReservedBytes => Atomic.Read(ref _reserved);

    /// <summary>The most bytes they held at once, since the budget was made.</summary>
    internal long PeakBytes => Atomic.Read(ref _peak);

    /// <summary>
    /// The process's budget, which every session shares unless given another. Its limit is the memory
    /// the collector may commit — the heap's hard limit when one is set, its share of a container's
    /// limit in a container, the machine's memory otherwise — and a container's own limit, read again as
    /// it runs, each less a margin. Of it, the work gets what the rest of the process leaves: a limit of
    /// 4 GB is not 4 GB for the queries. The jobs reserve in it too, unless a session gives them a budget
    /// of their own: one registry for both, and the shares the host sets.
    /// </summary>
    /// <remarks>Its ceiling is read again at each use (<see cref="ProcessLimit"/>), never from what it was made with.</remarks>
    internal static QueryMemoryBudget Process { get; } = new QueryMemoryBudget(0, process: null);

    /// <summary>
    /// The jobs' budget of every session given none of its own: <see cref="JobsShare"/>, one in this many, of the process's
    /// limit as it stands. Each block a job takes asks the process too, which weighs it against the rest of its memory as
    /// it weighs a question's, has the memory kept let go and the collector run before it refuses, and counts it so that
    /// the questions see it. A writer's account that forces past its budget is counted there and never refused.
    /// </summary>
    internal static QueryMemoryBudget Jobs { get; } = new QueryMemoryBudget(JobsShare);

    /// <summary>The budget the questions and scans of <paramref name="session"/> reserve in: its own, the process's when it gives none.</summary>
    internal static QueryMemoryBudget Of(VortexSession session) => session.Options.MemoryBudget ?? Process;

    /// <summary>The process's budget, which this one reserves in too: itself for the process's own.</summary>
    internal QueryMemoryBudget Root => _process?.Root ?? this;

    /// <summary>The budget the jobs and writers of <paramref name="session"/> reserve in: its own, the jobs' share of the process's limit when it gives none.</summary>
    internal static QueryMemoryBudget JobsOf(VortexSession session) => session.Options.JobMemoryBudget ?? Jobs;

    /// <summary>
    /// A budget under this one that refuses a block past its own ceiling and past this one's (<see cref="Hard"/>): what a
    /// compaction job's inputs, or its writer, rent under, so that the job learns what each held at most.
    /// </summary>
    /// <param name="ceilingBytes">Its own ceiling.</param>
    /// <param name="countsPast"><see cref="CountsPast"/>.</param>
    /// <param name="past"><see cref="Past"/>.</param>
    internal QueryMemoryBudget HardChild(long ceilingBytes = long.MaxValue / 4, bool countsPast = false, bool past = false) =>
        new QueryMemoryBudget(ceilingBytes, this) { Hard = true, CountsPast = countsPast || past, Past = past };

    /// <summary>
    /// Whether a hard budget counts past its ceiling a block its work could not reserve, the process bounding it
    /// (<see cref="Force"/>), rather than refuse it: what the budget of a compaction job's writer is, and the job's own
    /// for it. A writer cannot wait in the middle of a chunk it encodes, and does not yet reserve what it takes before it
    /// takes it: refused a block, it gave up the job and what the job had written. What it takes past its share, the
    /// job's inputs, which reserve before they take, find taken, and wait or end their merge at the key it reached. A
    /// reservation under such a budget is still told no at its ceiling.
    /// </summary>
    internal bool CountsPast { get; init; }

    /// <summary>
    /// Whether a hard budget counts every block its work takes, whatever this budget and the process's hold: a compaction
    /// job's that nothing makes smaller any more, in its turn, one at a time in the process.
    /// </summary>
    internal bool Past { get; init; }

    /// <summary>
    /// <see cref="HardChild(long, bool, bool)"/>, funded by <paramref name="grant"/>, a reservation this budget granted
    /// (<see cref="ReserveAsync"/>), which the child takes over: its first reservations take the grant's bytes, which this
    /// budget counts already, and ask this one for what passes them; its releases go back to this one, as any child's do.
    /// What is left of the grant goes back when the child's work closes it (<see cref="CloseGrant"/>).
    /// </summary>
    internal QueryMemoryBudget HardChild(MemoryGrant grant, bool countsPast = false, bool past = false) =>
        new QueryMemoryBudget(long.MaxValue / 4, this, share: 0, granted: grant.TakeOver()) { Hard = true, CountsPast = countsPast || past, Past = past };

    /// <summary>What is left of the grant that funds the budget (<see cref="HardChild(MemoryGrant, bool, bool)"/>): 0 for one no grant funds, or once closed.</summary>
    internal long GrantLeft => Math.Max(0, Atomic.Read(ref _grantLeft));

    /// <summary>
    /// Ends the grant that funds the budget, once its work is done: what is left of it goes back to the parent now; what the
    /// budget holds goes back as it is released, as it always does.
    /// </summary>
    internal void CloseGrant()
    {
        if (_granted == 0)
        {
            return;
        }

        long left = Atomic.Exchange(ref _grantLeft, -1);
        if (left > 0)
        {
            _process!.Release(left);
        }
    }

    /// <summary>
    /// Reserves <paramref name="bytes"/> under this budget and the process's, waiting for room when the work under the budget
    /// holds it: the reservation takes its turn, the first to begin first, and is taken in the same step as the room another
    /// gives back, so that none passes it; no thread waits meanwhile. Granted at once when the room is there. Null, nothing
    /// reserved, when it can never be granted: past the budget's ceiling, or nothing under the budget holds what would make
    /// room, which no release would then wake.
    /// </summary>
    /// <remarks>
    /// What a compaction job asks before it reads anything, holding nothing: a job of another table that holds the memory
    /// gives it back as it ends, and the job runs then at its width, where a block refused at its start gave it up and the
    /// next plan narrowed it. A job that holds memory never waits for more (the rule of the two cases): it writes a chunk
    /// early, or gives way.
    /// </remarks>
    /// <exception cref="OperationCanceledException">The wait was cancelled; nothing is reserved.</exception>
    /// <exception cref="Exception">What the reservation threw as its turn came, but an out-of-memory; nothing is reserved.</exception>
    internal ValueTask<MemoryGrant?> ReserveAsync(long bytes, CancellationToken cancellationToken)
    {
        if (bytes <= 0)
        {
            return new ValueTask<MemoryGrant?>(new MemoryGrant(this, 0));
        }

        if (bytes > Ceiling)
        {
            return new ValueTask<MemoryGrant?>((MemoryGrant?)null);
        }

        if (Volatile.Read(ref _waiting) == 0 && TryReserve(bytes))
        {
            return new ValueTask<MemoryGrant?>(new MemoryGrant(this, bytes));
        }

        cancellationToken.ThrowIfCancellationRequested();
        Waiter waiter = new Waiter(bytes, Begins()) { Budget = this };
        Join(waiter, cancellationToken);
        Serve();
        return new ValueTask<MemoryGrant?>(waiter.Task);
    }

    /// <summary>
    /// The turn of <paramref name="step"/>, a piece of a question's work the budget refused <paramref name="bytes"/>, in the
    /// budget's line behind those of the questions that began before its own (<see cref="Join"/>): granted once the room is
    /// there; null once nothing under the budget goes on that would make it, the step then the one that does, to be made smaller or to go past
    /// the ceiling; null too, with <paramref name="gives"/>, for the step to give back what it holds and ask again, when the
    /// first of the line needs it (<see cref="AsksToGive"/>). No thread waits meanwhile, and the step counts as going on again
    /// from the moment it is served.
    /// </summary>
    /// <param name="bytes">The bytes to reserve.</param>
    /// <param name="step">The piece of work that waits.</param>
    /// <param name="gives">The bytes it holds that it gives back when told no: groups, rows it can write to the scratch.</param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <remarks>
    /// The step may hold memory while it waits, and so may others in the line: none waits for good, since the line is served
    /// when the work that goes on (<see cref="GoesOn"/>) is down to none. Whether a turn comes is told by that count and by
    /// the order of the line, never by what a question is thought to need.
    /// </remarks>
    /// <exception cref="OperationCanceledException">The wait was cancelled; nothing is reserved.</exception>
    /// <exception cref="Exception">What the reservation threw as its turn came, but an out-of-memory; nothing is reserved.</exception>
    internal async ValueTask<MemoryGrant?> TurnAsync(long bytes, Aggregating.MemoryStep step, long gives, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Waiter waiter = new Waiter(bytes, step.Began) { Budget = this, Step = step, Gives = gives };
        try
        {
            // In the line before it leaves the work that goes on: out of both for a moment, it had the first of the others, which
            // began after it, told that nothing went on, and go past the ceiling with what this one waits for.
            Join(waiter, cancellationToken);
            try
            {
                step.Park();
            }
            catch
            {
                // Never to be served, it would hold the line for good.
                Leave(waiter);
                throw;
            }

            waiter.Ready = true;
            Serve();
            return await waiter.Task.ConfigureAwait(false);
        }
        finally
        {
            step.Resume();
        }
    }

    /// <summary>
    /// A reservation takes its place in the line, behind those of the questions that began before its own and those of its
    /// own already there; its caller serves the line at once: room may have come since it was refused.
    /// </summary>
    /// <remarks>
    /// In the order they were refused instead, a question served went back behind every other at its next block, each keeping
    /// what it held meanwhile: under a limit of 1 GiB, 32 group bys took turns a block at a time, and none ended in 14 s.
    /// The first to begin is always served first, ends, and gives back all it holds.
    /// </remarks>
    private void Join(Waiter waiter, CancellationToken cancellationToken)
    {
        lock (_waitGate)
        {
            // From the end: a reservation is most often its line's youngest.
            if (_lastWaiter is null || _lastWaiter.Began <= waiter.Began)
            {
                Follow(_lastWaiter, waiter);
            }
            else
            {
                Waiter? before = null;
                for (Waiter? next = _firstWaiter; next is not null && next.Began <= waiter.Began; next = next.Next)
                {
                    before = next;
                }

                Follow(before, waiter);
            }

            Interlocked.Increment(ref _waiting);
        }

        // What the process's budget refused, only a release under it tells of, whichever budget it comes from.
        if (_process is not null)
        {
            Root.Told(this);
        }

        if (cancellationToken.CanBeCanceled)
        {
            waiter.Cancellation = cancellationToken.UnsafeRegister(static (state, token) => ((Waiter)state!).Cancel(token), waiter);
        }
    }

    /// <summary>Puts <paramref name="waiter"/> in the line right behind <paramref name="before"/>, at its head for null. Under the gate of the line.</summary>
    private void Follow(Waiter? before, Waiter waiter)
    {
        if (before is null)
        {
            waiter.Next = _firstWaiter;
            _firstWaiter = waiter;
        }
        else
        {
            waiter.Next = before.Next;
            before.Next = waiter;
        }

        if (waiter.Next is null)
        {
            _lastWaiter = waiter;
        }
    }

    // The questions and the jobs' reservations that began in the process, numbered in their order.
    private static long s_began;

    /// <summary>The number of a question, or of a job's reservation, that begins: lower than any that begins after.</summary>
    internal static long Begins() => Atomic.Increment(ref s_began);

    // The process's own: the budgets under it whose lines hold a reservation, served as any budget gives memory back.
    private readonly Lock _toldGate = new Lock();
    private QueryMemoryBudget[] _told = [];

    /// <summary>The process's own: <paramref name="budget"/>, a budget under it, holds a reservation that waits.</summary>
    private void Told(QueryMemoryBudget budget)
    {
        lock (_toldGate)
        {
            if (Array.IndexOf(_told, budget) < 0)
            {
                Volatile.Write(ref _told, [.. _told, budget]);
            }
        }
    }

    /// <summary>The process's own: serves the lines of the budgets under it, those left empty forgotten.</summary>
    private void ServeTold()
    {
        foreach (QueryMemoryBudget budget in Volatile.Read(ref _told))
        {
            budget.Serve();
            if (Volatile.Read(ref budget._waiting) != 0)
            {
                continue;
            }

            lock (_toldGate)
            {
                // Read again under the gate: a reservation counts itself before it tells the process of its budget.
                if (Volatile.Read(ref budget._waiting) == 0)
                {
                    Volatile.Write(ref _told, Array.FindAll(_told, told => told != budget));
                }
            }
        }
    }

    // The work of the questions under the budget that goes on (GoesOn).
    private int _goingOn;

    /// <summary>
    /// <paramref name="change"/> more, or less, of the work under the budget goes on: work that will give memory back with
    /// nothing from outside, a pass, a part read back. A question that waits for memory, for its reader or for another
    /// question is none of it. Down to none, no release is to come: the lines are served for the first in each to go on.
    /// </summary>
    internal void GoesOn(int change)
    {
        if (change == 0)
        {
            return;
        }

        bool none = false;
        for (QueryMemoryBudget? budget = this; budget is not null; budget = budget._process)
        {
            none |= Interlocked.Add(ref budget._goingOn, change) == 0;
        }

        if (none)
        {
            QueryMemoryBudget root = Root;
            root.Serve();
            root.ServeTold();
        }
    }

    /// <summary>Whether no reservation waits under the budget nor the process's own.</summary>
    internal bool LineIsEmpty => Volatile.Read(ref _waiting) == 0 && (_process?.LineIsEmpty ?? true);

    /// <summary>
    /// Whether no work of a question goes on that would make room for <paramref name="bytes"/> more: none under this budget,
    /// when its own ceiling is in the way, nor any under the process's, when that one is; none but the piece that asks, with
    /// <paramref name="asking"/> 1.
    /// </summary>
    internal bool NoneGoesOn(long bytes, int asking = 0)
    {
        if (_process is null)
        {
            return Volatile.Read(ref _goingOn) <= asking;
        }

        return (Volatile.Read(ref _goingOn) <= asking || ReservedBytes + Atomic.Read(ref _seen) + bytes <= OwnCeiling)
            && (_process.HasRoom(bytes) || _process.NoneGoesOn(bytes, asking));
    }

    /// <summary>
    /// Serves the reservations that wait, in the line's order, while the room is there: each taken in the same step, its task
    /// ended outside the gate. The first that does not fit stops the turn, unless nothing would wake it: nothing under the
    /// budget holds memory, for a job's; nothing under it goes on, for a question's step. It is told no then, and leaves the
    /// line. A cancelled one leaves its turn. A job's that does not fit keeps its place, and lets the first step behind it by
    /// once nothing goes on: what the job waits for may be what the step holds.
    /// </summary>
    private void Serve()
    {
        // One turn at a time: a reservation taken in a turn may have the memory kept let go, whose release serves again on
        // the same thread, and would grant the head twice. A release meanwhile, on any thread, is counted by the one that
        // serves, which leaves only once no release came since its last turn began: asked for beside the mark of the turn,
        // rather than in one count with it, a turn could be asked for as the last one left, and none came.
        if (Volatile.Read(ref _waiting) == 0 || Interlocked.Increment(ref _serves) != 1)
        {
            return;
        }

        int asked = 1;
        bool served = false;
        try
        {
            int seen;
            do
            {
                seen = asked;
                ServeTurn();
                asked = Interlocked.CompareExchange(ref _serves, 0, seen);
            }
            while (asked != seen);
            served = true;
        }
        finally
        {
            // Left whatever the turn met: a turn that threw and kept the mark kept every turn after it out, and every
            // reservation waiting for good, with no trace of why.
            if (!served)
            {
                Volatile.Write(ref _serves, 0);
            }
        }
    }

    // The turns asked for since the one that serves the waiting reservations now began, itself counted; 0 when none does.
    private int _serves;

    /// <summary>One turn of <see cref="Serve"/>.</summary>
    /// <remarks>
    /// The head's reservation is tried out of the gate: the process's may let go of the memory kept and run a full
    /// collection, which every caller of <see cref="ReserveAsync"/> waited on to queue. The head stays the head meanwhile:
    /// only a turn takes waiters out, and one turn runs at a time. A reservation that throws, but for an out-of-memory, is
    /// the head's failure: the head is told so and leaves its turn, and the ones behind it are served on.
    /// </remarks>
    private void ServeTurn()
    {
        Waiter? served = null;
        Waiter? lastServed = null;
        try
        {
            // The job that keeps its place ahead of the reservation looked at; null while that one is the first.
            Waiter? before = null;
            while (true)
            {
                Waiter? head;
                lock (_waitGate)
                {
                    head = before is null ? _firstWaiter : before.Next;
                }

                if (head is null)
                {
                    break;
                }

                bool cancelled = head.Task.IsCompleted;
                if (!cancelled && !head.Ready)
                {
                    // Not out of the work that goes on yet: what puts it there serves the line next.
                    break;
                }

                if (before is not null && head.Step is null && !cancelled)
                {
                    before = head;
                    continue;
                }

                bool granted = false;
                bool alone = false;
                if (!cancelled)
                {
                    try
                    {
                        ServeFault?.Invoke();
                        if (head.Step is null)
                        {
                            granted = CanReserve(head.Bytes) && TryTake(head.Bytes, kept: false);
                            alone = ReservedBytes <= 0;
                        }
                        else
                        {
                            // Asked of the process's budget with its last resorts, a collection among them, only once no
                            // other work would make the room.
                            granted = before is null && HasRoom(head.Bytes) && TryTake(head.Bytes, kept: false);
                            alone = !granted && NoneGoesOn(head.Bytes);
                            if (alone && !IsFirst(head, before))
                            {
                                // An older question's joined the line meanwhile, and stopped going on: it is the one told.
                                continue;
                            }

                            granted = granted || (alone && (TryTake(head.Bytes, kept: false) || (Root.CollectResident() && TryTake(head.Bytes, kept: false))));
                            if (alone)
                            {
                                alone = !granted && !AsksToGive(head, among: null);
                            }
                            else if (!granted && before is null && Volatile.Read(ref Root._giving) == 0 && !HasRoom(head.Bytes))
                            {
                                // Others go on, and what they hold may come back late: one that waits, of a question that
                                // began after the first's, does nothing with what it holds meanwhile.
                                _ = AsksToGive(head, among: head.Began);
                            }
                        }
                    }
                    catch (Exception failure) when (failure is not OutOfMemoryException)
                    {
                        // Met again at every turn, it would hold the ones behind for good: the head leaves with it.
                        head.Failure = failure;
                    }
                }

                if (!cancelled && !granted && head.Failure is null && !alone)
                {
                    if (head.Step is not null)
                    {
                        break;
                    }

                    before = head;
                    continue;
                }

                lock (_waitGate)
                {
                    // One told to give back what it holds, for the first of another line, left this one already: what followed
                    // it does still.
                    if (Unlink(head))
                    {
                        head.Next = null;
                    }
                }

                if (!cancelled && !head.Claim())
                {
                    // Told meanwhile to give back what it holds, for the first of another line.
                    if (granted)
                    {
                        Release(head.Bytes);
                    }
                }
                else if (!cancelled)
                {
                    // Going on again before the next of the line is looked at: one at a time goes past the ceiling.
                    head.Step?.Resume();

                    // Kept in their order, ended in it.
                    head.Granted = granted;
                    if (lastServed is null)
                    {
                        served = head;
                    }
                    else
                    {
                        lastServed.Next = head;
                    }

                    lastServed = head;
                }
            }
        }
        finally
        {
            // Ended past the gate, whatever the turn met: a continuation runs elsewhere (RunContinuationsAsynchronously), and
            // a grant whose waiter was cancelled meanwhile goes back.
            while (served is { } waiter)
            {
                served = waiter.Next;
                waiter.Next = null;
                waiter.End(this);
            }
        }
    }

    /// <summary>Whether <paramref name="head"/> comes first in the line still, or right behind <paramref name="before"/>.</summary>
    private bool IsFirst(Waiter head, Waiter? before)
    {
        lock (_waitGate)
        {
            return (before is null ? _firstWaiter : before.Next) == head;
        }
    }

    // The process's own: the results under it whose reader may stop reading, each held by its reader alone.
    private readonly Lock _unreadGate = new Lock();
    private WeakReference<Aggregating.UnreadRows>[] _unread = [];

    /// <summary>A result held under the budget has a reader (<see cref="AsksUnread"/>).</summary>
    internal void Read(WeakReference<Aggregating.UnreadRows> result)
    {
        QueryMemoryBudget root = Root;
        lock (root._unreadGate)
        {
            // Those whose reader left without a word go with the next.
            Volatile.Write(ref root._unread, [.. Array.FindAll(root._unread, static known => known.TryGetTarget(out _)), result]);
        }
    }

    /// <summary>A result's reader is done with it.</summary>
    internal void Unread(WeakReference<Aggregating.UnreadRows> result)
    {
        QueryMemoryBudget root = Root;
        lock (root._unreadGate)
        {
            Volatile.Write(ref root._unread, Array.FindAll(root._unread, known => known != result));
        }
    }

    /// <summary>
    /// Has the result that holds the most, of those in the way of <paramref name="bytes"/> whose reader has a batch in hand, go
    /// on without its reader (<see cref="Aggregating.UnreadRows.TryGoOn"/>); false when none holds enough to be worth writing.
    /// </summary>
    private bool AsksUnread(long bytes)
    {
        if (Volatile.Read(ref Root._unread).Length == 0)
        {
            return false;
        }

        while (true)
        {
            QueryMemoryBudget? tight = ShortAbove(bytes);
            Aggregating.UnreadRows? largest = null;
            long most = Math.Max(LeastUnread, Math.Max(Math.Min(MostUnread, Ceiling / 16), Ceiling / 256));
            foreach (WeakReference<Aggregating.UnreadRows> known in Volatile.Read(ref Root._unread))
            {
                if (known.TryGetTarget(out Aggregating.UnreadRows? result) && result.Waiting is long held && held > most
                    && (result.Budget == this || (tight is not null && (result.Budget == tight || result.Budget.LiesUnder(tight)))))
                {
                    (largest, most) = (result, held);
                }
            }

            if (largest is null || largest.TryGoOn())
            {
                return largest is not null;
            }
        }
    }

    /// <summary>
    /// The fewest bytes a result holds for its rows to be written aside, a sixteenth of the budget from there to
    /// <see cref="MostUnread"/>: a batch's (<see cref="Aggregating.QueryMemory.BatchBytes"/>), which stays in its reader's hands. Four that
    /// held 128 KiB each took 500 more to go on, and gave nothing back.
    /// </summary>
    private const long LeastUnread = 64L << 10;

    /// <summary>The sixteenth of a budget of 16 MiB: past it, a 256th of the budget when that is more.</summary>
    private const long MostUnread = 1L << 20;

    /// <summary>
    /// Tells the youngest of the questions that wait holding memory they can give back (<see cref="Waiter.Gives"/>) to do so,
    /// for <paramref name="head"/>, the first of the line, which finds no room: what they hold is in its way. Those of every
    /// line under the budget that is short, the process's or one between, those of this one otherwise. False when none holds
    /// any: once nothing goes on, the head is the one that gives back then, or goes past the ceiling.
    /// </summary>
    /// <remarks>
    /// While others go on, one at a time, and of the questions that began after <paramref name="among"/> alone: told only once
    /// nothing else went on, 24 questions of 32 waited on 450 MiB between them while one or two of the others computed, on a
    /// core each. Asked by the order of the questions, not past a share of the ceiling: eight questions within their share each
    /// held 230 MiB between them, all waiting, once the rest of the process had brought the ceiling down to 172, and the first
    /// of them failed.
    /// <para>
    /// Those that hold less than a quarter of what the one that holds the most does are left alone: told to give whatever they
    /// held, 32 questions wrote 59,000 runs of a few groups each, whose places alone took 186 MiB, and none ended in 38 s.
    /// </para>
    /// </remarks>
    /// <param name="head">The first of the line.</param>
    /// <param name="among">The question after which those told began, while others go on; null once nothing does, for any.</param>
    private bool AsksToGive(Waiter head, long? among)
    {
        // A result no one reads first: what the questions that wait hold, they would build again.
        if (among is null && AsksUnread(head.Bytes))
        {
            return true;
        }

        long after = among ?? long.MinValue;

        while (true)
        {
            QueryMemoryBudget? tight = ShortAbove(head.Bytes);
            long most = MostGiven(head, tight, after);
            if (most < LeastGiven)
            {
                return false;
            }

            Waiter? youngest = Younger(head, null, after, most / 4);
            if (tight is not null)
            {
                youngest = tight.Younger(head, youngest, after, most / 4);
                foreach (QueryMemoryBudget budget in Volatile.Read(ref Root._told))
                {
                    youngest = budget == this || !budget.LiesUnder(tight) ? youngest : budget.Younger(head, youngest, after, most / 4);
                }
            }

            if (youngest is null)
            {
                return false;
            }

            if (youngest.Claim())
            {
                // Going on before its wait ends, as one served, and out of its line: left there until a turn came to it, 64,000
                // of them stood behind a head that waited.
                youngest.Budget!.Leave(youngest);
                youngest.Step!.TellToGive();
                youngest.TrySetResult(null);
                return true;
            }
        }
    }

    /// <summary>The outermost budget above this one whose own ceiling does not hold <paramref name="bytes"/> more; null when each does.</summary>
    private QueryMemoryBudget? ShortAbove(long bytes)
    {
        QueryMemoryBudget? tight = null;
        for (QueryMemoryBudget? budget = _process; budget is not null; budget = budget._process)
        {
            if (budget.ReservedBytes + bytes > (budget._process is null ? budget.AvailableFor(bytes) : budget.OwnCeiling))
            {
                tight = budget;
            }
        }

        return tight;
    }

    /// <summary>Whether what is reserved under this budget is reserved under <paramref name="above"/> too.</summary>
    private bool LiesUnder(QueryMemoryBudget above)
    {
        QueryMemoryBudget? budget = _process;
        while (budget is not null && budget != above)
        {
            budget = budget._process;
        }

        return budget is not null;
    }

    /// <summary>The fewest bytes a piece that waits is told to give back: those worth a run.</summary>
    private const long LeastGiven = Aggregating.SpillRun.LeastBytes;

    // The process's own: the pieces told to give back what they hold that have not yet (AsksToGive).
    private int _giving;

    /// <summary>One more piece gives back what it holds, told to by the first of a line, or one fewer.</summary>
    internal void Giving(int change) => Interlocked.Add(ref Root._giving, change);

    /// <summary>The most bytes a piece that waits would give back, of those <see cref="AsksToGive"/> may tell to.</summary>
    private long MostGiven(Waiter head, QueryMemoryBudget? tight, long after)
    {
        long most = MostGiven(head, after);
        if (tight is not null)
        {
            most = Math.Max(most, tight.MostGiven(head, after));
            foreach (QueryMemoryBudget budget in Volatile.Read(ref Root._told))
            {
                most = budget == this || !budget.LiesUnder(tight) ? most : Math.Max(most, budget.MostGiven(head, after));
            }
        }

        return most;
    }

    private long MostGiven(Waiter head, long after)
    {
        long most = 0;
        lock (_waitGate)
        {
            for (Waiter? next = _firstWaiter; next is not null; next = next.Next)
            {
                most = next != head && next.Began > after && next is { Ready: true, Claimed: false, Task.IsCompleted: false } ? Math.Max(most, next.Gives) : most;
            }
        }

        return most;
    }

    /// <summary>
    /// <paramref name="waiter"/> out of the line, its wait ended by another's turn. What follows it is still told by it, for a
    /// turn of this line that stands on it.
    /// </summary>
    private void Leave(Waiter waiter)
    {
        lock (_waitGate)
        {
            _ = Unlink(waiter);
        }
    }

    /// <summary>Takes <paramref name="waiter"/> out of the line, under its gate; false when it left it already.</summary>
    private bool Unlink(Waiter waiter)
    {
        // Found again: an older question's may have come in front of it since.
        Waiter? ahead = null;
        Waiter? next = _firstWaiter;
        for (; next is not null && next != waiter; next = next.Next)
        {
            ahead = next;
        }

        if (next is null)
        {
            return false;
        }

        if (ahead is null)
        {
            _firstWaiter = waiter.Next;
        }
        else
        {
            ahead.Next = waiter.Next;
        }

        if (waiter.Next is null)
        {
            _lastWaiter = ahead;
        }

        Interlocked.Decrement(ref _waiting);
        return true;
    }

    /// <summary>
    /// The youngest of <paramref name="other"/> and of the reservations of this line, <paramref name="head"/> aside, that give
    /// <paramref name="least"/> bytes back at least once told no, their questions begun after <paramref name="after"/>.
    /// </summary>
    private Waiter? Younger(Waiter head, Waiter? other, long after, long least)
    {
        lock (_waitGate)
        {
            for (Waiter? next = _firstWaiter; next is not null; next = next.Next)
            {
                if (next != head && next.Began > after && next.Gives >= least && next is { Ready: true, Claimed: false, Task.IsCompleted: false } && (other is null || next.Began >= other.Began))
                {
                    other = next;
                }
            }
        }

        return other;
    }

    /// <summary>What a turn calls before it reserves for the head, for a test to make the reservation throw.</summary>
    internal Action? ServeFault { get; set; }

    /// <summary>A reservation waiting its turn: its bytes, its task, and the next one.</summary>
    private sealed class Waiter(long bytes, long began) : TaskCompletionSource<MemoryGrant?>(TaskCreationOptions.RunContinuationsAsynchronously)
    {
        internal readonly long Bytes = bytes;

        /// <summary>When its question began, or it did for a job's (<see cref="Begins"/>): its place in the line.</summary>
        internal readonly long Began = began;
        internal Waiter? Next;
        internal bool Granted;
        internal Exception? Failure;
        internal CancellationTokenRegistration Cancellation;
        internal QueryMemoryBudget? Budget;

        /// <summary>The piece of a question's work that waits; null for a job.</summary>
        internal Aggregating.MemoryStep? Step;

        /// <summary>Whether it may be served: a job's from the start, a piece's once it is out of the work that goes on.</summary>
        internal bool Ready
        {
            get => Step is null || Volatile.Read(ref _ready);
            set => Volatile.Write(ref _ready, value);
        }

        private bool _ready;

        /// <summary>The bytes the piece holds that it gives back once told no (<see cref="AsksToGive"/>).</summary>
        internal long Gives;

        private int _claimed;

        /// <summary>Whether its wait is ended by a turn, or by the first of a line that asks it to give back.</summary>
        internal bool Claimed => Volatile.Read(ref _claimed) != 0;

        /// <summary>Takes the end of its wait: one of the two that may end it alone counts it as going on again.</summary>
        internal bool Claim() => Interlocked.Exchange(ref _claimed, 1) == 0;

        /// <summary>
        /// Ends the wait, granted, told no, or failed by its reservation; a grant no one takes any more goes back to
        /// <paramref name="budget"/>.
        /// </summary>
        internal void End(QueryMemoryBudget budget)
        {
            Cancellation.Dispose();
            if (Failure is { } failure)
            {
                TrySetException(failure);
            }
            else if (!Granted)
            {
                TrySetResult(null);
            }
            else if (!TrySetResult(new MemoryGrant(budget, Bytes)))
            {
                budget.Release(Bytes);
            }
        }

        /// <summary>Leaves the turn at once, the ones behind it served when the room is there.</summary>
        internal void Cancel(CancellationToken token)
        {
            if (TrySetCanceled(token) && Budget is { } budget)
            {
                // Served beside the one that cancels, which runs this in its callback: a turn may let go of the memory kept
                // and run a full collection.
                _ = Execution.Waits.UpkeepAsync(static budget => budget.Serve(), budget, "memory budget");
            }
        }
    }

    /// <summary>
    /// The process's own: the parts <see cref="RestBytes"/> is made of, as last read. What its heap held past the measured
    /// work at the last full collection, less what the work took back from the pool since; what a collection of the
    /// youngest generations saw held past that; what the collector kept committed past its heap, which a collection gives
    /// back; what the pinned heap held free between its arrays, which none does; what the work let go since; what a
    /// container uses past what the registry knows; then the bytes the work measures now, the fewest it measured since the
    /// rest was last read, and what it measured when the collector last ran. For a tool that tells which part of the rest
    /// moves (<c>vortex-queries --memory-timeline</c>), and for the memory report.
    /// </summary>
    internal (long Live, long Uncertain, long Reclaimable, long PinnedFree, long Pending, long Container, long Measured, long MeasuredLow, long MeasuredAtCollection) RestParts
    {
        get
        {
            Rest rest = Volatile.Read(ref _rest);
            return (LiveOf(rest), rest.Uncertain, rest.Reclaimable, rest.Pinned, Atomic.Read(ref _pending), Atomic.Read(ref _containerRest),
                Atomic.Read(ref _measured), Atomic.Read(ref _measuredLow), Atomic.Read(ref _measuredAtCollection));
        }
    }

    /// <summary>
    /// The rest of the process's memory: what its heap held past the queries' tables at the last full
    /// collection, what the collector kept committed past its heap, the free space between the pinned heap's
    /// arrays, which the heap's limit counts, and what the queries let go since; or what the container uses past
    /// what the registry knows, the machine outside one, when that is more, which the collector's model does not see
    /// whole: what the native allocator and the runtime keep, and the machine's other programs.
    /// </summary>
    internal long RestBytes
    {
        get
        {
            Rest rest = Volatile.Read(ref _rest);
            long modelled = LiveOf(rest) + rest.Uncertain + rest.Reclaimable + rest.Pinned + Atomic.Read(ref _pending);
            return Volatile.Read(ref _containerTimer) is null || Volatile.Read(ref s_reading) is not { } container
                ? modelled
                : Math.Max(modelled, AgainstHeap(Atomic.Read(ref _containerRest), container.Limit, VortexMemory.CollectorBytes));
        }
    }

    /// <summary>
    /// The part of <paramref name="rest"/>, what a container of <paramref name="limit"/> bytes uses past what the registry
    /// knows, that counts against the process's limit when the collector may commit <paramref name="collector"/> bytes. All
    /// of it when the heap is the container's share. Held to less, by a limit of its own or by the addresses of a 32-bit
    /// process, the heap leaves the container room, which the rest takes first: weighed whole against a heap of 2 GiB, the
    /// 2 GiB that everything in a container of 16 used left the questions none.
    /// </summary>
    internal static long AgainstHeap(long rest, long limit, long collector) =>
        Math.Max(0, rest - Math.Max(0, VortexMemory.HeapOf(limit) - collector));

    // The full collections the budget asked for since the process started, those after which the collector still kept what
    // a collection gives back, and the reservations refused to the work: what the memory report and the meter count.
    private static long s_collectionsAsked;
    private static long s_collectionsFutile;
    private static long s_refusals;

    /// <summary>The full collections the process's budget asked for since the process started, for the work's room or at rest.</summary>
    internal static long CollectionsAsked => Atomic.Read(ref s_collectionsAsked);

    /// <summary>Of <see cref="CollectionsAsked"/>, those after which the collector still kept a sixteenth of the ceiling it could give back.</summary>
    internal static long CollectionsFutile => Atomic.Read(ref s_collectionsFutile);

    /// <summary>The reservations refused to the work since the process started: each a <see cref="VortexMemoryException"/> raised, or a job's step given way.</summary>
    internal static long Refusals => Atomic.Read(ref s_refusals);

    /// <summary>Counts one reservation refused to the work, as its refusal is raised: at the rare points where work fails or gives way.</summary>
    internal static void CountRefusal() => Atomic.Increment(ref s_refusals);

    /// <summary>
    /// The process's own: the rest of its memory and its parts, as a refusal's message tells them, so that the reader sees
    /// which part left the work short. Read when a refusal is raised.
    /// </summary>
    internal string RestText()
    {
        (long live, long uncertain, long reclaimable, long pinnedFree, long pending, long container, _, _, _) = RestParts;
        return string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"{RestBytes:N0}: {live:N0} live, {uncertain:N0} grown since the last full collection, {reclaimable:N0} the collector keeps committed and free, {pinnedFree:N0} free between the arrays of the pinned heap, which no collection gives back, {pending:N0} let go and not yet collected; or {container:N0} its container or its machine uses past what the library knows, other programs included, when that is more");
    }

    /// <summary>The bytes the work under the budget may hold: the host's ceiling; for the process's own, its limit as last read.</summary>
    private long Ceiling => _process is null ? ProcessLimit() : OwnCeiling;

    /// <summary>
    /// Reads the process's memory again, a container's or what the machine has left outside one, and what is used past
    /// what the registry knows: the reservations, and the memory kept (<see cref="HeldMemory"/>). On the budget's timer, and
    /// after a collection the budget asked for.
    /// </summary>
    private void ReadContainer()
    {
        if (VortexMemory.Read() is { } reading)
        {
            Volatile.Write(ref s_reading, reading);
        }

        if (Volatile.Read(ref s_reading) is { } now)
        {
            Atomic.Write(ref _containerRest, Math.Max(0, now.WorkingSet - ReservedBytes - HeldMemory.TotalBytes()));
        }
    }

    /// <summary>The queries that hold memory under the budget now, those of its sessions; every query of the process, for the process's own.</summary>
    internal int ActiveQueries => Volatile.Read(ref _active);

    /// <summary>A query starts under the budget, and under the process's: one more to share their ceilings with.</summary>
    internal void Enter()
    {
        Interlocked.Increment(ref _active);
        _process?.Enter();
    }

    /// <summary>A query under the budget ended, everything it held given back.</summary>
    internal void Leave()
    {
        Interlocked.Decrement(ref _active);
        _process?.Leave();
    }

    /// <summary>
    /// Reserves <paramref name="bytes"/> under this budget and the process's; false, and nothing reserved,
    /// when either would pass its ceiling. Short of room, the memory kept lets go of what it holds above its
    /// floors, in the registry's order (<see cref="HeldMemory.GiveBack"/>), for the collection that follows to
    /// take it; and the reservations nearing the ceiling have it let go of a share before they get there.
    /// </summary>
    /// <remarks>
    /// With <paramref name="kept"/>, the bytes are those of a block the pool kept, parked or free in a slab alive
    /// (<see cref="BlockPool.Rent"/>): each budget counts them under its own ceiling as any others, and the process's
    /// counts them without weighing them against the rest of its memory (<see cref="TakeKept"/>).
    /// </remarks>
    internal bool TryReserve(long bytes, bool kept = false)
    {
        if (TryTake(bytes, kept))
        {
            return true;
        }

        // Counted here until the budget above refused them, the bytes may have had a reservation that waits take this budget
        // for one whose work will release (ServeTurn), and nothing else wakes it when that work held no other byte: a
        // compaction refused its first block ended, and the one beside it waited for good.
        if (_process is not null)
        {
            Serve();
        }

        return false;
    }

    /// <summary><see cref="TryReserve"/>, which leaves the reservations that wait to its caller.</summary>
    private bool TryTake(long bytes, bool kept)
    {
        if (_process is null)
        {
            if (kept)
            {
                TakeKept(bytes);
                return true;
            }

            long available = AvailableFor(bytes);
            if (TryAdd(ref _reserved, bytes, available))
            {
                GiveBackNear(available);
                return true;
            }

            // What the reservation lacks, no more: what the memory kept lets go reaches the heap only at the collection that
            // follows, and the work's next rents make again what it held. An eighth of the ceiling a time, a host at its ceiling
            // made 4,884 slabs and asked for 795 collections in 8 s; what was lacking, 1,785 and 300, and it answered 48 % more
            // (2026-11-29, vortex-queries --micro churn, 8 workers of 384 MiB under 4 GiB, server collector).
            LetGo(HeldMemory.GiveBack(bytes));
            if (TryAdd(ref _reserved, bytes, Available()))
            {
                return true;
            }

            if (Collect(bytes) is long after)
            {
                return TryAdd(ref _reserved, bytes, after);
            }

            // No collection would help, by the state read now: one another thread observed since may have left room the
            // reads above did not see.
            Observe();
            return TryAdd(ref _reserved, bytes, Available());
        }

        // The peak raised once the parent granted the bytes too: raised before, a block the parent refused counted as held,
        // and a job under a budget of 16 MiB was said to have held 20 MB (2026-11-16).
        if (!TryAdd(ref _reserved, bytes, OwnCeiling, raise: false))
        {
            Refuse();
            return false;
        }

        // The jobs' share asks the process too, which weighs it against the rest of its memory as it weighs the questions':
        // carved out of the limit and never refused there, the jobs given the whole limit filled it with the blocks they
        // rented and those the pool parked for them, 1 222 MiB, and the writer's own arrays, which no account counts,
        // found no room in a heap held to 1.5 GiB, at a new site each run (2026-11-16). A budget a grant funds takes the
        // grant's bytes first, which the parent counts already, and asks it for the rest alone.
        long funded = _granted > 0 ? TakeGrant(bytes) : 0;
        if (bytes > funded && !_process.TryReserve(bytes - funded, kept))
        {
            if (funded > 0)
            {
                FillGrant(funded);
            }

            Atomic.Add(ref _reserved, -bytes);
            Refuse();
            return false;
        }

        Raise(Atomic.Read(ref _reserved));
        return true;
    }

    /// <summary>
    /// What the pool may keep past the room a hard budget's first soft parent leaves before a rent under it has the pool
    /// let go of the rest: its floors, some 3.5 MiB, and room for the blocks a job gives back between two rents. None,
    /// 16 MiB and 64 MiB compacted the backlog bench in 52, 56 and 53 s under 2 GiB, at a peak resident of 1 251, 1 191 and
    /// 1 216 MiB, and in 48, 49 and 52 s under 4 GiB (2026-11-16).
    /// </summary>
    private const long PoolSlackBytes = 16L << 20;

    /// <summary>
    /// Has the pool let go of the blocks it keeps past what the budget the jobs reserve in leaves, the first that is not
    /// hard: the blocks a job rents and those the pool keeps for it then hold within that budget's ceiling. The pool keeps
    /// every block given back, of every size it was asked for, and a job that rents other sizes than the one before keeps
    /// the old ones parked: 762 MiB parked beside 1 347 MiB rented, under a limit of 4 GiB.
    /// </summary>
    internal void KeepPoolWithin()
    {
        QueryMemoryBudget soft = this;
        while (soft.Hard && soft._process is { } parent)
        {
            soft = parent;
        }

        // The pool is the process's: only a share carved out of the process's limit speaks for what it keeps. A host's budget
        // of a few mebibytes would empty it for every other work of the process at each rent, and the process's governor
        // already has it let go as the reservations under that budget near the limit.
        if (soft._share == 0)
        {
            return;
        }

        BlockPool pool = MemoryAccount.Pool;
        long over = soft.ReservedBytes + pool.ParkedBytes - soft.GrantedBytes - PoolSlackBytes;
        if (over > 0)
        {
            Process.LetGoKept(pool.GiveBack(KeptKind.Blocks, over));
        }
    }

    /// <summary>
    /// Tells the process's budget of <paramref name="bytes"/> the memory kept let go of outside its own asking: a sweep of the
    /// registry of kept memory, the pool trimmed under a hard budget, an outsized block replaced. They were live at the last
    /// full collection, so the rest still reads them so until it is told, and would refuse a reservation over bytes that
    /// only a collection it then does not ask for takes back.
    /// </summary>
    internal void LetGoKept(long bytes) => LetGo(bytes);

    /// <summary>Notes a reservation refused, once: a job reads it to tell its own failure from another's.</summary>
    private void Refuse()
    {
        if (Volatile.Read(ref _refused) == 0)
        {
            Volatile.Write(ref _refused, 1);
        }
    }

    /// <summary>
    /// Whether a query holding <paramref name="held"/> may take <paramref name="bytes"/> more of a
    /// ceiling of <paramref name="ceiling"/> without being governed first, its fair share. Past the
    /// threshold, seven eighths of the ceiling, a query that would hold more than
    /// its share, the ceiling over the queries active under the budget, is told no: its lanes turn to
    /// the core first, and the last eighth stays for the queries within their share. A reservation is
    /// never refused for it: without a way to give memory back, a refusal fails a query that would have
    /// fit. Alone, a query's share is the whole ceiling. A query that <paramref name="yields"/> is told no below the
    /// threshold too while a reservation waits, for the room to go to it.
    /// </summary>
    private bool Fair(long bytes, long held, long ceiling, bool yields)
    {
        int active = Volatile.Read(ref _active);
        return active <= 1
            || (ReservedBytes + bytes <= ceiling - (ceiling / 8) && !(yields && Volatile.Read(ref _waiting) > 0))
            || held + bytes <= ceiling / active;
    }

    /// <summary>
    /// Reserves <paramref name="bytes"/> past this budget's ceiling: what a lane takes in the middle of a
    /// batch when the budget refuses it, or emptying its table into the core, counted all the same,
    /// before it gives back its table. The process's ceiling it
    /// passes by a sixteenth of the limit at most, half the margin the collector keeps: past that, the
    /// heap itself would run out, and nothing is reserved. Half of that sixteenth is left to the
    /// first of the line, one piece of work at a time: what writes groups to the scratch takes a little memory to give back
    /// much, and once the others had taken the whole of it, none could write any more.
    /// </summary>
    /// <param name="bytes">The bytes to reserve.</param>
    /// <param name="kept">Whether they are those of a block the pool kept.</param>
    /// <param name="first">Whether they are the first of the line's, or those of work that never waits, a writer's block: the whole sixteenth is theirs.</param>
    /// <returns>Whether it was reserved.</returns>
    /// <remarks>
    /// With <paramref name="kept"/>, the bytes of a block the pool kept: the process's budget counts them whatever it
    /// holds (<see cref="TakeKept"/>), and only a hard budget that is never passed refuses them.
    /// </remarks>
    internal bool Force(long bytes, bool kept = false, bool first = false)
    {
        if (!kept && InjectedRefusals.RefusePast())
        {
            return false;
        }

        if (_process is null)
        {
            if (kept)
            {
                TakeKept(bytes);
                return true;
            }

            if (!TryAdd(ref _reserved, bytes, AvailableFor(bytes) + PastBy(first)))
            {
                return false;
            }

            return true;
        }

        if ((Hard && !CountsPast) || (BoundsAsProcess && ReservedBytes + bytes > OwnCeiling + PastBy(first)))
        {
            // A hard budget is never passed: the work under it gives way.
            Refuse();
            return false;
        }

        // The jobs' share passed as any budget is, the process bounding it: carved out of the process with no refusal, an append
        // of 324 000 rows under a limit of 1 GiB held 524 MiB of the share's 336, and a block of 64 MiB more failed the heap
        // (2026-11-16).
        if (!_process.Force(bytes, kept, first))
        {
            return false;
        }

        Raise(Atomic.Add(ref _reserved, bytes));
        return true;
    }

    /// <summary>
    /// Counts <paramref name="bytes"/> under this budget and the process's, whatever they hold: for what a question gives
    /// memory back by, some 64 KiB each at most. Refused, or waited for, it would keep all the question could give back.
    /// </summary>
    internal void Count(long bytes)
    {
        _process?.Count(bytes);
        Raise(Atomic.Add(ref _reserved, bytes));
    }

    /// <summary>
    /// Counts <paramref name="bytes"/> past all <see cref="Force"/> allows, for the one piece of work that goes on, when it is
    /// what others hold that leaves it no room: the results their readers have in hand, which come back once read, though
    /// nothing tells when. Refused, a question that fits would fail for the few milliseconds another's batch is read; made to
    /// wait, it would wait for good for the reader that asks it between two batches of the other. One at a time: false once
    /// what the others hold passes the margin already, and false for a question that does not fit by itself.
    /// </summary>
    /// <param name="bytes">The bytes to count.</param>
    /// <param name="held">What the question holds already.</param>
    internal bool Pass(long bytes, long held)
    {
        for (QueryMemoryBudget? budget = this; budget is not null; budget = budget._process)
        {
            bool bounds = budget._process is null || budget.BoundsAsProcess;
            long ceiling = budget._process is null ? budget.AvailableFor(bytes) : budget.OwnCeiling;
            if ((budget.Hard && !budget.CountsPast) || (bounds && (held + bytes > ceiling || budget.ReservedBytes - held > ceiling + budget.PastBy(first: true))))
            {
                return false;
            }
        }

        Count(bytes);
        return true;
    }

    /// <summary>What the process's ceiling may be passed by (<see cref="Force"/>).</summary>
    private long PastBy(bool first) => Ceiling / (first ? 16 : 32);

    /// <summary>Whether a budget of a ceiling of its own is passed by no more than the process's is: the tests' stand-in for a process of that limit.</summary>
    internal bool BoundsAsProcess { get; init; }

    /// <summary>
    /// The process's own: counts <paramref name="bytes"/> of a block the pool kept, parked or free in a slab alive, without
    /// weighing them against the rest of the process's memory. The rest holds them already: the block's account takes them
    /// out of it once the block is its work's (<see cref="Reuse"/>), and the heap holds what it held. Refused there, a
    /// block of a few kilobytes failed a compaction's writer in the middle of a chunk under a pool that kept 505 MiB,
    /// 464 of them free in its slabs (2026-11-21).
    /// </summary>
    /// <remarks>
    /// Counted when the limit left the work no room for them, and when it left none within the sixteenth a block may count
    /// past (<see cref="Force"/>): the blocks that, asked as new memory, had the memory kept let go and the collector run,
    /// and those refused (<see cref="KeptPastRoom"/>, <see cref="KeptPastMargin"/>).
    /// </remarks>
    private void TakeKept(long bytes)
    {
        Observe();
        long held = Atomic.Add(ref _reserved, bytes);
        Raise(held);
        long available = Available();
        if (held > available)
        {
            Atomic.Increment(ref _keptPastRoom);
            if (held > available + (Ceiling / 16))
            {
                Atomic.Increment(ref _keptPastMargin);
            }
        }
    }

    private long _keptPastRoom;
    private long _keptPastMargin;

    /// <summary>The process's own: the blocks the pool kept that work took while the limit left it no room for them (<see cref="TakeKept"/>).</summary>
    internal long KeptPastRoom => Atomic.Read(ref _keptPastRoom);

    /// <summary>The process's own: those of <see cref="KeptPastRoom"/> taken while the limit left none within the sixteenth a block may count past: refused, when asked as new memory.</summary>
    internal long KeptPastMargin => Atomic.Read(ref _keptPastMargin);

    /// <summary>Whether this budget and the process's would grant <paramref name="bytes"/> more now to a query that holds <paramref name="held"/>, without reserving them.</summary>
    internal bool CanReserve(long bytes, long held = 0, bool yields = false)
    {
        if (_process is null)
        {
            long available = AvailableFor(bytes);
            return ReservedBytes + bytes <= available && Fair(bytes, held, available, yields);
        }

        long ceiling = OwnCeiling;
        return ReservedBytes + bytes <= ceiling && Fair(bytes, held, ceiling, yields) && (_share > 0 || _process.CanReserve(bytes, held, yields));
    }

    /// <summary>
    /// Whether the budget that would refuse a query that holds <paramref name="held"/> <paramref name="bytes"/> more, this one
    /// or the process's (<see cref="CanReserve"/>), has other queries under it.
    /// </summary>
    internal bool OthersShare(long bytes, long held)
    {
        for (QueryMemoryBudget? budget = this; budget is not null; budget = budget._process)
        {
            long ceiling = budget._process is null ? budget.AvailableFor(bytes) : budget.OwnCeiling;
            if (budget.ReservedBytes + bytes > ceiling || !budget.Fair(bytes, held, ceiling, yields: true))
            {
                return budget.ActiveQueries > 1;
            }
        }

        return false;
    }

    /// <summary>
    /// Whether this budget and the process's hold <paramref name="bytes"/> more now beside the room other work goes on by
    /// (<see cref="TrySee"/>), no question's share looked at: what the first of the line waits for.
    /// </summary>
    internal bool HasRoom(long bytes)
    {
        long all = bytes + Atomic.Read(ref _seen);
        return ReservedBytes + all <= (_process is null ? AvailableFor(all) : OwnCeiling) && (_process is null || _process.HasRoom(bytes));
    }

    /// <summary>The bytes from which rows, or chunks, that wait to be written are worth writing early (<see cref="Lacks"/>).</summary>
    internal long WorthWriting => Math.Min(1L << 20, GrantedBytes / 16);

    /// <summary>
    /// Whether what holds <paramref name="bytes"/> of rows had better write them than gather more: they are worth it, and the
    /// budgets have no room for as many again, which the buffers the rows lie in take as they grow, or the copy that writes them.
    /// </summary>
    internal bool Lacks(long bytes) => bytes >= WorthWriting && !HasRoom(bytes);

    // The room the questions' work goes on by and holds nothing of (TrySee).
    private long _seen;

    /// <summary>
    /// Whether this budget and the process's hold <paramref name="bytes"/> more now beside the room other work goes on by: a
    /// piece of work may then go on by it, holding nothing ahead, until it is done with it (<see cref="Unsee"/>).
    /// </summary>
    /// <remarks>
    /// What waits in the line, or would hold memory ahead, finds that much less (<see cref="HasRoom"/>), until the work is done.
    /// Looked at and told to no one, the room was taken by the lanes that fold in parts while four others folded their first
    /// batches by it: a distinct count on fourteen lanes passed its budget by up to a quarter, one time in four.
    /// </remarks>
    internal bool TrySee(long bytes)
    {
        long seen = Atomic.Add(ref _seen, bytes);
        if (ReservedBytes + seen <= (_process is null ? AvailableFor(seen) : OwnCeiling) && (_process is null || _process.TrySee(bytes)))
        {
            return true;
        }

        // A reservation that looked meanwhile found that much less.
        _ = Atomic.Add(ref _seen, -bytes);
        ServeLines();
        return false;
    }

    /// <summary>
    /// The work that went on by <paramref name="bytes"/> of room (<see cref="TrySee"/>) is done with it, what it took of them
    /// reserved: the reservations that wait for room take their turn, as after a <see cref="Release"/>.
    /// </summary>
    internal void Unsee(long bytes)
    {
        _ = Atomic.Add(ref _seen, -bytes);
        _process?.Unsee(bytes);
        ServeLines();
    }

    /// <summary>
    /// Gives back <paramref name="bytes"/> reserved, to this budget and the process's, the reservations that wait for room
    /// taking their turn then. A budget a grant funds gives them to its parent too: the grant funds its first reservations
    /// alone, and its parent counts what is left of it and what the budget holds, exactly. Filled again by the releases,
    /// the grant would keep the parent counting the most the budget ever held.
    /// </summary>
    internal void Release(long bytes)
    {
        Atomic.Add(ref _reserved, -bytes);
        _process?.Release(bytes);
        ServeLines();
    }

    /// <summary>The budget's line served, and those of the budgets under the process's own when it is that one.</summary>
    private void ServeLines()
    {
        Serve();
        if (_process is null && Volatile.Read(ref _told).Length > 0)
        {
            ServeTold();
        }
    }

    /// <summary>Takes up to <paramref name="bytes"/> of what is left of the grant that funds the budget, and returns what it took.</summary>
    private long TakeGrant(long bytes)
    {
        long left = Atomic.Read(ref _grantLeft);
        while (true)
        {
            long take = Math.Min(bytes, left);
            if (take <= 0)
            {
                return 0;
            }

            long seen = Atomic.CompareExchange(ref _grantLeft, left - take, left);
            if (seen == left)
            {
                return take;
            }

            left = seen;
        }
    }

    /// <summary>Gives back to the grant that funds the budget up to <paramref name="bytes"/> a reservation refused took of it, never past its bytes, and returns what it took back.</summary>
    private long FillGrant(long bytes)
    {
        long left = Atomic.Read(ref _grantLeft);
        while (true)
        {
            // A grant closed (CloseGrant) takes nothing back: its holder gave what was left of it to the parent.
            long put = left < 0 ? 0 : Math.Min(bytes, _granted - left);
            if (put <= 0)
            {
                return 0;
            }

            long seen = Atomic.CompareExchange(ref _grantLeft, left + put, left);
            if (seen == left)
            {
                return put;
            }

            left = seen;
        }
    }

    /// <summary>
    /// The queries' tables hold <paramref name="delta"/> bytes more, or less: what they let go stays in
    /// the heap, the rest of the process's memory, until a collection takes it.
    /// </summary>
    internal void Measure(long delta)
    {
        QueryMemoryBudget process = Root;
        process.NoteCollection();
        long measured = Atomic.Add(ref process._measured, delta);
        if (delta < 0)
        {
            Atomic.Add(ref process._pending, -delta);
            process.Lower(measured);
        }
    }

    /// <summary>
    /// The process's own, before its measure moves: when a collection ran since the measure last moved, what the work
    /// measures now is what it measured when the collector ran, and is noted with the count of collections
    /// (<see cref="Observe"/> takes it off the heap that collection read). One read of the collections' count a move; the
    /// note is written once a collection, by the first move after it.
    /// </summary>
    /// <remarks>
    /// To within one move: a lane the collector stopped between this reading of the count and its move adds, once it runs
    /// again, bytes the note that another lane then writes counts as measured at the collection.
    /// </remarks>
    private void NoteCollection()
    {
        int collections = GC.CollectionCount(0);
        if (collections == Volatile.Read(ref _notedCollections))
        {
            return;
        }

        lock (_noteGate)
        {
            if (collections > _notedCollections)
            {
                _measuredAtCollection = Atomic.Read(ref _measured);
                Volatile.Write(ref _notedCollections, collections);
            }
        }
    }

    /// <summary>The bytes measured fell to <paramref name="measured"/>: the fewest since the rest was last read, when they are.</summary>
    private void Lower(long measured)
    {
        long low = Atomic.Read(ref _measuredLow);
        while (measured < low)
        {
            long seen = Atomic.CompareExchange(ref _measuredLow, measured, low);
            if (seen == low)
            {
                return;
            }

            low = seen;
        }
    }

    /// <summary>Arrays of <paramref name="bytes"/> the queries' tables replaced with larger ones: in the heap until a collection takes them.</summary>
    internal void Discard(long bytes) => Atomic.Add(ref Root._pending, bytes);

    /// <summary>
    /// Blocks of <paramref name="bytes"/> the work under the budget gave back: no longer measured, and not let go either. The
    /// pool keeps them for the next rent, and what the pool keeps is part of the rest of the process, which the next
    /// observation reads in the heap; a block the pool lets go reaches the collector apart (<see cref="BlockFreed"/>).
    /// Counted as let go, each block a job rents and gives back again counted once more: 3.8 GB of rest were reckoned for a
    /// process of 1.4 GB, after a compaction under a limit of 4 GiB, and the next job was refused a block.
    /// </summary>
    internal void Returned(long bytes)
    {
        QueryMemoryBudget process = Root;
        process.NoteCollection();
        process.Lower(Atomic.Add(ref process._measured, -bytes));
    }

    /// <summary>The array of a block of <paramref name="bytes"/> let go to the collector: in the heap until a collection takes it.</summary>
    internal static void BlockFreed(long bytes) => Atomic.Add(ref Process._pending, bytes);

    /// <summary>
    /// Whether the process has room for a new slab's <paramref name="free"/> bytes past the piece its rent reserved: the
    /// bound a reservation forced past the ceiling has (<see cref="Force"/>). Asked under the gate that makes slabs one at a
    /// time, before the slab is made.
    /// </summary>
    internal static bool SlabRoom(long free)
    {
        QueryMemoryBudget process = Process;
        process.Observe();
        return process.ReservedBytes + process.RestBytes + free <= process.Ceiling;
    }

    /// <summary>
    /// A slab made for a rent, <paramref name="free"/> of its bytes past the rented piece: in the heap from now on and measured
    /// by no work, the rest's as the blocks the pool keeps are, which the pieces cut from it later take back. Unknown until the
    /// next full collection, the room of the slabs made since was taken back from a rest that never held it: a writer under a
    /// limit of 1 GiB was granted a block of 64 MiB, the rest read at 52 MiB in a heap holding 161 past the work (2026-11-16).
    /// </summary>
    internal static void SlabMade(long free)
    {
        QueryMemoryBudget process = Process;
        process.Observe();
        process.Reuse(-free);
    }

    /// <summary>
    /// A slab of <paramref name="bytes"/> let go with its last piece, a rented one given back: its free bytes,
    /// <paramref name="free"/>, the rest of the process's until now, and all of it in the heap until a collection takes it.
    /// </summary>
    internal static void SlabFreed(long free, long bytes)
    {
        QueryMemoryBudget process = Process;
        process.LetGo(free);
        Atomic.Add(ref process._pending, bytes - free);
    }

    /// <summary>
    /// Once the reservations come within <see cref="KeptMarginShare"/> of what the limit leaves, has the memory kept let go
    /// of that share above its floors, before a reservation finds no room: once a collection at most, which the rest read
    /// after the next sees.
    /// </summary>
    private void GiveBackNear(long available)
    {
        long margin = Ceiling / KeptMarginShare;
        if (ReservedBytes <= available - margin)
        {
            return;
        }

        int collections = GC.CollectionCount(GC.MaxGeneration);
        if (Volatile.Read(ref _keptGivenAt) == collections || Interlocked.Exchange(ref _keptGivenAt, collections) == collections)
        {
            return;
        }

        LetGo(HeldMemory.GiveBack(margin));
    }

    /// <summary>
    /// The memory kept let go of <paramref name="bytes"/>: no longer live, which the last full collection read it as, and
    /// in the heap until a collection takes it, as what the queries let go is.
    /// </summary>
    private void LetGo(long bytes)
    {
        if (bytes <= 0)
        {
            return;
        }

        // A full collection done and not read yet drops what was let go before it: read now, it keeps these bytes.
        Observe();

        // Out of what the rest read in the heap, as it lived at the last full collection and as it grew since: taken from the
        // first alone, the bytes the uncertain part held stayed counted there as well as let go, and the budget read 1.2 GB
        // let go beside 726 MB uncertain in a heap of 1.5 GiB, and refused a job everything (2026-11-16).
        lock (_restGate)
        {
            Rest rest = Volatile.Read(ref _rest);
            long fromLive = Math.Min(bytes, rest.Live);
            long fromUncertain = Math.Min(bytes - fromLive, rest.Uncertain);
            Volatile.Write(ref _rest, rest with { Live = rest.Live - fromLive, Uncertain = rest.Uncertain - fromUncertain });
            Atomic.Add(ref _pending, bytes);
        }
    }

    /// <summary>
    /// The process's own: work that measures its blocks took <paramref name="bytes"/> back from what the pool kept, or gave
    /// them back to it when negative. Until the next full collection reads them where they are, the rest no longer counts
    /// them: they are the work's now.
    /// </summary>
    internal void Reuse(long bytes) => Atomic.Add(ref _reused, bytes);

    /// <summary>
    /// What the heap held past the measured work at the last full collection, less what the work took back from the pool
    /// since, and more what it gave back for the pool to keep.
    /// </summary>
    private long LiveOf(Rest rest) => Math.Max(0, rest.Live - Atomic.Read(ref _reused));

    /// <summary>
    /// What the process's limit leaves the queries past the rest of its memory: the library's blocks are
    /// managed, so the collector counts them with the rest of its heap.
    /// </summary>
    private long Available() => Math.Max(0, Ceiling - RestBytes);

    /// <summary>
    /// The rest of the process, read again after each full collection, in two parts. What its heap
    /// held past the queries' tables: the host's memory, the runtime's, the scans' buffers, what a
    /// caller still holds of a result. What the collector kept committed past its heap: the regions
    /// it freed and keeps for what comes next, which a collection that gives them back returns
    /// (300 MiB of them after eight queries at once under 512 MiB, 85 MiB live). What the queries let go before the collection, it took; what they let go since counts
    /// with the rest until the next. What the slabs hold free between their pieces counts with it too: it is room for the
    /// pool's next blocks only, never for the arrays a query's tables grow, and counted as room, eight queries under a heap
    /// held to 512 MiB ran it out of memory (2026-11-16).
    /// </summary>
    /// <remarks>
    /// Between two collections, a counter read; once a collection, the collector's state, read from
    /// the full collection itself: one of the youngest generations after it would count the large
    /// arrays let go since as live. What the heap holds at a collection of the youngest generations,
    /// past the queries' tables and what they let go, is the uncertain part: the host's growth since
    /// the last full collection, and the garbage the oldest generation keeps, which only a full one
    /// tells apart. Before the first full collection, it is all the process knows. It counts with the
    /// rest, and as what a collection may give back (<see cref="Collect"/>).
    /// </remarks>
    /// <param name="ended">
    /// Whether a background collection ended that a reading made while it ran could not tell, and that no count tells: read
    /// then whatever the counts say.
    /// </param>
    private void Observe(bool ended = false)
    {
        Rest seen = Volatile.Read(ref _rest);
        if (!ended && GC.CollectionCount(2) == seen.Collections && GC.CollectionCount(0) == seen.Ephemeral)
        {
            return;
        }

        lock (_restGate)
        {
            Rest rest = Volatile.Read(ref _rest);
            int full = GC.CollectionCount(2);
            int any = GC.CollectionCount(0);
            if (!ended && full == rest.Collections && any == rest.Ephemeral)
            {
                return;
            }

            // The fewest bytes measured since the rest was last read, before which no collection it reads now ran: what a
            // reading takes off the heap when it cannot tell what was measured when the collector ran. The window starts
            // again from what is measured now.
            long measured = Atomic.Read(ref _measured);
            long low = Math.Min(Atomic.Exchange(ref _measuredLow, measured), measured);
            Lower(Atomic.Read(ref _measured));

            // What was measured when the collector ran, when one collection ran since the rest was last read: the measure
            // the first move after it noted (NoteCollection), or the measure now when nothing moved since. And never more
            // than the measure now: a block given back since the collection is the pool's again, and the rest's. The
            // blocks a job gave back and took again before the collection are the work's, and no longer read as the rest's.
            long at = low;
            if (any - rest.Ephemeral == 1)
            {
                lock (_noteGate)
                {
                    if (any > _notedCollections)
                    {
                        _measuredAtCollection = measured;
                        Volatile.Write(ref _notedCollections, any);
                    }

                    if (any == _notedCollections)
                    {
                        at = Math.Min(_measuredAtCollection, measured);
                    }
                }
            }

            // A full collection is read once it is done. A background one is counted from its start, and the collector tells
            // the one before's memory until it ends: read as the new one's, the let go and the reuse since were dropped, the
            // room of four slabs made since among them, and the collection, marked read, was never read once done. A writer
            // under a limit of 1 GiB was granted a block of 64 MiB in a heap that held 108 MiB more than the rest said
            // (2026-11-16).
            GCMemoryInfo blocking = GC.GetGCMemoryInfo(GCKind.FullBlocking);
            GCMemoryInfo background = GC.GetGCMemoryInfo(GCKind.Background);
            GCMemoryInfo info = background.Index > blocking.Index ? background : blocking;
            if (info.Index > rest.FullIndex)
            {
                Atomic.Exchange(ref _pending, 0);
                Atomic.Exchange(ref _reused, 0);
                // A blocking collection's numbers are those of the moment it ran, the one the measure was noted at. A
                // background one's are its end's, which no count tells: the fewest measured since the reading before.
                // The free space between the pinned heap's arrays is committed, and the heap's limit counts it, but no
                // collection gives it back: the pinned heap is never compacted. Counted with the rest, it no longer asks for
                // a collection (Collect): a host that kept 2.5 GB of it had the budget ask for a full collection, blocking
                // and compacting, each time a reservation found no room, and each gave back nothing (2026-11-24).
                long inUse = info.HeapSizeBytes - info.FragmentedBytes;
                long taken = full != rest.Collections && !info.Concurrent ? at : low;
                long pinnedFree = PinnedFree(info);
                rest = new Rest(full, any, info.Index, info.Index, Math.Max(0, inUse - taken), 0, Math.Max(0, info.TotalCommittedBytes - inUse - pinnedFree), pinnedFree);
            }

            // What the queries let go is in the heap or already taken: never more than the heap holds past what lived at the
            // last full collection and what the tables hold. Bytes given back that the heap never held, a lane's working
            // memory admitted and its reads ahead, counted all the same, and 15.7 GB of them piled up between two full
            // collections at 16 clients under a gen0 budget of 128 MiB, for a heap of 1.3 GB: the queries were left nothing,
            // and a query was refused the 64 KiB of a lane (2026-11-08). A collection read before is not read again.
            GCMemoryInfo ephemeral = GC.GetGCMemoryInfo(GCKind.Ephemeral);
            if (ephemeral.Index > rest.Read)
            {
                long inHeap = ephemeral.HeapSizeBytes - ephemeral.FragmentedBytes - at;
                long live = LiveOf(rest);
                rest = rest with { Read = ephemeral.Index, Uncertain = Math.Max(0, inHeap - BoundPending(inHeap - live) - live) };
            }

            Volatile.Write(ref _rest, rest with { Collections = full, Ephemeral = any });
        }
    }

    /// <summary>
    /// What the limit leaves the queries, read for <paramref name="bytes"/> more. Short of room for them, what was let go is
    /// first held to what the heap can hold of it now, past the measured work and the rest.
    /// </summary>
    /// <remarks>
    /// Between two collections, and for as long as a background one runs, whose memory the collector tells once it ends, what
    /// is let go adds up with nothing to bound it: 128 GiB of it under a heap of 430 MB left the queries nothing (2026-12-27).
    /// Read when room lacks alone: the collector adds its heaps up to tell it.
    /// </remarks>
    private long AvailableFor(long bytes)
    {
        Observe();
        long available = Available();
        if (ReservedBytes + bytes <= available || Atomic.Read(ref _pending) <= 0)
        {
            return available;
        }

        lock (_restGate)
        {
            // The fewer measured of before and after the heap is read: what moved meanwhile is let go, and still in the heap.
            long measured = Atomic.Read(ref _measured);
            long inHeap = GC.GetTotalMemory(forceFullCollection: false);
            measured = Math.Min(measured, Atomic.Read(ref _measured));
            Rest rest = Volatile.Read(ref _rest);
            BoundPending(inHeap - measured - LiveOf(rest) - rest.Uncertain);
        }

        return Available();
    }

    /// <summary>What the queries let go and no collection took yet, no more of it than <paramref name="most"/> from now on.</summary>
    private long BoundPending(long most)
    {
        most = Math.Max(0, most);
        long pending = Atomic.Read(ref _pending);
        if (pending <= most)
        {
            return pending;
        }

        Atomic.Add(ref _pending, most - pending);
        return most;
    }

    /// <summary>
    /// The collection that gives back what the collector keeps committed past its heap and takes what
    /// the queries let go, when that is what stands between the reservations and <paramref name="bytes"/>
    /// more, and is worth a sixteenth of the ceiling at least: the ceiling to reserve against after it,
    /// or null when no collection would help. The free space between the pinned heap's arrays is no part of
    /// it, which no collection gives back. Each such collection gives back that much, which the
    /// queries must let go again before the next: a refusal fails a whole query, a collection does not.
    /// One whose collector kept what it held is not asked for again before the collector runs a full
    /// collection of its own. A thread that finds one under way waits for it, which every thread that
    /// allocates does anyway, and reserves against what it left.
    /// </summary>
    private long? Collect(long bytes)
    {
        // A collection whose collector kept what it held is not asked for again, unless a sixteenth of the ceiling was let go
        // since, which it takes whatever it keeps: told futile on what the collector kept committed alone, 100 MB, the next
        // never came, while 1.1 GB of slabs let go waited for it, and a job was refused everything (2026-11-16).
        Rest rest = Volatile.Read(ref _rest);
        long pending = Atomic.Read(ref _pending);
        long reclaimable = rest.Reclaimable + rest.Uncertain + pending;
        long ceiling = Ceiling;
        long live = LiveOf(rest);
        bool futile = GC.CollectionCount(2) == Volatile.Read(ref _futile) && pending < ceiling / 16;
        if (reclaimable < Math.Max(bytes, ceiling / 16) || ReservedBytes + bytes > ceiling - live || futile)
        {
            return null;
        }

        if (!_collecting.TryEnter())
        {
            // Reserved against the ceiling past what lived at the last full collection, as if the collection would take all
            // the heap grew by since, eight queries under a heap held to 512 MiB reserved 276 MiB beside 235 MiB the
            // collection found live, and the heap ran out (2026-11-16). The lock is taken once the collection under way
            // ended, and let go at once.
            _collecting.Enter();
            _collecting.Exit();
            Observe();
            return Available();
        }

        try
        {
            Atomic.Increment(ref s_collectionsAsked);
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            Observe();
            if (Volatile.Read(ref _rest).Reclaimable >= ceiling / 16)
            {
                Atomic.Increment(ref s_collectionsFutile);
                Volatile.Write(ref _futile, GC.CollectionCount(2));
            }

            // What the collection gave back, as the container counts it: read now rather than at the timer's next turn.
            if (Volatile.Read(ref _containerTimer) is not null)
            {
                ReadContainer();
            }
        }
        finally
        {
            _collecting.Exit();
        }

        return Available();
    }

    // The full collection after which the process held resident what it does (CollectResident).
    private int _residentAt = -1;

    /// <summary>
    /// The process's own, for the first of a line when nothing else goes on: what the process holds resident past what the
    /// registry knows read again, and, when it still leaves the work less than the heap's own numbers do, the collection
    /// that hands back what the collector keeps free. False when neither is in the way, or none ran since the last one asked
    /// so: nothing would change.
    /// </summary>
    /// <remarks>
    /// Read once a second, after a burst it held for the rest of the process 580 MiB the collector had free: under a limit
    /// of 1 GiB the budget left its questions nothing, all of them waiting, and the first of them failed on 128 KiB.
    /// </remarks>
    private bool CollectResident()
    {
        if (Volatile.Read(ref _containerTimer) is null || !ResidentBinds())
        {
            return false;
        }

        ReadContainer();
        if (!ResidentBinds())
        {
            return true;
        }

        if (GC.CollectionCount(2) == Volatile.Read(ref _residentAt))
        {
            return false;
        }

        CollectUnlessUnderWay(GCCollectionMode.Aggressive, blocking: true);
        ReadContainer();
        Volatile.Write(ref _residentAt, GC.CollectionCount(2));
        return true;
    }

    /// <summary>Whether what the process holds resident leaves its work less than what its heap was read to hold.</summary>
    private bool ResidentBinds()
    {
        Rest rest = Volatile.Read(ref _rest);
        return RestBytes > LiveOf(rest) + rest.Uncertain + rest.Reclaimable + rest.Pinned + Atomic.Read(ref _pending);
    }

    /// <summary>
    /// The process's own: what lives in the heap now as far as it knows, what the queries and the memory kept let go since the
    /// last full collection left out, and what the collector holds committed past that, but for the holes of the pinned heap.
    /// </summary>
    internal (long Live, long Spare) HeapNow()
    {
        Observe(ended: GC.GetGCMemoryInfo(GCKind.Background).Index > Volatile.Read(ref _rest).FullIndex);
        GCMemoryInfo info = GC.GetGCMemoryInfo();
        long live = Math.Max(0, GC.GetTotalMemory(forceFullCollection: false) - Atomic.Read(ref _pending));
        return (live, Math.Max(0, info.TotalCommittedBytes - live - PinnedFree(info)));
    }

    /// <summary>
    /// The full collection that hands back what the heap of a process at rest holds for nothing (<see cref="HeapAtRest"/>);
    /// none when one is under way for a reservation, which does the same.
    /// </summary>
    internal void CollectAtRest() => CollectUnlessUnderWay(GCCollectionMode.Aggressive, blocking: true);

    /// <summary>
    /// The full collection in the background that tells what lives in the heap of a process that came to rest
    /// (<see cref="HeapAtRest"/>), read once it is done; none when one is under way for a reservation, which tells it too.
    /// </summary>
    internal void CollectToKnow() => CollectUnlessUnderWay(GCCollectionMode.Forced, blocking: false);

    /// <summary>
    /// The process's own, once the heap refused an array: everything the memory kept holds above its floors let go, and the
    /// collection that takes it and packs what lives. After the one under way, which began before this was let go.
    /// </summary>
    internal void MakeRoom()
    {
        LetGo(HeldMemory.GiveBack(long.MaxValue));
        lock (_collecting)
        {
            Atomic.Increment(ref s_collectionsAsked);
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            Observe();
        }
    }

    private void CollectUnlessUnderWay(GCCollectionMode mode, bool blocking)
    {
        if (!_collecting.TryEnter())
        {
            return;
        }

        try
        {
            Atomic.Increment(ref s_collectionsAsked);
            GC.Collect(GC.MaxGeneration, mode, blocking, compacting: blocking);
            Observe();
        }
        finally
        {
            _collecting.Exit();
        }
    }

    private bool TryAdd(ref long reserved, long bytes, long ceiling, bool raise = true)
    {
        long now = Atomic.Read(ref reserved);
        while (true)
        {
            if (now + bytes > ceiling)
            {
                return false;
            }

            long seen = Atomic.CompareExchange(ref reserved, now + bytes, now);
            if (seen == now)
            {
                if (raise)
                {
                    Raise(now + bytes);
                }

                return true;
            }

            now = seen;
        }
    }

    /// <summary>The most bytes held at once, raised to <paramref name="held"/> when it passes it.</summary>
    private void Raise(long held)
    {
        long peak = Atomic.Read(ref _peak);
        while (held > peak)
        {
            long seen = Atomic.CompareExchange(ref _peak, held, peak);
            if (seen == peak)
            {
                return;
            }

            peak = seen;
        }
    }

    /// <summary>
    /// The process's limit, less a margin for what the collector needs to work: an eighth of the
    /// collector's limit, and in a container, read again as it runs, an eighth of the container's when
    /// that is less, the container's use being measured rather than modelled. A limit the host set is
    /// taken as a container's is (<see cref="VortexMemory"/>).
    /// </summary>
    internal static long ProcessLimit()
    {
        long collector = VortexMemory.CollectorBytes;
        long limit = collector - (collector / 8);
        if (Volatile.Read(ref s_reading) is { } container)
        {
            limit = Math.Min(limit, container.Limit - (container.Limit / ContainerMarginShare));
        }

        return Math.Max(limit, 64L << 20);
    }

    /// <summary>
    /// The rest of the process as read after a full collection: the counts of full collections and of collections of any
    /// generation when it was last read; the index of the full collection it was read from, and of the last collection
    /// of any kind; what its heap held past the queries' tables, and what a collection of the youngest generations since
    /// saw held past that; what the collector kept committed past its heap.
    /// </summary>
    private sealed record Rest(int Collections, int Ephemeral, long FullIndex, long Read, long Live, long Uncertain, long Reclaimable, long Pinned);

    /// <summary>The generation of the pinned heap in <see cref="GCMemoryInfo.GenerationInfo"/>: the three generations, then the large objects' heap, then it.</summary>
    private const int PinnedGeneration = 4;

    /// <summary>The bytes the pinned heap held free between its arrays when <paramref name="info"/>'s collection ended.</summary>
    internal static long PinnedFree(GCMemoryInfo info)
    {
        ReadOnlySpan<GCGenerationInfo> generations = info.GenerationInfo;
        return generations.Length > PinnedGeneration ? Math.Max(0, generations[PinnedGeneration].FragmentationAfterBytes) : 0;
    }
}
