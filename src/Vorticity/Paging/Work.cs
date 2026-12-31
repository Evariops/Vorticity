using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;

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
    // What the parts of the work keep once for all of it, by who keeps it (StateOf).
    private List<(object Owner, object State)>? _states;
    private Room? _own;

    // Where its pages go, once one does: most works write none.
    private readonly PageFileOptions _pages;
    private PageFile? _file;

    /// <summary>A work that begins now under <paramref name="ceiling"/> (<see cref="MemoryEngine.Begin(MemoryCeiling, PageFileOptions)"/>).</summary>
    internal Work(MemoryEngine engine, MemoryCeiling ceiling, PageFileOptions options)
    {
        Engine = engine;
        Ceiling = ceiling;
        PageBytes = engine.PageUnder(ceiling);
        _pages = options;
    }

    /// <summary>The engine that lends the work its memory.</summary>
    internal MemoryEngine Engine { get; }

    /// <summary>The nearest ceiling over it.</summary>
    internal MemoryCeiling Ceiling { get; }

    /// <summary>The most it may hold, alone: the least of the ceilings over it.</summary>
    internal long Limit => MemoryEngine.LeastLimit(Ceiling);

    /// <summary>The bytes of a page, the one size the primitive knows.</summary>
    internal int PageBytes { get; }

    /// <summary>Where the work's pages go when they leave the memory.</summary>
    internal PageFile File
    {
        get
        {
            if (Volatile.Read(ref _file) is not { } file)
            {
                file = new PageFile(_pages, PageBytes);
                file = Interlocked.CompareExchange(ref _file, file, null) ?? file;
            }

            return file;
        }
    }

    /// <summary>The bytes of its pages that went to disk.</summary>
    internal long WrittenBytes => Volatile.Read(ref _file)?.WrittenBytes ?? 0;

    /// <summary>Its rank among the works: the lower, the older.</summary>
    internal long Age { get; set; }

    /// <summary>The bytes the work holds, counted. Under the engine's lock, as all that follows.</summary>
    internal long Taken { get; set; }

    /// <summary>The most it held.</summary>
    internal long Peak { get; set; }

    /// <summary>Whether the caller reads a batch of it: until it comes back for the next, none of the work's state is of use.</summary>
    internal bool IsAtCaller { get; set; }

    /// <summary>
    /// Whether it reads no more, and only has what it holds to put together and hand over: it gives everything back soon, and
    /// goes before the others that grow (<see cref="MemoryEngine"/>).
    /// </summary>
    internal bool IsEnding { get; set; }

    /// <summary>Whether the work gave everything back.</summary>
    internal bool Ended { get; set; }

    /// <summary>The states of its lanes.</summary>
    internal List<Workspace> Spaces { get; } = [];

    /// <summary>The pages it set aside.</summary>
    internal List<Spool> Spools { get; } = [];

    /// <summary>What its lanes read, decode and hand over.</summary>
    internal List<Room> Rooms { get; } = [];

    /// <summary>
    /// The room of what the work holds for itself, no lane's: what its result is built in. It lasts as long as the work.
    /// </summary>
    internal Room Own
    {
        get
        {
            lock (Engine.Gate)
            {
                return _own ??= Engine.Join(Rooms, new Room(this) { IsKept = true });
            }
        }
    }

    /// <summary>What a batch had better keep to, in bytes (<see cref="MemoryEngine.BatchFor"/>).</summary>
    internal long BatchBytes => Engine.BatchFor(this);

    /// <summary>
    /// The bytes the work is sure of now, whatever the others hold: those of all the works leave half the memory free. What
    /// is kept from going to disk for a while keeps to it, so that no two works wait for one another.
    /// </summary>
    internal long Sure
    {
        get
        {
            lock (Engine.Gate)
            {
                return MemoryEngine.Guarantee(this);
            }
        }
    }

    /// <summary>Whether half of each ceiling over it is free, and nobody lacks room under any: what is faster with more memory may take some.</summary>
    internal bool HasPlenty
    {
        get
        {
            lock (Engine.Gate)
            {
                return MemoryEngine.HasPlenty(this);
            }
        }
    }

    /// <summary><paramref name="bytes"/>, rounded up to whole pages.</summary>
    internal long InPages(long bytes) => (bytes + PageBytes - 1) & -(long)PageBytes;

    /// <summary>
    /// A workspace for the state <paramref name="user"/> keeps from one batch to the next, which can go to disk if it must,
    /// with <paramref name="scratchBytes"/> of scratch at each step.
    /// </summary>
    internal Workspace Open(ISpillable user, int scratchBytes = 0) => Engine.Join(Spaces, new Workspace(this, user, scratchBytes));

    /// <summary>A workspace for what <paramref name="user"/> reads of queues of pages, which goes back to them if it must (<see cref="Workspace.TakesBack"/>).</summary>
    internal Workspace OpenReader(ISpillable user) => Engine.Join(Spaces, new Workspace(this, user, scratchBytes: 0) { TakesBack = true });

    /// <summary>A room for what a lane reads, decodes and hands over, which cannot go to disk.</summary>
    internal Room OpenRoom() => Engine.Join(Rooms, new Room(this));

    /// <summary>A queue of pages set aside: a packet's, a sorted run's, results that wait to be read.</summary>
    internal Spool NewSpool() => Engine.Join(Spools, new Spool(this));

    /// <summary>The state <paramref name="owner"/> keeps once for the whole work, made at the first call by <paramref name="make"/>.</summary>
    internal T StateOf<T>(object owner, Func<object, Work, T> make)
        where T : class
    {
        lock (Engine.Gate)
        {
            foreach ((object kept, object state) in CollectionsMarshal.AsSpan(_states ??= []))
            {
                if (ReferenceEquals(kept, owner))
                {
                    return (T)state;
                }
            }

            T made = make(owner, this);
            _states.Add((owner, made));
            return made;
        }
    }

    /// <summary>
    /// The lanes the work opens, of <paramref name="most"/>: as many as what it is sure of has <see cref="LanePages"/> pages for.
    /// Short of memory a lane more would wait for the others, and make them write; and what a lane holds may be a table that no
    /// page takes: four questions of four lanes each under 4 MiB in all had every page in such tables, and none got on.
    /// </summary>
    internal int Lanes(int most) => (int)Math.Clamp(Sure / ((long)LanePages * PageBytes), 1, Math.Max(1, most));

    /// <summary>
    /// Whether <paramref name="lanes"/> lanes of the work under way may have one more beside them: nobody lacks memory, and what
    /// the work is sure of is worth a table and a batch for each. A lane that waits for memory gives its core back, and is none
    /// to begin another on: four questions under 4 MiB in all each began four lanes so on four cores, and took 25 times as long.
    /// </summary>
    internal bool HasRoomForOneMore(int lanes) => !Engine.IsShort(this) && Sure / (lanes + 1) >= (long)LanePages * PageBytes;

    /// <summary>
    /// The pages a lane is worth: those of its table, which it lays out when it lacks more, the one it writes them in, and what
    /// it reads and decodes. A memory with room for fewer lanes runs fewer.
    /// </summary>
    internal const int LanePages = 8;

    /// <summary>
    /// The caller has a batch, until disposed: the work's state may go first when room is short. Said in one place, where the
    /// library hands a batch over.
    /// </summary>
    internal Visit AtCaller()
    {
        Engine.Visits(this, atCaller: true);
        return new Visit(this);
    }

    /// <summary>What <paramref name="what"/> of <paramref name="bytes"/> bytes fails with, when the memory will never have as many.</summary>
    internal VortexMemoryException TooMuch(string what, long bytes)
    {
        QueryMemoryBudget.CountRefusal();
        return new VortexMemoryException(string.Create(
            CultureInfo.InvariantCulture,
            $"A {what} asks for {bytes:N0} bytes at once, more than its memory budget has for it: {Limit:N0} bytes in all, of which this work holds {Taken:N0}. A budget of more bytes lets it through."));
    }

    /// <summary>
    /// Gives everything back: what a lane's step, or another work's write, still holds goes as that ends. The lanes have
    /// stopped by then; one that waits for memory is told that the work ended.
    /// </summary>
    public void Dispose()
    {
        (Workspace[] spaces, Room[] rooms, Spool[] spools) = Engine.End(this);
        foreach (Workspace space in spaces)
        {
            space.Dispose();
        }

        foreach (Room room in rooms)
        {
            room.Dispose();
        }

        foreach (Spool spool in spools)
        {
            spool.Dispose();
        }

        // Never made, none is from here on: a flow that still lays a state out writes nowhere.
        Interlocked.CompareExchange(ref _file, PageFile.Gone, null)?.Dispose();
    }

    /// <summary>The time a caller keeps a batch (<see cref="AtCaller"/>).</summary>
    internal readonly struct Visit : IDisposable
    {
        private readonly Work? _work;

        /// <summary>The caller reads a batch of <paramref name="work"/>.</summary>
        internal Visit(Work work) => _work = work;

        /// <summary>The caller came back.</summary>
        public void Dispose() => _work?.Engine.Visits(_work, atCaller: false);
    }
}

/// <summary>
/// Ends a work whose reader forgot to: the stream that hands its batches over holds one, and nothing the engine knows does. A
/// stream left without being disposed gives its memory back once it is collected.
/// </summary>
internal sealed class WorkOwner(Work work) : IDisposable
{
    /// <summary>The work.</summary>
    internal Work Work => work;

    /// <summary>Ends the work.</summary>
    public void Dispose()
    {
        work.Dispose();
        GC.SuppressFinalize(this);
    }

    ~WorkOwner() => work.Dispose();
}
