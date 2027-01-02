using System;
using System.Threading.Tasks;
using Vorticity.Buffers;

namespace Vorticity.Paging;

/// <summary>
/// The memory of a writer: a room of a work of its own, under the jobs' budget of its session, or of the work of the job it
/// writes for.
/// </summary>
/// <remarks>
/// What a writer holds goes to its file, never to the scratch: short of room, it lets what it has in the air land, writes the
/// rows it gathered in chunks shorter than it would, then waits. Its lanes cannot stop in the middle of a chunk, and are
/// refused nothing (<see cref="Room.Owing"/>): the flow that drives them has the room of what they copy lent before they start
/// (<see cref="Room.TryStock"/>), and starts nothing more while there is none.
/// </remarks>
internal sealed class WriterMemory : IDisposable
{
    /// <summary>The bytes from which rows, or chunks, that wait to be written are worth writing early, under a budget that holds sixteen times as many.</summary>
    private const long MostWorthWriting = 1L << 20;

    // The work of a writer on its own, which its caller has between two calls.
    private readonly WorkOwner? _owner;
    private Work.Visit _away;

    // The calls under way, one within the other.
    private int _calls;

    // What this is a part of, whose work it is.
    private readonly WriterMemory? _whole;

    /// <summary>The memory of a writer on its own in <paramref name="session"/>.</summary>
    internal WriterMemory(VortexSession session)
        : this(new WorkOwner(QueryMemoryBudget.JobsOf(session).Begin(session)))
    {
    }

    /// <summary>The memory of a writer that is part of <paramref name="work"/>.</summary>
    internal WriterMemory(Work work) => Room = work.OpenRoom();

    private WriterMemory(WorkOwner owner)
    {
        _owner = owner;
        Room = owner.Work.OpenRoom();
        _away = owner.Work.AtCaller();
    }

    private WriterMemory(WriterMemory whole)
    {
        _whole = whole;
        GiveBackAhead = whole.GiveBackAhead;
        Room = whole.Room.Work.OpenRoom();
    }

    /// <summary>The memory of a sink of no session: under the process's budget.</summary>
    internal static WriterMemory OfProcess()
    {
        QueryMemoryBudget process = QueryMemoryBudget.Process;
        return new WriterMemory(new WorkOwner(process.Engine.Begin(process.Ceiling)));
    }

    /// <summary>A room of the same work, given back apart: a writer's, whose sink outlives it, or that of an object of several.</summary>
    internal WriterMemory Part() => new WriterMemory(this);

    /// <summary>The room.</summary>
    internal Room Room { get; }

    /// <summary>What the writer's blocks are counted in, its builders' and its lanes'.</summary>
    internal MemoryAccount Account => Room.Owing;

    /// <summary>Has the job the writer is part of give back what it started ahead of it, on the flow that drives both; null for a writer on its own.</summary>
    internal Func<ValueTask>? GiveBackAhead { get; init; }

    /// <summary>The bytes from which rows, or chunks, that wait to be written are worth writing early (<see cref="Lacks"/>).</summary>
    internal long WorthWriting => Math.Min(MostWorthWriting, Room.Work.Limit / 16);

    /// <summary>
    /// Whether what holds <paramref name="bytes"/> of rows had better write them than gather more: they are worth it, and there
    /// is no room for as many again, which the buffers the rows lie in take as they grow, or the copy that writes them.
    /// </summary>
    internal bool Lacks(long bytes) => bytes >= WorthWriting && !Room.HasRoomFor(bytes);

    /// <summary>Whether there is room for as much again as is worth writing early, and nobody lacks any: what is kept idle for the next rows may stay.</summary>
    internal bool HasRoom => Room.Work.Engine.HasRoomFor(Room.Work, WorthWriting);

    /// <summary>Has <paramref name="bytes"/> lent for a copy of that size, if there is room for them now: how many were, for <see cref="Room.Unstock"/> once it is taken.</summary>
    internal long Raise(long bytes) => bytes > 0 && Room.TryStock(bytes) ? bytes : 0;

    /// <summary>What <see cref="Raise"/> lent and no block took goes back.</summary>
    internal void Close(long raised)
    {
        if (raised > 0)
        {
            Room.Unstock(raised);
        }
    }

    /// <summary>A call of the writer begins: until it ends (<see cref="IsAtCaller"/>), it gives memory back with nothing from outside.</summary>
    internal void GoesOn()
    {
        if (_whole is not null)
        {
            _whole.GoesOn();
        }
        else if (_calls++ == 0)
        {
            _away.Dispose();
            _away = default;
        }
    }

    /// <summary>A call of the writer ends: it has nothing to do until its caller calls again.</summary>
    internal void IsAtCaller()
    {
        if (_whole is not null)
        {
            _whole.IsAtCaller();
        }
        else if (--_calls == 0)
        {
            _away = _owner?.Work.AtCaller() ?? default;
        }
    }

    /// <summary>Gives everything back, and ends the work of a writer on its own.</summary>
    public void Dispose()
    {
        _away.Dispose();
        _away = default;
        Room.Dispose();
        _owner?.Dispose();
    }
}
