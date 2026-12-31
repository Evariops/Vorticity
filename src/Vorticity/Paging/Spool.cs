using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Buffers;
using Vorticity.Execution;

namespace Vorticity.Paging;

/// <summary>A page taken from a <see cref="Spool"/>, its taker's from then on; none once the spool is empty.</summary>
/// <param name="Page">The page.</param>
/// <param name="Used">The bytes its writer filled.</param>
internal readonly record struct SpooledPage(Block Page, int Used)
{
    /// <summary>Whether the spool was empty.</summary>
    internal bool IsNone => Page.IsEmpty;
}

/// <summary>
/// Pages set aside, read back in the order they came: the packets of a group by, a sorted run, results that wait for their
/// reader. They stay in memory while there is room for them. Each can go to disk by itself, which nobody but the engine
/// asks for, or sees.
/// </summary>
/// <remarks>
/// Any number of lanes add pages and take some. A page changes hands without a copy. When room is short, the last to come
/// goes first, being the last to be read.
/// </remarks>
internal sealed class Spool : MemoryHolder, IDisposable
{
    private const long None = -1;

    // The pages from the first still there to the next to come, by number: each at its number, modulo the length. The first of
    // all is far from zero: pages come back before it (PutBack).
    private Entry[] _entries = new Entry[4];
    private long _first = 1L << 40;
    private long _next = 1L << 40;

    // The pages in memory that can leave, linked from the last that came to the first.
    private long _newest = None;

    private long _used;

    // Completed as a page under way to the disk lands there, for a reader that waits for it.
    private TaskCompletionSource? _landed;

    /// <summary>An empty spool of <paramref name="work"/> (<see cref="Work.NewSpool"/>).</summary>
    internal Spool(Work work)
        : base(work)
    {
    }

    /// <summary>The pages there are to read.</summary>
    internal long Count
    {
        get
        {
            lock (Engine.Gate)
            {
                return _next - _first;
            }
        }
    }

    /// <summary>The bytes filled in the pages there are to read.</summary>
    internal long Used
    {
        get
        {
            lock (Engine.Gate)
            {
                return _used;
            }
        }
    }

    /// <summary>
    /// Sets <paramref name="page"/> aside, <paramref name="used"/> of its bytes filled: the spool's from now on, and no longer
    /// the step's.
    /// </summary>
    /// <remarks>
    /// A block smaller than a page goes as well: what one hardly filled is copied to, which then leaves no empty page behind.
    /// </remarks>
    /// <exception cref="ArgumentException">It is larger than a page, or a block of another work.</exception>
    internal void Add(in Step from, ref Block page, int used) => Add(in from, ref page, used, isFirst: false);

    /// <summary>
    /// <paramref name="page"/> comes back before all the others, <paramref name="used"/> of its bytes filled: what its reader
    /// had taken and did not read, set aside again for want of room.
    /// </summary>
    internal void PutBack(in Step from, ref Block page, int used) => Add(in from, ref page, used, isFirst: true);

    private void Add(in Step from, ref Block page, int used, bool isFirst)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(used);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(used, page.Length);
        Workspace giver = from.Space;
        if (page.Length > Work.PageBytes || giver.Work != Work)
        {
            throw new ArgumentException("A spool takes a page at most, of its own work.", nameof(page));
        }

        lock (Engine.Gate)
        {
            if (giver.TryGiveAway(page, out PageAddress address))
            {
                // Its reader never had it in memory.
                page = default;
                if (Ended)
                {
                    Work.File.Free(address);
                    return;
                }

                At(Place(used, isFirst)).Address = address;
                return;
            }

            byte[] bytes = giver.GivePage(page);
            page = default;
            if (Ended)
            {
                // Nobody will read it: laid out for another work's need while its own ended.
                Blocks.ReturnBytes(bytes);
                Engine.Release(Work, bytes.Length);
                return;
            }

            long number = Place(used, isFirst);
            At(number).Bytes = bytes;
            Link(number);
            giver.Gave(this, number);
        }
    }

    /// <summary>
    /// The next page, which <paramref name="to"/> owns from now on and finds in memory at its next step; none once the spool
    /// is empty.
    /// </summary>
    /// <remarks>
    /// It takes a step of <paramref name="to"/>'s, and so is called between two of them. An empty spool can fill again: who
    /// reads it knows when those who fill it are done. A page in memory goes by the disk when the memory has not its spare one
    /// any more (<see cref="MemoryCeiling.Spare"/>): it could be written until now, and could not once it is a state's.
    /// </remarks>
    internal async ValueTask<SpooledPage> TakeAsync(Workspace to, CancellationToken cancellationToken)
    {
        if (to.Work != Work)
        {
            throw new ArgumentException("A spool's pages go to a workspace of its own work.", nameof(to));
        }

        while (true)
        {
            Task landing;
            using (Step step = await to.StepAsync(cancellationToken))
            {
                if (TryTakeAsync(in step, out SpooledPage next) is not { } leaving)
                {
                    return next;
                }

                landing = leaving;
            }

            await LandedAsync(landing, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Waits for <paramref name="landing"/>, a page on its way to the disk (<see cref="TryTakeAsync"/>), when there is one.</summary>
    internal static ValueTask LandedAsync(Task? landing, CancellationToken cancellationToken) =>
        landing is null ? ValueTask.CompletedTask : HeldLane.AwaitAsync(new ValueTask(landing.WaitAsync(cancellationToken)));

    /// <summary>
    /// <see cref="TakeAsync"/> within a step of the taker's, which so knows of the page before anyone lays it out: the next
    /// page, none once the spool is empty, read back before its next step if it lies on disk
    /// (<see cref="Workspace.Away"/>). Or what completes once the page, on its way to the disk, lands there: it is asked for again then.
    /// </summary>
    internal Task? TryTakeAsync(in Step step, out SpooledPage page)
    {
        TaskCompletionSource? landing = Next(step.Space, out page, out LeavingPage leaving);
        return leaving.Bytes is null ? landing?.Task : Engine.WriteAsync(leaving);
    }

    /// <summary>Gives every page back, wherever it lies; one under way to the disk, once it lands.</summary>
    public void Dispose()
    {
        lock (Engine.Gate)
        {
            if (Ended)
            {
                return;
            }

            Engine.End(this);
            long released = 0;
            for (long number = _first; number < _next; number++)
            {
                ref Entry entry = ref At(number);
                if (entry.Leaving)
                {
                    continue;
                }

                if (entry.Bytes is { } bytes)
                {
                    Blocks.ReturnBytes(bytes);
                    released += bytes.Length;
                }
                else
                {
                    Work.File.Free(entry.Address);
                }

                entry = default;
            }

            _newest = None;
            Engine.Release(Work, released);
            Landed();
        }
    }

    /// <summary>
    /// Chooses pages to write, <paramref name="lack"/> bytes of them if there are as many, the last that came first; returns
    /// how many bytes they are. None whose room waits for another than <paramref name="asker"/>. Under the engine's lock.
    /// </summary>
    internal long Choose(MemoryHolder asker, long lack, ref List<LeavingPage>? leaving)
    {
        long chosen = 0;
        for (long number = _newest; number != None && chosen < lack;)
        {
            ref Entry entry = ref At(number);
            long older = entry.Older;
            if (entry.For is null || entry.For == asker)
            {
                Unlink(ref entry);
                entry.Leaving = true;
                leaving ??= [];
                leaving.Add(new LeavingPage(this, number, entry.Bytes!, entry.Used));
                chosen += entry.Bytes!.Length;
            }

            number = older;
        }

        return chosen;
    }

    /// <summary>Page <paramref name="number"/> is on disk at <paramref name="address"/>, or nowhere once its work ended; returns the bytes it held. Under the engine's lock.</summary>
    internal long Left(long number, PageAddress? address)
    {
        ref Entry entry = ref At(number);
        byte[] bytes = entry.Bytes!;
        entry.Bytes = null;
        entry.Leaving = false;
        if (!Ended && address is { } there)
        {
            entry.Address = there;
        }
        else if (address is { } nowhere)
        {
            Work.File.Free(nowhere);
        }

        Blocks.ReturnBytes(bytes);
        Landed();
        return bytes.Length;
    }

    /// <summary>Page <paramref name="number"/> could not be written, and stays; returns the bytes that go if the spool ended. Under the engine's lock.</summary>
    internal long Stays(long number)
    {
        ref Entry entry = ref At(number);
        entry.Leaving = false;
        long released = 0;
        if (Ended)
        {
            released = entry.Bytes!.Length;
            Blocks.ReturnBytes(entry.Bytes);
            entry = default;
        }
        else
        {
            Link(number);
        }

        Landed();
        return released;
    }

    /// <summary>The room of page <paramref name="number"/>, if it is still there, waits for <paramref name="giver"/>, or for nobody. Under the engine's lock.</summary>
    internal void Mark(long number, Workspace? giver)
    {
        if (!Ended && number >= _first)
        {
            At(number).For = giver;
        }
    }

    /// <summary>
    /// The next page goes to <paramref name="to"/>; or what tells that it landed, when it is on its way to the disk; or it is
    /// <paramref name="leaving"/>, for the caller to write.
    /// </summary>
    private TaskCompletionSource? Next(Workspace to, out SpooledPage taken, out LeavingPage leaving)
    {
        lock (Engine.Gate)
        {
            ObjectDisposedException.ThrowIf(Ended, this);
            taken = default;
            leaving = default;
            if (_first == _next)
            {
                return null;
            }

            ref Entry entry = ref At(_first);
            if (entry.Leaving)
            {
                return _landed ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            int used = entry.Used;
            if (entry.Bytes is not { } bytes)
            {
                taken = new SpooledPage(to.Receive(entry.Address, used), used);
            }
            else if (Engine.HasSpare(Work))
            {
                Unlink(ref entry);
                taken = new SpooledPage(to.Receive(bytes), used);
            }
            else
            {
                Unlink(ref entry);
                entry.Leaving = true;
                leaving = new LeavingPage(this, _first, bytes, used);
                Engine.Departs(leaving);
                return null;
            }

            entry = default;
            _first++;
            _used -= used;
            return null;
        }
    }

    private void Landed()
    {
        _landed?.TrySetResult();
        _landed = null;
    }

    private ref Entry At(long number) => ref _entries[number & (_entries.Length - 1)];

    /// <summary>The number of a page of <paramref name="used"/> bytes that comes after all the others, or before.</summary>
    private long Place(int used, bool isFirst)
    {
        if (_next - _first == _entries.Length)
        {
            Entry[] more = new Entry[_entries.Length * 2];
            for (long moved = _first; moved < _next; moved++)
            {
                more[moved & (more.Length - 1)] = At(moved);
            }

            _entries = more;
        }

        long number = isFirst ? --_first : _next++;
        ref Entry entry = ref At(number);
        entry = default;
        entry.Used = used;
        _used += used;
        return number;
    }

    /// <summary>Page <paramref name="number"/> can leave: linked at its rank, the first place but for one whose write failed.</summary>
    private void Link(long number)
    {
        long newer = None;
        long older = _newest;
        while (older > number)
        {
            newer = older;
            older = At(older).Older;
        }

        ref Entry entry = ref At(number);
        entry.Newer = newer;
        entry.Older = older;
        if (older != None)
        {
            At(older).Newer = number;
        }

        if (newer != None)
        {
            At(newer).Older = number;
        }
        else
        {
            _newest = number;
        }
    }

    private void Unlink(ref Entry entry)
    {
        if (entry.Older != None)
        {
            At(entry.Older).Newer = entry.Newer;
        }

        if (entry.Newer != None)
        {
            At(entry.Newer).Older = entry.Older;
        }
        else
        {
            _newest = entry.Older;
        }
    }

    /// <summary>A page set aside: in memory, on its way to the disk, or there.</summary>
    private struct Entry
    {
        /// <summary>Its bytes; null on disk.</summary>
        internal byte[]? Bytes;

        /// <summary>Where it lies on disk.</summary>
        internal PageAddress Address;

        /// <summary>Who gave it and has not taken another page since: nobody else writes it to have its room.</summary>
        internal Workspace? For;

        /// <summary>The bytes filled.</summary>
        internal int Used;

        /// <summary>Whether it is being written.</summary>
        internal bool Leaving;

        /// <summary>The page that came next, and the one before, among those that can leave.</summary>
        internal long Newer;
        internal long Older;
    }
}

/// <summary>A page the engine chose to write: whoever needs its room does.</summary>
/// <param name="Spool">Whose it is.</param>
/// <param name="Number">Its number there.</param>
/// <param name="Bytes">Its bytes, nobody's to touch until it lands.</param>
/// <param name="Used">The bytes filled.</param>
internal readonly record struct LeavingPage(Spool Spool, long Number, byte[] Bytes, int Used);
