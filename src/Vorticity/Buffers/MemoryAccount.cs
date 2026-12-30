using System;
using System.Globalization;
using System.Threading;
using Vorticity.Execution;

namespace Vorticity.Buffers;

/// <summary>
/// Whom a block of the pool is counted for: a query, a piece of work under a budget that is not a query, or the memory the
/// process keeps for later. A block rented under an account takes its bytes there as it is rented (<see cref="Rent"/>), and
/// gives them back when its last holder returns it to the pool.
/// </summary>
/// <remarks>
/// <para>
/// Taking reserves the bytes in the account's budget and measures them, as a table's arrays are: the rest of the process is
/// read as the heap less what is measured, and a block reserved without being measured would count twice.
/// </para>
/// <para>
/// A block that can leave for a caller, a scan's or a result's batches, rents under an account that ends, its query's or its
/// work's: a caller that drops a batch without giving it back leaves its block to the collector, which gives nothing back to
/// any account. An account that ends gives back everything at its end and ignores what comes back after. The process's
/// account never ends, and only the blocks the library gives back itself, in a <c>finally</c> or at its own end, rent under
/// it.
/// </para>
/// </remarks>
internal abstract class MemoryAccount
{
    /// <summary>
    /// The memory the process keeps for later, its caches': reserved nowhere, it counts with the rest of the process once a
    /// full collection has read it, and is given back in the order the caches let go of it.
    /// </summary>
    internal static MemoryAccount Kept { get; } = new Uncounted("kept memory");

    /// <summary>
    /// The blocks a caller owns: the batches it asked to keep past the scan that made them (<c>RecordBatch.Owned</c>),
    /// counted nowhere, as a result's batches are once delivered.
    /// </summary>
    internal static MemoryAccount Caller { get; } = new Uncounted("caller's");

    /// <summary>
    /// The pool every account rents from, the process's one: reached through the accounts alone, so that no block leaves it
    /// without one, and here for what reads its state, the memory report and the tests.
    /// </summary>
    internal static BlockPool Pool { get; } = BlockPool.ForProcess();

    /// <summary>Takes <paramref name="bytes"/>, reserved and measured; false, and nothing taken, when the account refuses them.</summary>
    internal abstract bool TryTake(long bytes);

    /// <summary>
    /// <see cref="TryTake(long)"/> for a block of which <paramref name="reserved"/> bytes are counted under the account's
    /// budget already, a reserve's that the block takes over (<see cref="MemoryReserve.Take"/>): the account reserves the
    /// rest alone, and measures them all. And, with <paramref name="kept"/>, for a block the pool kept, parked or free in
    /// a slab alive (<see cref="BlockPool.Rent"/>): bytes the heap holds already, which the budgets of the account's work
    /// count as any others, and which the process's does not weigh against the rest of its memory, where they are
    /// (<see cref="QueryMemoryBudget.TryReserve"/>). An account that reserves nothing takes them as any others.
    /// </summary>
    internal virtual bool TryTake(long bytes, long reserved, bool kept) => TryTake(bytes);

    /// <summary>
    /// A block of <paramref name="bytes"/> taken came from what the pool kept, parked or free in a slab alive: memory the heap
    /// holds already, which an account that measures it tells the process's budget.
    /// </summary>
    internal virtual void Reused(long bytes)
    {
    }

    /// <summary>Gives back <paramref name="bytes"/> taken; nothing once the account has given back everything at its end.</summary>
    internal abstract void Give(long bytes);

    /// <summary><see cref="Give(long)"/> for a block of the pool, <paramref name="kept"/> when the pool keeps its bytes, parked or free in a slab alive.</summary>
    internal virtual void Give(long bytes, bool kept) => Give(bytes);

    /// <summary>The exception a rent of <paramref name="bytes"/> the account refused throws.</summary>
    internal abstract VortexMemoryException Refused(long bytes);

    /// <summary>
    /// A block of the library's pool of at least <paramref name="length"/> bytes aligned to <paramref name="alignment"/>, its
    /// bytes counted here until its last holder gives it back.
    /// </summary>
    /// <exception cref="VortexMemoryException">The account refuses the block's bytes.</exception>
    internal BlockOwner Rent(int length, int alignment) => Pool.Rent(this, length, alignment);

    /// <summary>An account that counts nothing: the memory the process keeps, and the rents not yet given theirs.</summary>
    private sealed class Uncounted(string name) : MemoryAccount
    {
        internal override bool TryTake(long bytes) => true;

        internal override void Give(long bytes)
        {
        }

        internal override VortexMemoryException Refused(long bytes) =>
            new VortexMemoryException(string.Create(CultureInfo.InvariantCulture, $"The {name} account refuses nothing, yet {bytes:N0} bytes were refused."));
    }
}

/// <summary>
/// The account of work under a budget that is not a query: the process's for the blocks the library gives back itself
/// (<see cref="QueryMemoryBudget.Account"/>), and, as a <see cref="WorkAccount"/>, a piece of work that ends.
/// </summary>
internal class BudgetAccount : MemoryAccount
{
    private readonly string _work;
    private readonly bool _refuses;

    /// <summary>
    /// The account of <paramref name="work"/>, which reserves in <paramref name="budget"/>. With <paramref name="refuses"/>, a
    /// block the process has no room for is refused, for work that lets go of what it holds and starts again; counted all the
    /// same otherwise, for work whose blocks are no more than a batch and what it reads ahead, which would fail without one.
    /// </summary>
    internal BudgetAccount(QueryMemoryBudget budget, string work, bool refuses)
    {
        Budget = budget;
        _work = work;
        _refuses = refuses;
    }

    /// <summary>The budget the account reserves in.</summary>
    internal QueryMemoryBudget Budget { get; }

    /// <summary>
    /// Reserves and measures <paramref name="bytes"/>; past the budget's ceiling, counted all the same, as a lane's growth in
    /// the middle of a batch is (<see cref="QueryMemoryBudget.Force"/>): a block is what the work needs to go on, and the work
    /// beside it that can wait, spill or turn to the core sees the room it took. Only the process past its limit refuses it,
    /// and only work that starts again.
    /// </summary>
    internal override bool TryTake(long bytes) => TryTake(bytes, 0, kept: false);

    /// <inheritdoc/>
    internal override bool TryTake(long bytes, long reserved, bool kept)
    {
        long rest = bytes - reserved;
        if (rest > 0 && (InjectedRefusals.Refuse() || (!Budget.TryReserve(rest, kept) && !Budget.Force(rest, kept, first: true))))
        {
            if ((_refuses || Budget.Hard) && !Budget.Past)
            {
                return false;
            }

            Budget.Count(rest);
        }

        Budget.Measure(bytes);
        if (Budget.Hard)
        {
            Budget.KeepPoolWithin();
        }

        return true;
    }

    internal override void Give(long bytes)
    {
        Budget.Release(bytes);
        Budget.Returned(bytes);
    }

    /// <summary>
    /// A block the pool kept, measured from now on: no longer the rest of the process's, which the budget read in the heap
    /// at the last full collection, as it reads the blocks the pool keeps. Counted there too, the blocks a job took back
    /// from the pool left it no room under a limit of 4 GiB, and a consolidation ran in two jobs (2026-11-16).
    /// </summary>
    internal override void Reused(long bytes)
    {
        if (Measures)
        {
            Budget.Root.Reuse(bytes);
        }
    }

    /// <summary>A block the pool keeps again, its bytes back with the rest of the process's.</summary>
    internal override void Give(long bytes, bool kept)
    {
        bool measured = Measures;
        Give(bytes);
        if (kept && measured)
        {
            Budget.Root.Reuse(-bytes);
        }
    }

    /// <summary>Whether the account measures what it takes now: a work's, until it ends.</summary>
    private protected virtual bool Measures => true;

    internal override VortexMemoryException Refused(long bytes)
    {
        QueryMemoryBudget.CountRefusal();
        QueryMemoryBudget process = QueryMemoryBudget.Process;
        return new VortexMemoryException(string.Create(
            CultureInfo.InvariantCulture,
            $"The {_work} asks for a block of {bytes:N0} bytes, which the process cannot take past its limit: its budget of {Budget.CeilingBytes:N0} bytes holds {Budget.ReservedBytes:N0}, and the process leaves its work {process.CeilingBytes:N0} bytes, the rest of its memory holding {process.RestText()}. The process's work holds {process.ReservedBytes:N0} bytes in all, and its pool keeps {Pool.ParkedBytes:N0} bytes parked and {Slabs.FreeBytes:N0} free in its slabs.")) { Asked = bytes };
    }
}

/// <summary>
/// The account of a piece of work that ends, a scan or a writer outside a query: what its blocks hold is given back at its end
/// (<see cref="Close"/>), whatever its holders still hold, and what comes back after is ignored. Nothing holding it, the
/// collector's finalizer gives back what a piece of work never closed held. A scan's enumerator, made once a scan, is its
/// own account, which spares the scan an object.
/// </summary>
internal class WorkAccount : BudgetAccount, IDisposable
{
    // What the work's blocks hold now; -1 once the account has given back everything.
    private long _held;

    /// <summary>The account of <paramref name="work"/>, which reserves in <paramref name="budget"/>, and <paramref name="refuses"/> the blocks it has no room for.</summary>
    internal WorkAccount(QueryMemoryBudget budget, string work, bool refuses = true)
        : base(budget, work, refuses)
    {
    }

    ~WorkAccount() => Close();

    /// <summary>The bytes the work's blocks hold now.</summary>
    internal long Held => Math.Max(0, Atomic.Read(ref _held));

    /// <summary>
    /// What the work reserves in before it takes, at the points where it can wait (<see cref="ReservingAccount"/>); null
    /// for a work that reserves nothing, any but a compaction job's writer.
    /// </summary>
    internal virtual MemoryReserve? Reserve => null;

    /// <inheritdoc/>
    private protected override bool Measures => Atomic.Read(ref _held) >= 0;

    internal override bool TryTake(long bytes) => TryTake(bytes, 0, kept: false);

    /// <inheritdoc/>
    internal override bool TryTake(long bytes, long reserved, bool kept)
    {
        long held = Atomic.Read(ref _held);
        if (held < 0)
        {
            // Ended: a block rented now is the caller's alone, counted nowhere, as a block given back after the end is.
            // What a reserve had counted for it goes back to the budget, which the block will not.
            if (reserved > 0)
            {
                Budget.Release(reserved);
            }

            return true;
        }

        if (!Take(bytes, reserved, kept))
        {
            return false;
        }

        // Taken once, then counted: another block taken or given meanwhile only moves the count it is added to. A take
        // given back and made again for each such move would hand a reserve's bytes to the budget and ask for them anew.
        while (true)
        {
            long seen = Atomic.CompareExchange(ref _held, held + bytes, held);
            if (seen == held)
            {
                return true;
            }

            held = seen;
            if (held < 0)
            {
                // Ended meanwhile: the block is the caller's alone.
                Return(bytes);
                return true;
            }
        }
    }

    internal override void Give(long bytes)
    {
        long held = Atomic.Read(ref _held);
        while (held >= 0)
        {
            long seen = Atomic.CompareExchange(ref _held, held - bytes, held);
            if (seen == held)
            {
                Return(bytes);
                return;
            }

            held = seen;
        }
    }

    /// <summary>Gives back everything the work's blocks hold: what comes back after is ignored.</summary>
    internal void Close()
    {
        long held = Atomic.Exchange(ref _held, -1);
        if (held > 0)
        {
            Return(held);
        }
    }

    /// <summary>Takes <paramref name="bytes"/> where the account counts them: its budget's, unless the work is a part of another's.</summary>
    private protected virtual bool Take(long bytes, long reserved, bool kept) => base.TryTake(bytes, reserved, kept);

    /// <summary>Gives back <paramref name="bytes"/> where <see cref="Take"/> took them.</summary>
    private protected virtual void Return(long bytes) => base.Give(bytes);

    /// <inheritdoc/>
    public void Dispose()
    {
        Close();
        GC.SuppressFinalize(this);
    }
}

/// <summary>
/// The account of a file a question writes aside, a run of its sort: a piece of the question's work, whose blocks are the
/// question's (<paramref name="question"/>), drawn first on what the question reserved for them. Counted with the jobs', as
/// any writer's are, they found that much less room once the question had waited for them.
/// </summary>
internal sealed class RunAccount(QueryMemoryBudget jobs, MemoryAccount question) : WorkAccount(jobs, "run")
{
    /// <summary>What its blocks held when it was last refused one; 0 for never.</summary>
    internal long HeldRefused { get; private set; }

    /// <inheritdoc/>
    private protected override bool Take(long bytes, long reserved, bool kept) => question.TryTake(bytes, reserved, kept);

    /// <inheritdoc/>
    private protected override void Return(long bytes) => question.Give(bytes);

    /// <inheritdoc/>
    internal override void Give(long bytes, bool kept) => Give(bytes);

    /// <inheritdoc/>
    internal override void Reused(long bytes) => question.Reused(bytes);

    internal override VortexMemoryException Refused(long bytes)
    {
        HeldRefused = Held;
        return question.Refused(bytes);
    }
}

/// <summary>
/// The account of a piece of work that reserves what it is about to hold where it can wait, a compaction job's writer: a
/// block it rents takes first from what was reserved (<see cref="MemoryReserve.Take"/>), bytes the budget counts already,
/// and asks the budget for the rest alone. The work reserves on the flow that drives it, before a copy whose size it
/// counted; what a lane of it takes past that is asked of the budget as any block is.
/// </summary>
/// <param name="budget">The budget the account reserves in.</param>
/// <param name="work">What the account is told by, in a refusal.</param>
/// <param name="reserve">What the work reserves in.</param>
/// <param name="refuses">Whether a block the process has no room for is refused; counted all the same otherwise.</param>
internal sealed class ReservingAccount(QueryMemoryBudget budget, string work, MemoryReserve reserve, bool refuses = true) : WorkAccount(budget, work, refuses)
{
    /// <summary>Whether the work waits for room in its budget's line, part of no other work that would make it: a writer's on its own.</summary>
    internal bool Alone { get; init; }

    /// <inheritdoc/>
    internal override MemoryReserve? Reserve => reserve;

    /// <inheritdoc/>
    internal override bool TryTake(long bytes, long reserved, bool kept)
    {
        long spare = reserve.Take(bytes - reserved);
        if (base.TryTake(bytes, reserved + spare, kept))
        {
            return true;
        }

        reserve.PutBack(spare);
        return false;
    }
}
