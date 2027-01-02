using System;
using System.Threading;
using Vorticity.Execution;

namespace Vorticity.Paging;

/// <summary>
/// A number of bytes that is never passed, by all the works under it together. Ceilings make a tree: a session's budget is
/// under the process's, and a request needs room under each, from its work's own up to the first one.
/// </summary>
/// <remarks>
/// What it counts is read and written under the lock of its tree's one engine (<see cref="MemoryEngine.Gate"/>), but for
/// <see cref="IsBusy"/>, which every step's end looks at, and <see cref="Taken"/>, which the measure of the heap does.
/// </remarks>
internal class MemoryCeiling
{
    private readonly long _limit;
    private long _taken;
    private int _busy;

    /// <summary>A ceiling of <paramref name="limit"/> bytes, under <paramref name="parent"/>'s; the first of its tree without one.</summary>
    internal MemoryCeiling(long limit, MemoryCeiling? parent = null)
    {
        _limit = limit;
        Parent = parent;
    }

    /// <summary>The ceiling this one is under; null for the first of the tree.</summary>
    internal MemoryCeiling? Parent { get; }

    /// <summary>The bytes the works under it hold at most. It may move, for the process's: what else fills the heap lowers it.</summary>
    internal virtual long Limit => _limit;

    /// <summary>
    /// Whether <see cref="Limit"/> may fall under what is held: the process's, by what else fills its memory. A budget the host set
    /// does not, and nothing passes it.
    /// </summary>
    internal virtual bool Falls => false;

    /// <summary>The bytes the works under it hold.</summary>
    internal long Taken
    {
        get => Atomic.Read(in _taken);
        set => Atomic.Write(ref _taken, value);
    }

    /// <summary>The most they held at once.</summary>
    internal long Peak { get; set; }

    /// <summary>Of <see cref="Taken"/>, what cannot go to disk (<see cref="Room"/>).</summary>
    internal long Fixed { get; set; }

    /// <summary>The bytes of the pages being written, about to be free.</summary>
    internal long Leaving { get; set; }

    /// <summary>The bytes the states being laid out will give back.</summary>
    internal long Promised { get; set; }

    /// <summary>
    /// The flows that make room under it and do not wait: laying a state out, writing pages, dropping what was read ahead. Their
    /// end may do for who waits under it; what moves under another ceiling alone brings nothing back here.
    /// </summary>
    internal int Moving { get; set; }

    /// <summary>Whether anything is on its way out under it.</summary>
    internal bool IsMoving => Moving > 0 || Leaving > 0;

    /// <summary>
    /// The page that nobody takes but who lays a state out: without it, states that all begin to at once would each wait for
    /// the first page of the others. The largest of the works' that began under it.
    /// </summary>
    internal long Spare { get; set; }

    /// <summary>The works that began under it and did not end, those whose caller reads a batch among them. Under the engine's lock.</summary>
    internal int Works { get; set; }

    /// <summary>The works under it whose caller does not read a batch: each is sure of its part.</summary>
    internal int Active { get; set; }

    /// <summary>The last pass over the line in which who is first under it waits: whoever comes after waits too.</summary>
    internal long HeldPass { get; set; }

    /// <summary>Whether anyone lacks room under it, waiting or making some: what is free is theirs. Read without the lock.</summary>
    internal bool IsBusy => Volatile.Read(ref _busy) != 0;

    /// <summary>Whether <paramref name="bytes"/> more fit under it, those of a state being laid out (<see cref="Spare"/>) or not.</summary>
    internal bool HasRoom(long bytes, bool laysOut) => Lack(bytes, laysOut) <= 0;

    /// <summary>What <paramref name="bytes"/> more lack to fit under it; none or less when they do.</summary>
    internal long Lack(long bytes, bool laysOut) => Taken + bytes + (laysOut ? 0 : Spare) - Limit;

    /// <summary>Counts bytes taken, or given back when they are negative, under it and those above: under the engine's lock.</summary>
    /// <param name="taken">What the works hold more.</param>
    /// <param name="isFixed">Of those, what cannot go to disk.</param>
    /// <param name="promised">What the states being laid out will give back more.</param>
    /// <param name="leaving">What the pages being written will.</param>
    /// <param name="moving">The flows more that make room (<see cref="Moving"/>).</param>
    internal void Count(long taken = 0, long isFixed = 0, long promised = 0, long leaving = 0, int moving = 0)
    {
        for (MemoryCeiling? ceiling = this; ceiling is not null; ceiling = ceiling.Parent)
        {
            ceiling.Taken += taken;
            ceiling.Peak = Math.Max(ceiling.Peak, ceiling.Taken);
            ceiling.Fixed += isFixed;
            ceiling.Promised += promised;
            ceiling.Leaving += leaving;
            ceiling.Moving += moving;
        }
    }

    /// <summary>Whether this ceiling is <paramref name="other"/>, or under it.</summary>
    internal bool IsUnder(MemoryCeiling other)
    {
        for (MemoryCeiling? ceiling = this; ceiling is not null; ceiling = ceiling.Parent)
        {
            if (ceiling == other)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Makes room without anyone's memory going to disk, for <paramref name="bytes"/>: what is kept for later is given to the
    /// heap, garbage is collected. Outside the lock, by who lacks room under it, before asking the engine.
    /// </summary>
    internal virtual void Relieve(long bytes)
    {
    }

    /// <summary>Someone lacks room under it, or no longer does.</summary>
    internal void Lacks(int change) => Interlocked.Add(ref _busy, change);
}
