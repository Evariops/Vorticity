using System.Threading;
using Vorticity.Execution;

namespace Vorticity.Paging;

/// <summary>
/// What holds memory of a <see cref="Paging.Work"/>: the state of a lane (<see cref="Workspace"/>), its decoded batch
/// (<see cref="Room"/>), pages set aside (<see cref="Spool"/>). Every byte rented has one holder.
/// </summary>
internal abstract class MemoryHolder
{
    /// <summary>A holder of <paramref name="work"/>'s memory.</summary>
    private protected MemoryHolder(Work work)
    {
        Work = work;
        _lane = HeldLane.Current;
    }

    private HeldLane? _lane;

    /// <summary>
    /// The lane that uses it, as far as anyone knows: while that computes, what it holds comes back sooner or later. Null for a
    /// flow that has none.
    /// </summary>
    internal HeldLane? Lane => Volatile.Read(ref _lane);

    /// <summary>The current flow uses it from here on.</summary>
    internal void Use() => Volatile.Write(ref _lane, HeldLane.Current);

    /// <summary>The work whose memory this is.</summary>
    internal Work Work { get; }

    /// <summary>The engine that lends it.</summary>
    internal MemoryEngine Engine => Work.Engine;

    /// <summary>
    /// The bytes it asks for beyond what it has, in whole pages: written by who holds it, read by the engine while it waits.
    /// </summary>
    internal long Wanted { get; set; }

    /// <summary>
    /// Whether its lane keeps something it can let go of when it is told that the memory will not have what it asks for: a
    /// state it reads, which it then lays out, rows it takes fewer of. It is told before those that could only do with less.
    /// </summary>
    internal bool Yields { get; set; }

    /// <summary>Whether it gave everything back. Under the engine's lock.</summary>
    internal bool Ended { get; set; }

    /// <summary>Its place in its work's list of its kind. Under the engine's lock.</summary>
    internal int Listed { get; set; }
}
