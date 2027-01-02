using Vorticity.Buffers;
using Vorticity.Execution;

namespace Vorticity.Writing;

/// <summary>
/// Whom the entries of a file's counts are counted for, every column's together: the file's writer, for a share of its memory
/// at most, and what is free of it.
/// </summary>
/// <remarks>
/// <para>
/// A writer is refused nothing, since its lanes cannot stop in the middle of a chunk, and nothing of the counts goes back
/// before the end of the object: a table of 60 columns, 20 of them texts of a thousand values, held 88 MB of entries under a
/// budget of 64 MiB, more than its rows, its inputs and its chunks together. Nobody needs the counts to answer: a column
/// refused here keeps none (<see cref="ColumnCountsBuilder"/>), and a question of it reads the rows.
/// </para>
/// <para>
/// The blocks are counted as they are taken, against what the memory is by then. What is free is what nobody holds, and what was
/// not lent either: taken of the room lent for the copies of the block under way, the entries had those go past the budget in
/// their place. A job reads and decodes ahead in half of its memory at most: with a budget its rows fit, there is always some free.
/// </para>
/// </remarks>
/// <param name="of">The writer's account.</param>
internal sealed class CountsAccount(MemoryAccount of) : MemoryAccount
{
    /// <summary>The share of the writer's memory the entries take at most: a quarter, as they take at most a quarter of the object's data.</summary>
    internal const int Share = 4;

    private long _held;

    /// <summary>What the entries hold.</summary>
    internal long Held => Atomic.Read(in _held);

    /// <inheritdoc/>
    internal override long Limit => of.Limit / Share;

    internal override bool TryTake(long bytes)
    {
        if (Atomic.Add(ref _held, bytes) <= Limit && of.HasFree(bytes) && of.TryTake(bytes))
        {
            return true;
        }

        Atomic.Add(ref _held, -bytes);
        return false;
    }

    internal override void Give(long bytes)
    {
        Atomic.Add(ref _held, -bytes);
        of.Give(bytes);
    }

    internal override VortexMemoryException Refused(long bytes) => of.Refused(bytes);

    internal override VortexMemoryException HeapRefused(long bytes) => of.HeapRefused(bytes);
}
