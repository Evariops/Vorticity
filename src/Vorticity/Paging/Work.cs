using System;
using System.Collections.Generic;

namespace Vorticity.Paging;

/// <summary>
/// A piece of work that takes memory: a query, a writer, a compaction. Everything it rents is one of its holders', and its
/// end gives everything back, whatever way it ends.
/// </summary>
/// <remarks>
/// The works share the memory by their age. Each is sure of an equal part of half of it; the rest goes to the oldest, which
/// ends soonest and gives everything back (<see cref="MemoryEngine"/>).
/// </remarks>
internal sealed class Work : IDisposable
{
    /// <summary>A work of <paramref name="engine"/> that begins now (<see cref="MemoryEngine.Begin"/>).</summary>
    internal Work(MemoryEngine engine, PageFileOptions options)
    {
        Engine = engine;
        File = new PageFile(options, engine.PageBytes);
    }

    /// <summary>The engine that lends the work its memory.</summary>
    internal MemoryEngine Engine { get; }

    /// <summary>The bytes of a page, the one size the primitive knows.</summary>
    internal int PageBytes => Engine.PageBytes;

    /// <summary>Where the work's pages go when they leave the memory.</summary>
    internal PageFile File { get; }

    /// <summary>Its rank among the works: the lower, the older.</summary>
    internal long Age { get; set; }

    /// <summary>The bytes the work holds, counted. Under the engine's lock, as all that follows.</summary>
    internal long Taken { get; set; }

    /// <summary>Whether the caller reads a batch of it: until it comes back for the next, none of the work's state is of use.</summary>
    internal bool IsAtCaller { get; set; }

    /// <summary>Whether the work gave everything back.</summary>
    internal bool Ended { get; set; }

    /// <summary>The states of its lanes.</summary>
    internal List<Workspace> Spaces { get; } = [];

    /// <summary>The pages it set aside.</summary>
    internal List<Spool> Spools { get; } = [];

    /// <summary>The batches its lanes decode.</summary>
    internal List<FixedSpace> FixedSpaces { get; } = [];

    /// <summary>
    /// A workspace for the state <paramref name="user"/> keeps from one batch to the next, which can go to disk if it must,
    /// with <paramref name="scratchBytes"/> of scratch at each step.
    /// </summary>
    internal Workspace Open(ISpillable user, int scratchBytes = 0) => Engine.Join(Spaces, new Workspace(this, user, scratchBytes));

    /// <summary>A place for the batches a lane decodes, one after the other, at an address that does not move.</summary>
    internal FixedSpace OpenFixed() => Engine.Join(FixedSpaces, new FixedSpace(this));

    /// <summary>A queue of pages set aside: a packet's, a sorted run's, results that wait to be read.</summary>
    internal Spool NewSpool() => Engine.Join(Spools, new Spool(this));

    /// <summary>
    /// The caller has a batch, until disposed: the work's state may go first when room is short. Said in one place, where the
    /// library hands a batch over.
    /// </summary>
    internal Visit AtCaller()
    {
        Engine.Visits(this, atCaller: true);
        return new Visit(this);
    }

    /// <summary>
    /// Gives everything back: what a lane's step, or another work's write, still holds goes as that ends. The lanes have
    /// stopped by then; one that waits for memory is told that the work ended.
    /// </summary>
    public void Dispose()
    {
        (Workspace[] spaces, FixedSpace[] rooms, Spool[] spools) = Engine.End(this);
        foreach (Workspace space in spaces)
        {
            space.Dispose();
        }

        foreach (FixedSpace room in rooms)
        {
            room.Dispose();
        }

        foreach (Spool spool in spools)
        {
            spool.Dispose();
        }

        File.Dispose();
    }

    /// <summary>The time a caller keeps a batch (<see cref="AtCaller"/>).</summary>
    internal readonly struct Visit : IDisposable
    {
        private readonly Work _work;

        /// <summary>The caller reads a batch of <paramref name="work"/>.</summary>
        internal Visit(Work work) => _work = work;

        /// <summary>The caller came back.</summary>
        public void Dispose() => _work.Engine.Visits(_work, atCaller: false);
    }
}
