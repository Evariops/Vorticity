using System;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Buffers;
using Vorticity.Execution;

namespace Vorticity.Aggregating;

/// <summary>
/// What one query holds of its <see cref="QueryMemoryBudget"/>: reserved at
/// the rare points where its memory grows, a lane's table after a batch, a part of a merge once built;
/// brought down to its result once its groups are merged, and given back when the result is delivered,
/// or when the query fails. Beside what it reserves, what its tables hold, as measured at the same
/// points: the process's budget tells the rest of the process's memory from it.
/// </summary>
/// <remarks>
/// A caller who leaves a result unread and never disposes its enumerator would keep the reservation
/// for good, and the budget would shrink by it for every query after: the finalizer gives it back
/// once nothing holds the result.
/// </remarks>
internal sealed class QueryMemory : IDisposable
{
    /// <summary>
    /// The least a lane reserves ahead: a megabyte, so that a table that grows reserves once a megabyte
    /// rather than once a batch, and the lanes meet on the budget's count that much less often.
    /// </summary>
    internal const long Chunk = 1 << 20;

    private readonly QueryMemoryBudget _budget;
    private long _held;
    private long _peak;
    private long _measured;
    private long _beside;
    private int _left;

    /// <summary>A query's memory under <paramref name="budget"/>, one more query to share its ceiling with until it is given back.</summary>
    internal QueryMemory(QueryMemoryBudget budget)
        : this(budget, QueryMemoryBudget.Begins())
    {
    }

    /// <summary>The memory of work that <paramref name="began"/> before it (<see cref="QueryMemoryBudget.Begins"/>), whose place in the line it keeps.</summary>
    internal QueryMemory(QueryMemoryBudget budget, long began)
    {
        _budget = budget;
        Began = began;
        budget.Enter();
    }

    /// <summary>The budget the query's memory is held under.</summary>
    internal QueryMemoryBudget Budget => _budget;

    /// <summary>Whether its budget, or the process's, has no room left for a piece of memory worth giving back (<see cref="QueryMemoryBudget.WorthWriting"/>).</summary>
    internal bool IsShort => !_budget.HasRoom(_budget.WorthWriting);

    /// <summary>A memory of the same query under the same budget, which outlives this one: that of the rows it sets aside for its reader.</summary>
    internal QueryMemory Beside() => new QueryMemory(_budget, Began);

    /// <summary>When the query began, among those of the process: its place in the line of its budget (<see cref="QueryMemoryBudget.Begins"/>).</summary>
    internal long Began { get; }

    /// <summary>The memory of a question that starts here, under <paramref name="session"/>'s budget, the process's when it gives none.</summary>
    internal static QueryMemory Start(VortexSession session) => new QueryMemory(QueryMemoryBudget.Of(session));

    /// <summary>
    /// The memory of the question <paramref name="spec"/> serves, or, for a question that starts here, one made under
    /// <paramref name="session"/>'s budget: the lease gives back only what it made.
    /// </summary>
    internal static Lease For(ScanSpec spec, VortexSession session) =>
        spec.Memory is { } memory ? new Lease(memory, owned: false) : new Lease(Start(session), owned: true);

    /// <summary>
    /// What a step that reads ahead reserved: <paramref name="bytes"/> of the question's memory, given back when the step
    /// ends; or a memory of its own, for a step of no question, given back whole. The default reserves nothing.
    /// </summary>
    internal readonly struct Reservation(QueryMemory? memory, long bytes, bool owned) : IDisposable
    {
        /// <summary>Whether it reserved anything.</summary>
        internal bool Holds => memory is not null;

        public void Dispose()
        {
            if (memory is null)
            {
                return;
            }

            if (owned)
            {
                memory.Dispose();
            }
            else
            {
                memory.Shrink(bytes);
            }
        }
    }

    /// <summary>A question's memory as a step of it holds it: given back when the step ends only when the step started the question.</summary>
    internal readonly struct Lease(QueryMemory memory, bool owned) : IDisposable
    {
        /// <summary>The question's memory.</summary>
        internal QueryMemory Memory => memory;

        /// <summary>Whether the step started the question, and gives its memory back.</summary>
        internal bool Owned => owned;

        public void Dispose()
        {
            if (owned)
            {
                memory.Dispose();
            }
        }
    }

    // The account the query's blocks are counted in, made at the first block it rents.
    private QuestionAccount? _account;

    /// <summary>
    /// The account the query's blocks are counted in, its scans' reads and batches, its result's batches and what its tops
    /// build: under its budget, given back whole with the rest of the query's memory, whatever a caller still holds of its
    /// result. It refuses none: a batch refused in the middle would fail the query, which waits for room between two.
    /// </summary>
    internal MemoryAccount Account => OwnAccount();

    /// <summary>
    /// <see cref="Account"/> for work that can let go of its blocks and start again once there is room, a sort's: a block the
    /// process has no room for is refused while it <see cref="AttemptAccount.Tries"/>, with <paramref name="tries"/> all along.
    /// </summary>
    internal AttemptAccount Attempts(bool tries = false) => new AttemptAccount(OwnAccount(), tries);

    private QuestionAccount OwnAccount()
    {
        if (Volatile.Read(ref _account) is { } account)
        {
            return account;
        }

        QuestionAccount made = new QuestionAccount(this);
        return Interlocked.CompareExchange(ref _account, made, null) ?? made;
    }

    /// <summary>
    /// The account of a question's blocks. What the question reserved already, its lanes' working memory admitted, its
    /// sorts' and tops' rows, its result, models what its blocks hold: the blocks draw on it first, and only what they hold
    /// past it is reserved, in the process's budget, where the limit lives, and past its ceiling as a lane's growth is when
    /// it must be. Without it, a block would be reserved twice, once by the model and once as it is rented, and a question
    /// would run out at half its budget. A host's budget governs its questions through their models, which give way, spill
    /// or turn to the core when it refuses them: their blocks past the models, which cannot, would leave those no room.
    /// </summary>
    internal sealed class QuestionAccount(QueryMemory memory) : MemoryAccount
    {
        // What the question's blocks hold now, -1 once its memory is given back; and what they reserved past its own, of which
        // what is kept for the next ones (Keep).
        private long _held;
        private long _reserved;
        private long _kept;

        /// <summary>What the question's blocks hold.</summary>
        internal long Held => Math.Max(0, Atomic.Read(ref _held));

        /// <summary>What the question's blocks reserved past what the question reserved itself.</summary>
        internal long ReservedPast => Atomic.Read(ref _reserved);

        internal override bool TryTake(long bytes) => TryTake(bytes, kept: false, refuses: false);

        /// <inheritdoc/>
        internal override bool TryTake(long bytes, long reserved, bool kept) => TryTake(bytes, kept, refuses: false);

        /// <summary>
        /// Counts <paramref name="bytes"/> of a block, <paramref name="kept"/> when the pool kept it; false, and nothing counted,
        /// when the process has no room for them and <paramref name="refuses"/> says to refuse it.
        /// </summary>
        internal bool TryTake(long bytes, bool kept, bool refuses)
        {
            long held = Atomic.Add(ref _held, bytes);
            if (held < bytes)
            {
                // Given back: a block rented now is the caller's, counted nowhere.
                return true;
            }

            long extra = Math.Max(0, held - memory.Held) - Atomic.Read(ref _reserved);
            if (extra <= 0)
            {
                return true;
            }

            // What a block the pool kept holds past the question's own is in the heap already, and is not weighed against
            // the rest of the process's memory.
            QueryMemoryBudget budget = memory._budget.Root;
            if (InjectedRefusals.Refuse() || (!budget.TryReserve(extra, kept) && !budget.Force(extra, kept, first: memory.GoesFirst)))
            {
                if (refuses)
                {
                    Atomic.Add(ref _held, -bytes);
                    return false;
                }

                budget.Count(extra);
            }

            budget.Measure(extra);
            Atomic.Add(ref _reserved, extra);
            return true;
        }

        internal override void Give(long bytes)
        {
            long held = Atomic.Add(ref _held, -bytes);
            if (held < 0)
            {
                return;
            }

            GiveBackPast(held);
        }

        /// <summary>
        /// <paramref name="bytes"/> the process's budget reserved for the question's blocks to come are theirs, whatever they
        /// give back meanwhile, until <see cref="LetKeptGo"/>: they draw on them where they are counted themselves.
        /// </summary>
        internal void Keep(long bytes)
        {
            QueryMemoryBudget budget = memory._budget.Root;
            if (Atomic.Read(ref _held) < 0)
            {
                budget.Release(bytes);
                return;
            }

            Atomic.Add(ref _kept, bytes);
            Atomic.Add(ref _reserved, bytes);
            budget.Measure(bytes);
        }

        /// <summary>What was kept for the question's blocks to come (<see cref="Keep"/>) goes back, but what they drew of it.</summary>
        internal void LetKeptGo()
        {
            Atomic.Exchange(ref _kept, 0);
            if (Atomic.Read(ref _held) is >= 0 and long held)
            {
                GiveBackPast(held);
            }
        }

        /// <summary>What the blocks, which hold <paramref name="held"/> bytes, reserved past what they still need is given back.</summary>
        private void GiveBackPast(long held)
        {
            long need = Math.Max(Atomic.Read(ref _kept), held - memory.Held);
            long reserved = Atomic.Read(ref _reserved);
            while (reserved > need)
            {
                long seen = Atomic.CompareExchange(ref _reserved, need, reserved);
                if (seen == reserved)
                {
                    memory._budget.Root.Release(reserved - need);
                    memory._budget.Root.Returned(reserved - need);
                    return;
                }

                reserved = seen;
            }
        }

        /// <summary>Gives back what the blocks reserved: what comes back after is ignored.</summary>
        internal void Close()
        {
            Atomic.Exchange(ref _held, long.MinValue / 2);
            long reserved = Atomic.Exchange(ref _reserved, 0);
            if (reserved > 0)
            {
                memory._budget.Root.Release(reserved);
                memory._budget.Root.Returned(reserved);
            }
        }

        internal override VortexMemoryException Refused(long bytes) => memory.Exceeded("query's block", -1, bytes);
    }

    /// <summary>
    /// The question's account for a piece of its work that can start again: it refuses a block the process has no room for
    /// while the piece tries, and counts it otherwise, once nothing else goes on that would make the room, or for the batches
    /// the piece handed on, which are filtered or cut by what reads them.
    /// </summary>
    internal sealed class AttemptAccount(QuestionAccount blocks, bool tries) : MemoryAccount
    {
        private bool _tries = tries;

        /// <summary>The piece tries until disposed; <paramref name="refuses"/> false for one that goes on whatever it takes.</summary>
        internal Attempt Tries(bool refuses) => new Attempt(this, refuses);

        internal override bool TryTake(long bytes) => blocks.TryTake(bytes, kept: false, _tries);

        /// <inheritdoc/>
        internal override bool TryTake(long bytes, long reserved, bool kept) => blocks.TryTake(bytes, kept, _tries);

        internal override void Give(long bytes) => blocks.Give(bytes);

        internal override VortexMemoryException Refused(long bytes) => blocks.Refused(bytes);

        /// <summary>A stretch the piece can start again (<see cref="Tries"/>), ended once disposed.</summary>
        internal readonly struct Attempt : IDisposable
        {
            private readonly AttemptAccount _account;

            internal Attempt(AttemptAccount account, bool refuses)
            {
                _account = account;
                account._tries = refuses;
            }

            public void Dispose() => _account._tries = false;
        }
    }

    /// <summary>
    /// The account the blocks of the work <paramref name="memory"/> counts are rented under; for work of no question, an
    /// estimate's sample folded, the caller's, counted nowhere: what it builds may reach a caller, whom no account outlives.
    /// </summary>
    internal static MemoryAccount AccountOf(QueryMemory? memory) => memory?.Account ?? MemoryAccount.Caller;

    /// <summary>The bytes the query holds of its budget.</summary>
    internal long Held => Atomic.Read(ref _held);

    /// <summary>The bytes the query holds of its budget, and its blocks past them of the process's.</summary>
    internal long HeldWhole => Held + (Volatile.Read(ref _account)?.ReservedPast ?? 0);

    /// <summary>The bytes its blocks hold past what the query reserved, reserved in the process's budget.</summary>
    internal long BlocksPast => Volatile.Read(ref _account)?.ReservedPast ?? 0;

    /// <summary>What the process's budget reserved for the query's blocks to come (<see cref="QuestionAccount.Keep"/>).</summary>
    internal void KeepPast(long bytes) => OwnAccount().Keep(bytes);

    /// <summary>What was kept for the query's blocks to come (<see cref="KeepPast"/>) goes back.</summary>
    internal void LetKeptGo() => Volatile.Read(ref _account)?.LetKeptGo();

    /// <summary>What the query holds of its budget is another's to give back from now on: how much.</summary>
    internal long HandOver() => Atomic.Exchange(ref _held, 0);

    /// <summary>The bytes of the blocks its account counts, drawn on what the query reserved or past it.</summary>
    internal long BlocksHeld => Volatile.Read(ref _account)?.Held ?? 0;

    // The query's steps that nothing else goes on beside (MemoryStep), whose blocks come as the first of the line's.
    private int _first;

    /// <summary>Whether a step of the query is the first of the line, nothing else going on that would make it room.</summary>
    internal bool GoesFirst => Volatile.Read(ref _first) > 0;

    /// <summary>One more of the query's steps is the first of the line (<see cref="GoesFirst"/>), or one fewer.</summary>
    internal void First(int change) => Interlocked.Add(ref _first, change);

    /// <summary>The most bytes the query held of its budget at once.</summary>
    internal long Peak => Atomic.Read(ref _peak);

    // What a plan keeps for this query alone (the layout of its key's tuples, its long texts numbered once for every lane),
    // dropped with the query: the first owner's in place, any other's in a list made for it.
    private object? _stateOwner;
    private object? _state;
    private System.Collections.Generic.List<(object Owner, object State)>? _moreStates;

    // The lock of the states, made at the first ask: a lock on the query's memory itself was one any holder of it could take.
    private Lock? _stateGate;

    /// <summary>
    /// What <paramref name="owner"/> keeps for this query, made by <paramref name="make"/> the first time it is asked for, the
    /// same for every lane after, and dropped with the query: a table keyed by the query would make a weak table's container
    /// a question, and its finalizer.
    /// </summary>
    internal T StateOf<T>(object owner, Func<object, QueryMemory, T> make)
        where T : class
    {
        Lock? gate = Volatile.Read(ref _stateGate);
        if (gate is null)
        {
            Lock fresh = new Lock();
            gate = Interlocked.CompareExchange(ref _stateGate, fresh, null) ?? fresh;
        }

        lock (gate)
        {
            if (ReferenceEquals(_stateOwner, owner))
            {
                return (T)_state!;
            }

            if (_moreStates is { } more)
            {
                foreach ((object kept, object state) in more)
                {
                    if (ReferenceEquals(kept, owner))
                    {
                        return (T)state;
                    }
                }
            }

            T made = make(owner, this);
            if (_stateOwner is null)
            {
                (_stateOwner, _state) = (owner, made);
            }
            else
            {
                (_moreStates ??= []).Add((owner, made));
            }

            return made;
        }
    }

    /// <summary>The ceiling of the query's budget, as it stands, or the process's when that is less.</summary>
    internal long Ceiling => _budget.LeastCeiling;

    /// <summary>
    /// What the query cuts its work in pieces by: the ceiling alone, as much of it as each of the others beside them. What it
    /// may take is the budget's to say, and no piece is refused for it.
    /// </summary>
    /// <remarks>
    /// Cut by the ceiling, 32 questions that shared 600 MiB each read their groups back by parts of 300 and through buffers of
    /// 64: refused, each part was read again in halves, down to what a 32nd held.
    /// </remarks>
    internal long Share => _budget.LeastShare;

    /// <summary>What is left of <see cref="Share"/> beside what the query holds: a sixteenth of it at the least.</summary>
    internal long Room
    {
        get
        {
            long share = Share;
            return Math.Max(share / 16, share - Held);
        }
    }

    /// <summary>
    /// What a batch of the query's result weighs at most: a sixteenth of its share, 64 KiB at the least. Its reader may keep it
    /// as long as it likes, and nothing then gives it back.
    /// </summary>
    internal long BatchBytes => Math.Max(1L << 16, Share / 16);

    /// <summary>The bytes its tables hold, as last measured: at most what it holds of its budget, which keeps room for their growth.</summary>
    internal long Measured => Atomic.Read(ref _measured);

    /// <summary>Reserves <paramref name="bytes"/> more; false, and nothing reserved, past the budget's ceiling or the process's.</summary>
    internal bool TryGrow(long bytes)
    {
        if (bytes <= 0)
        {
            return true;
        }

        if (InjectedRefusals.Refuse() || !_budget.TryReserve(bytes))
        {
            return false;
        }

        Raise(Atomic.Add(ref _held, bytes));
        return true;
    }

    /// <summary>
    /// <see cref="TryGrow"/> for a step that fails without <paramref name="bytes"/>: refused, they are taken past the ceiling
    /// while the query holds no more than its part of the eighth the budget keeps for the queries within their share
    /// (<see cref="QueryMemoryBudget.PartOfTheLastEighth"/>). A query of a thousand groups, 32 KiB held, failed on 4 KiB more
    /// beside one of a hundred thousand whose lanes had passed the ceiling.
    /// </summary>
    internal bool TryGrowNeeded(long bytes) => TryGrow(bytes) || TryGrowPart(bytes);

    /// <summary>The second half of <see cref="TryGrowNeeded"/>, for a step whose <see cref="TryGrow"/> was refused.</summary>
    internal bool TryGrowPart(long bytes)
    {
        if (Held + bytes > _budget.PartOfTheLastEighth || !_budget.Force(bytes))
        {
            return false;
        }

        Raise(Atomic.Add(ref _held, bytes));
        return true;
    }

    /// <summary>
    /// <see cref="TryGrow"/>, but false at once when the room is not there, or other work goes on by it (<see cref="TrySee"/>):
    /// no memory kept let go, nor a collection, to make it.
    /// </summary>
    internal bool TryGrowInRoom(long bytes)
    {
        if (!_budget.TrySee(bytes))
        {
            return false;
        }

        try
        {
            return TryGrow(bytes);
        }
        finally
        {
            _budget.Unsee(bytes);
        }
    }

    /// <summary>Whether the budget and the process's hold <paramref name="bytes"/> more now, whoever waits for them.</summary>
    internal bool HasRoom(long bytes) => _budget.HasRoom(bytes);

    /// <summary>
    /// Whether nothing waits for memory, and there is room for <paramref name="bytes"/> more that no other work goes on by: a
    /// piece of work goes on by it then, holding nothing ahead, until <see cref="Unsee"/> (<see cref="QueryMemoryBudget.TrySee"/>).
    /// </summary>
    internal bool TrySee(long bytes) => LineIsEmpty && _budget.TrySee(bytes);

    /// <summary><see cref="TrySee"/>, whatever waits for memory: for work that gives back more than it takes once it is done, which waits for no one.</summary>
    internal bool TrySeePastLine(long bytes) => _budget.TrySee(bytes);

    /// <summary>A piece of work is done with the room it went on by (<see cref="TrySee"/>).</summary>
    internal void Unsee(long bytes) => _budget.Unsee(bytes);

    /// <summary>
    /// What a query that writes its groups to the scratch goes down to: three quarters of its budget's ceiling; of its share
    /// of it, while other work waits for memory.
    /// </summary>
    internal long SpillsDownTo => (_budget.LineIsEmpty ? Ceiling : Share) / 4 * 3;

    /// <summary>
    /// What the query holds aside and can write to the scratch, a sort's rows gathered: written while a step of the query waits
    /// for memory, once the first of the line needs it. Null for nothing.
    /// </summary>
    internal Func<CancellationToken, ValueTask>? GivesWay { get; set; }

    /// <summary>Whether no work of a question goes on beside the piece that asks that would make room for <paramref name="bytes"/> more.</summary>
    internal bool NoneElseGoesOn(long bytes) => _budget.NoneGoesOn(bytes, asking: 1);

    /// <summary>Whether no other question holds memory under its budget nor the process's.</summary>
    internal bool IsAlone => _budget.ActiveQueries <= 1 && _budget.Root.ActiveQueries <= 1;

    /// <summary>
    /// Whether other questions share the budget that would not grant <paramref name="bytes"/> more, whose memory comes back in
    /// the line: a lane goes there rather than write its groups to the scratch.
    /// </summary>
    internal bool OthersShare(long bytes) => _budget.OthersShare(bytes, Held);

    /// <summary>Whether no work waits for memory under the query's budget nor the process's: work that comes joins the line otherwise.</summary>
    internal bool LineIsEmpty => _budget.LineIsEmpty;

    /// <summary>
    /// Waits for <paramref name="bytes"/> of its budget for <paramref name="step"/>, in the budget's line, the first question to begin first, and
    /// holds them once granted, as <see cref="TryGrow"/> would have: rather than fail on memory that the work holding it gives
    /// back as it goes. False, nothing held, once nothing under the budget goes on that would make the room, the step then the
    /// one that does; or, with <paramref name="gives"/>, when it is to give back what it holds to the first of the line.
    /// </summary>
    /// <exception cref="OperationCanceledException">The wait was cancelled; nothing is held.</exception>
    internal async ValueTask<bool> TurnAsync(long bytes, MemoryStep step, long gives, CancellationToken cancellationToken)
    {
        if (await _budget.TurnAsync(bytes, step, gives, cancellationToken).ConfigureAwait(false) is not { } grant)
        {
            return false;
        }

        Raise(Atomic.Add(ref _held, grant.TakeOver()));
        return true;
    }

    /// <summary>
    /// Reserves <paramref name="bytes"/> past the budget's ceiling; false, and nothing reserved, when the process cannot hold
    /// them: more of them for the <paramref name="first"/> of the line, once nothing else goes on (<see cref="QueryMemoryBudget.Force"/>).
    /// </summary>
    internal bool TryForce(long bytes, bool first = false)
    {
        if (!_budget.Force(bytes, first: first))
        {
            return false;
        }

        Raise(Atomic.Add(ref _held, bytes));
        return true;
    }

    /// <summary>
    /// Reserves <paramref name="bytes"/> for the one piece of work that goes on, which the process could hold were it not for what
    /// the others' readers have in hand (<see cref="QueryMemoryBudget.Pass"/>); false, and nothing reserved, otherwise.
    /// </summary>
    internal bool TryPass(long bytes)
    {
        if (!_budget.Pass(bytes, Held))
        {
            return false;
        }

        Raise(Atomic.Add(ref _held, bytes));
        return true;
    }

    /// <summary>
    /// The bytes, counted and measured, of what the query gives memory back by, a page it writes to the scratch from:
    /// <paramref name="most"/>, half as many while there is no room for them, down to <paramref name="least"/>, which are
    /// counted whatever the budget holds. It never waits for them: it would hold meanwhile all it is about to give back.
    /// </summary>
    internal long Tool(long most, long least)
    {
        while (most > least && !TryGrowInRoom(most))
        {
            most = Math.Max(least, most / 2);
        }

        if (most <= least)
        {
            most = least;
            Count(most);
        }

        Measure(most);
        return most;
    }

    /// <summary>
    /// Counts <paramref name="bytes"/> the query holds whatever its budget has left: what it gives memory back by, and what a
    /// piece of work goes on with to its end, whose room was there as it began and is there no more, the rest of the process
    /// having grown.
    /// </summary>
    internal void Count(long bytes)
    {
        _budget.Count(bytes);
        Raise(Atomic.Add(ref _held, bytes));
    }

    // What the query does now, in one word so that its share of the work that goes on is read and changed at once: 16 bits
    // each for the stretches it runs from end to end, its waits on something outside, its steps, and those of them that wait
    // for memory. Closed once its memory is given back.
    private const long RunOne = 1;
    private const long OutsideOne = 1L << 16;
    private const long StepOne = 1L << 32;
    private const long WaitOne = 1L << 48;
    private const long Closed = -1;
    private long _doing;

    /// <summary>
    /// The query's work that goes on, as its budget counts it (<see cref="QueryMemoryBudget.GoesOn"/>): each of its steps that
    /// does not wait for memory; or one, for a stretch it runs with no step under way. None while it waits on something
    /// outside, its reader or another question: what it waits for may itself wait for memory.
    /// </summary>
    private static int GoingOn(long doing)
    {
        if (doing == Closed || ((doing >> 16) & 0xFFFF) != 0)
        {
            return 0;
        }

        int steps = (int)((doing >> 32) & 0xFFFF);
        return steps > 0 ? steps - (int)((doing >> 48) & 0xFFFF) : (doing & 0xFFFF) != 0 ? 1 : 0;
    }

    private void Do(long change)
    {
        long doing = Atomic.Read(ref _doing);
        while (doing != Closed)
        {
            long seen = Atomic.CompareExchange(ref _doing, doing + change, doing);
            if (seen == doing)
            {
                _budget.GoesOn(GoingOn(doing + change) - GoingOn(doing));
                return;
            }

            doing = seen;
        }
    }

    /// <summary>A stretch the query runs until it ends or hands its reader a batch: its memory is given back at its end at the latest.</summary>
    internal Doing Runs() => new Doing(this, RunOne);

    /// <summary>The query waits on something outside, its reader or another question, until disposed.</summary>
    internal Doing Outside() => new Doing(this, OutsideOne);

    /// <summary>
    /// The stretch under way (<see cref="Runs"/>) goes on no more until disposed: it waits for a lane of the session's, which
    /// the pieces of other questions hold, and those may wait for memory.
    /// </summary>
    internal Doing Pauses() => new Doing(this, -RunOne);

    /// <summary>A piece of the query's work that may wait for memory (<see cref="MemoryStep"/>).</summary>
    internal MemoryStep Step() => new MemoryStep(this);

    internal void StepBegan() => Do(StepOne);

    internal void StepEnded() => Do(-StepOne);

    /// <summary>One more of the query's steps waits for memory, or one fewer.</summary>
    internal void StepWaits(int change) => Do(change * WaitOne);

    /// <summary>What a query does until disposed (<see cref="Runs"/>, <see cref="Outside"/>, <see cref="Pauses"/>); the default, nothing.</summary>
    internal readonly struct Doing : IDisposable
    {
        private readonly QueryMemory? _memory;
        private readonly long _what;

        internal Doing(QueryMemory memory, long what)
        {
            _memory = memory;
            _what = what;
            memory.Do(what);
        }

        public void Dispose() => _memory?.Do(-_what);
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
    /// Whether the budget would grant <paramref name="bytes"/> more now, without reserving them: a lane
    /// asks it before a batch, to turn to the core while its table can still be emptied into it. Past
    /// the budget's threshold, or while other work waits for memory, a query over its share is told no first.
    /// </summary>
    internal bool CanGrow(long bytes) => _budget.CanReserve(bytes, Held, yields: true);

    /// <summary>Reserves and measures the little that work goes on with to its end beside what it holds: past the budget rather than fail (<see cref="Count"/>).</summary>
    internal void HoldOn(long bytes)
    {
        if (!TryGrowNeeded(bytes) && !TryForce(bytes))
        {
            Count(bytes);
        }

        Measure(bytes);
    }

    /// <summary>
    /// Takes <paramref name="bytes"/> for a piece that cannot be made smaller, beside tables its question cannot write aside:
    /// at once when there is the room, in turn otherwise, and past the ceiling once nothing else goes on that would make it.
    /// The caller gives them back (<see cref="Shrink"/>).
    /// </summary>
    internal async ValueTask TakeInTurnAsync(long bytes, CancellationToken cancellationToken)
    {
        using MemoryStep step = Step();
        if (await step.HoldAsync(bytes, cancellationToken).ConfigureAwait(false))
        {
            step.Keep();
        }
        else
        {
            Count(bytes);
        }
    }

    /// <summary>Gives back <paramref name="bytes"/> <see cref="HoldOn"/> took for scratch the query let go: in the heap until a collection takes it.</summary>
    internal void LetGo(long bytes)
    {
        Shrink(bytes);
        Measure(-bytes);
    }

    /// <summary>
    /// Reserves <paramref name="bytes"/> past its budget's ceiling, a lane's overdraft before it turns to
    /// the core; past what the process may hold, the query fails instead.
    /// </summary>
    /// <exception cref="VortexMemoryException">The process cannot take the overdraft.</exception>
    internal void Force(long bytes)
    {
        if (!TryForce(bytes))
        {
            throw Exceeded("group by", -1, bytes);
        }
    }

    /// <summary>
    /// Gives back <paramref name="bytes"/> the query held, what it holds at most: past that, the bytes were given back
    /// already, and giving them back again would have the budget count less than the query holds.
    /// </summary>
    /// <remarks>
    /// The spill's parts were given back twice, their arrays as they were built and their reservation as they were read,
    /// and a core's small batches gave back bytes no one had reserved: the query's memory fell below zero in every spilled
    /// group by, to −1.8 MB under a process held to 8 GiB, and the budget counted that much less than the query held
    /// until it ended (2026-11-15). Both are fixed; what a step still gives back past what the query holds is counted
    /// (<see cref="OverdrawnBytes"/>) and told (<see cref="Overdrawn"/>), never given back.
    /// </remarks>
    internal void Shrink(long bytes)
    {
        long held = Atomic.Read(ref _held);
        while (true)
        {
            long given = Math.Min(bytes, Math.Max(0, held));
            long seen = Atomic.CompareExchange(ref _held, held - given, held);
            if (seen != held)
            {
                held = seen;
                continue;
            }

            if (given < bytes)
            {
                Atomic.Add(ref _overdrawn, bytes - given);
                Atomic.Add(ref s_overdrawn, bytes - given);
                Overdrawn?.Invoke(this, held, bytes);
            }

            if (given > 0)
            {
                _budget.Release(given);
            }

            return;
        }
    }

    // The bytes the queries of the process gave back past what they held, since it started; and this query's.
    private static long s_overdrawn;
    private long _overdrawn;

    /// <summary>The bytes this query gave back past what it held: zero, unless a step gives back twice.</summary>
    internal long Overdraft => Atomic.Read(ref _overdrawn);

    /// <summary>The bytes the queries of the process gave back past what they held, since it started: zero, unless a step gives back twice.</summary>
    internal static long OverdrawnBytes => Atomic.Read(ref s_overdrawn);

    /// <summary>
    /// What a tool is told of each time a query gives back more than it holds, the query's memory, the bytes it held and
    /// those it gave back; null, and nothing is.
    /// </summary>
    internal static Action<QueryMemory, long, long>? Overdrawn;

    /// <summary>Its tables hold <paramref name="delta"/> bytes more, or less: what they let go stays in the heap until a collection takes it.</summary>
    internal void Measure(long delta)
    {
        if (delta != 0)
        {
            Atomic.Add(ref _measured, delta);
            _budget.Measure(delta);
        }
    }

    /// <summary>Arrays of <paramref name="bytes"/> its tables replaced with larger ones: in the heap until a collection takes them.</summary>
    internal void Discard(long bytes)
    {
        if (bytes > 0)
        {
            _budget.Discard(bytes);
        }
    }

    /// <summary>
    /// Reserves and measures <paramref name="bytes"/> the query holds beside its groups for its whole run,
    /// which its lanes share: the long texts of a key's tuples (<see cref="TupleLayout"/>). Past the
    /// ceiling when the budget refuses them, as a table that grows within a batch: the lanes' next readings
    /// spill or turn to the core. Kept with the result until it is delivered.
    /// </summary>
    internal void HoldBeside(long bytes)
    {
        if (!TryGrow(bytes))
        {
            Force(bytes);
        }

        Measure(bytes);
        Atomic.Add(ref _beside, bytes);
    }

    /// <summary>
    /// Keeps <paramref name="bytes"/> of what the query holds and measures, the result it delivers, and
    /// what it holds beside its groups (<see cref="HoldBeside"/>), and gives back the rest.
    /// </summary>
    internal void Keep(long bytes)
    {
        // What it holds beside its groups stays, whether the bytes count it (what it holds) or not (a
        // result's own).
        long held = Held;
        long kept = Math.Max(bytes, Math.Min(held, bytes + Atomic.Read(ref _beside)));
        if (held > kept)
        {
            Shrink(held - kept);
        }

        Measure(kept - Measured);
    }

    /// <summary>Gives back everything the query holds.</summary>
    public void Dispose()
    {
        GiveBack();
        GC.SuppressFinalize(this);
    }

    ~QueryMemory() => GiveBack();

    private void GiveBack()
    {
        long held = Atomic.Exchange(ref _held, 0);
        if (held != 0)
        {
            _budget.Release(held);
        }

        long measured = Atomic.Exchange(ref _measured, 0);
        if (measured != 0)
        {
            _budget.Measure(-measured);
        }

        long doing = Atomic.Exchange(ref _doing, Closed);
        if (GoingOn(doing) is > 0 and int went)
        {
            _budget.GoesOn(-went);
        }

        // The blocks' account closed: a result's batches are the caller's from now on, counted nowhere.
        Volatile.Read(ref _account)?.Close();

        if (Interlocked.Exchange(ref _left, 1) == 0)
        {
            _budget.Leave();
        }
    }

    /// <summary>
    /// The exception a query fails with when <paramref name="what"/>, holding <paramref name="groups"/>
    /// groups (-1 when a table that grows does not tell), asks for <paramref name="asking"/> bytes its
    /// budget does not grant.
    /// </summary>
    /// <param name="what">The operator.</param>
    /// <param name="groups">The groups it holds, -1 when it does not tell.</param>
    /// <param name="asking">The bytes it asks for.</param>
    /// <param name="scratch">Whether the scratch refused them, its disk full, which no wait for memory would change.</param>
    internal VortexMemoryException Exceeded(string what, long groups, long asking, bool scratch = false)
    {
        QueryMemoryBudget.CountRefusal();
        QueryMemoryBudget process = QueryMemoryBudget.Process;
        string holds = groups >= 0
            ? string.Create(CultureInfo.InvariantCulture, $"holds {groups:N0} groups in {Held:N0} bytes")
            : string.Create(CultureInfo.InvariantCulture, $"holds {Held:N0} bytes");
        int active = _budget.ActiveQueries;
        string shared = active > 1
            ? string.Create(CultureInfo.InvariantCulture, $"; {active} queries share it, a share of {_budget.CeilingBytes / active:N0} each once it is seven eighths full")
            : string.Empty;
        return new VortexMemoryException(string.Create(
            CultureInfo.InvariantCulture,
            $"The {what} {holds} and asks for {asking:N0} more, past its memory budget of {_budget.CeilingBytes:N0} bytes, {_budget.ReservedBytes:N0} of which every query under it holds{shared}; the process leaves its queries {process.CeilingBytes:N0} bytes, the rest of its memory holding {process.RestText()}. Give its session a larger QueryMemoryBudget, group by fewer keys at once, or lower the degree of parallelism: each lane holds a table of the groups it meets.")) { Asked = scratch ? 0 : asking };
    }

    /// <summary>
    /// The exception a query fails with when <paramref name="what"/> asks for <paramref name="asking"/> bytes its budget grants
    /// and the heap has no room for, all that the process keeps given back (<see cref="QueryMemoryBudget.MakeRoom"/>).
    /// </summary>
    /// <param name="what">The operator.</param>
    /// <param name="asking">The bytes it asks for.</param>
    /// <param name="again">
    /// Whether the piece of work may start again. It then asks for the whole budget, for no count of bytes tells what the heap
    /// lacks: it goes on in smaller parts, or once nothing else goes on. Told the block's bytes, which the budget has, it would
    /// ask for the same block at once.
    /// </param>
    /// <param name="failure">The collector's.</param>
    internal VortexMemoryException HeapExceeded(string what, long asking, bool again, OutOfMemoryException failure)
    {
        QueryMemoryBudget.CountRefusal();
        return new VortexMemoryException(
            string.Create(
                CultureInfo.InvariantCulture,
                $"The {what} holds {Held:N0} bytes and asks for {asking:N0} more, which its memory budget of {_budget.CeilingBytes:N0} bytes grants and the process's heap has no room for: {QueryMemoryBudget.Process.ReservedBytes:N0} held by every query, the rest of its memory holding {QueryMemoryBudget.Process.RestText()}. Run it in a 64-bit process, give the heap a higher limit, or lower the degree of parallelism."),
            failure) { Asked = again ? Ceiling : 0 };
    }
}
