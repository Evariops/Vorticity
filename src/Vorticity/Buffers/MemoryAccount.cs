using System;
using System.Globalization;

namespace Vorticity.Buffers;

/// <summary>
/// Whom a block of the pool is counted for: a lane that reads or decodes (<see cref="Paging.Room"/>), the process, which keeps
/// it for later, or a caller. A block rented under an account takes its bytes there as it is rented (<see cref="Rent"/>), and
/// gives them back when its last holder returns it to the pool.
/// </summary>
/// <remarks>
/// A block that can leave for a caller, a scan's or a result's batches, rents under an account that ends, its room's: a caller
/// that drops a batch without giving it back leaves its block to the collector, which gives nothing back to any account. A
/// room that ends gives back everything, and ignores what comes back after. What no room counts is part of the rest of the
/// process, which the heap tells (<see cref="ProcessHeap"/>), and which lowers the ceiling of the work.
/// </remarks>
internal abstract class MemoryAccount
{
    /// <summary>
    /// The memory the process keeps for later, its caches', and what the library takes for a moment outside any work: it counts
    /// with the rest of the process, and is given back in the order the caches let go of it.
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

    /// <summary>The bytes the memory it counts in has in all, now; <see cref="long.MaxValue"/> for an account of none.</summary>
    internal virtual long Limit => long.MaxValue;

    /// <summary>Whether its memory has <paramref name="bytes"/> free, beyond what was lent ahead for other blocks; always for an account of none.</summary>
    internal virtual bool HasFree(long bytes) => true;

    /// <summary>Takes <paramref name="bytes"/>; false, and nothing taken, when the account refuses them.</summary>
    internal abstract bool TryTake(long bytes);

    /// <summary>
    /// <see cref="TryTake"/> for what its lane can do without, a sort's keys that a comparison would replace: a refusal leaves
    /// nothing to wait for behind it.
    /// </summary>
    internal virtual bool TrySpare(long bytes) => TryTake(bytes);

    /// <summary>Gives back <paramref name="bytes"/> taken; nothing once the account has given back everything at its end.</summary>
    internal abstract void Give(long bytes);

    /// <summary>The exception a rent of <paramref name="bytes"/> the account refused throws.</summary>
    internal abstract VortexMemoryException Refused(long bytes);

    /// <summary>
    /// The exception a rent throws of <paramref name="bytes"/> the account had room for and the process's heap had not, once what the
    /// pools kept went: who rented does with less, or gives back what it holds, as after any refusal.
    /// </summary>
    internal virtual VortexMemoryException HeapRefused(long bytes) => Refused(bytes);

    /// <summary>
    /// A block of the library's pool of at least <paramref name="length"/> bytes aligned to <paramref name="alignment"/>, its
    /// bytes counted here until its last holder gives it back.
    /// </summary>
    /// <exception cref="VortexMemoryException">The account refuses the block's bytes.</exception>
    internal BlockOwner Rent(int length, int alignment) => Pool.Rent(this, length, alignment);

    /// <summary>
    /// The same account for what can be done without: every block is asked for by <see cref="TrySpare"/>, and refused where
    /// this one would go past its memory.
    /// </summary>
    internal MemoryAccount Spare() => new Sparing(this);

    /// <summary>What <see cref="Spare"/> gives.</summary>
    private sealed class Sparing(MemoryAccount of) : MemoryAccount
    {
        internal override long Limit => of.Limit;

        internal override bool HasFree(long bytes) => of.HasFree(bytes);

        internal override bool TryTake(long bytes) => of.TrySpare(bytes);

        internal override void Give(long bytes) => of.Give(bytes);

        internal override VortexMemoryException Refused(long bytes) => of.Refused(bytes);

        internal override VortexMemoryException HeapRefused(long bytes) => of.HeapRefused(bytes);
    }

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
