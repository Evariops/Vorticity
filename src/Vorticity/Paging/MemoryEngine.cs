using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Buffers;
using Vorticity.Execution;

namespace Vorticity.Paging;

/// <summary>
/// The one that decides: who gets memory, who waits, what goes to disk and when. A ceiling in bytes, never passed, shared by
/// the works that began (<see cref="Begin"/>).
/// </summary>
/// <remarks>
/// <para>
/// Nothing leaves the memory while there is room. When a request finds none, the engine answers it with the least that makes
/// room, and whoever asked carries it out, on its own flow: write pages that are set aside, the youngest works' first; lay
/// out in pages a state at rest, the largest of a younger work's, then its own; or wait, for a step or a write under way.
/// </para>
/// <para>
/// There is no clock, no thread and no guess. The engine wakes when a request comes, when a step, a write or a work ends, and
/// answers under one lock, without ever waiting itself. It always gets on: a step waits for nothing, so it ends; a write waits
/// for the disk alone; laying a state out waits for writes alone; everything else is at rest, and whoever needs the room can
/// lay it out. Who gives memory back goes before who asks, and keeps the room of each page it gives for the next one.
/// </para>
/// <para>
/// Each work is sure of an equal part of half the ceiling, and the rest goes to the oldest first. A state that would
/// pass half the ceiling is laid out in pages. The batches being decoded, which cannot go, keep to half of it together.
/// </para>
/// </remarks>
internal sealed class MemoryEngine
{
    /// <summary>The page under any memory of 256 MiB or more: 1 MiB, past which 16 lanes gain nothing, to take pages or to write them.</summary>
    internal const int LargestPage = 1 << 20;

    /// <summary>The least page, under 16 MiB of memory.</summary>
    internal const int SmallestPage = 64 << 10;

    /// <summary>The pages a memory is cut in, while they are neither too small nor too large.</summary>
    private const int PagesPerCeiling = 256;

    // The works, the oldest first; the ages they had.
    private readonly List<Work> _works = [];
    private long _ages;

    // Those whose caller does not read a batch: each is sure of its part.
    private int _active;

    // Who waits for an answer, in no order (First).
    private readonly List<Waiter> _line = [];
    private long _arrivals;
    private long _pass;

    // The flows that carry out an answer now, and will ask again.
    private int _moving;

    // Whether anyone waits or carries out an answer: read without the lock by every step's end.
    private int _busy;

    private long _taken;
    private long _fixed;

    // What is about to leave: pages being written, states being laid out.
    private long _leaving;
    private long _promised;

    private long _peak;
    private long _written;
    private long _laidOut;
    private long _waits;

    /// <summary>
    /// An engine that lends <paramref name="ceiling"/> bytes, by pages of a 256th of them, 64 KiB to 1 MiB. 4 MiB is the least
    /// a query gets on with, one lane of it, slowly.
    /// </summary>
    internal MemoryEngine(long ceiling)
        : this(ceiling, PageFor(ceiling))
    {
    }

    /// <summary>An engine of pages of <paramref name="pageBytes"/>, a power of two: for tests, whose memories are small.</summary>
    internal MemoryEngine(long ceiling, int pageBytes)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(ceiling, pageBytes);
        if (!BitOperations.IsPow2(pageBytes))
        {
            throw new ArgumentException("A page is a power of two of bytes.", nameof(pageBytes));
        }

        Ceiling = ceiling;
        PageBytes = pageBytes;
    }

    /// <summary>The bytes the works hold together at most.</summary>
    internal long Ceiling { get; }

    /// <summary>
    /// The bytes of a page, the one size there is: what a workspace takes at once, what goes to disk, what a batch holds. The
    /// lanes and the packets of a work follow from how many the ceiling has, never the other way round.
    /// </summary>
    internal int PageBytes { get; }

    /// <summary>The lock everything the engine reads to decide is under; never held across a wait.</summary>
    internal Lock Gate { get; } = new Lock();

    /// <summary>What the works hold, and what the engine had to do for it.</summary>
    internal MemoryEngineState State
    {
        get
        {
            lock (Gate)
            {
                return new MemoryEngineState(_works.Count, _taken, _peak, _line.Count, _written, _laidOut, _waits);
            }
        }
    }

    /// <summary>A work begins, the youngest: it takes nothing before its first step.</summary>
    /// <param name="pages">Where its pages go if they must leave; null for the default directory, in clear.</param>
    internal Work Begin(PageFileOptions? pages = null)
    {
        Work work = new Work(this, pages ?? new PageFileOptions());
        lock (Gate)
        {
            work.Age = ++_ages;
            _works.Add(work);
            _active++;
        }

        return work;
    }

    /// <summary><paramref name="bytes"/>, rounded up to whole pages.</summary>
    internal long InPages(long bytes) => (bytes + PageBytes - 1) & -(long)PageBytes;

    /// <summary><paramref name="holder"/> joins its work, in the list of its kind.</summary>
    internal T Join<T>(List<T> kind, T holder)
        where T : MemoryHolder
    {
        lock (Gate)
        {
            ObjectDisposedException.ThrowIf(holder.Work.Ended, holder.Work);
            holder.Listed = kind.Count;
            kind.Add(holder);
        }

        return holder;
    }

    /// <summary>The caller of <paramref name="work"/> reads a batch, or comes back.</summary>
    internal void Visits(Work work, bool atCaller)
    {
        lock (Gate)
        {
            if (work.IsAtCaller == atCaller || work.Ended)
            {
                return;
            }

            work.IsAtCaller = atCaller;
            _active += atCaller ? -1 : 1;
            Serve();
        }
    }

    /// <summary>
    /// Takes <paramref name="bytes"/> for a step of <paramref name="space"/>, if they are free and nobody waits: what is free
    /// then belongs to who does.
    /// </summary>
    internal bool TryTake(Workspace space, long bytes)
    {
        if (Volatile.Read(ref _busy) != 0 && !space.IsGiving)
        {
            return false;
        }

        lock (Gate)
        {
            if (_taken + bytes > Ceiling || (!space.IsGiving && (_busy != 0 || space.Present + space.Credit + bytes > Ceiling / 2)))
            {
                return false;
            }

            Take(space.Work, bytes);
            return true;
        }
    }

    /// <summary>
    /// Waits for what <paramref name="holder"/> asks for (<see cref="MemoryHolder.Wanted"/>), making room for it if it is told
    /// to. Granted when it returns, a workspace held; false for more than the memory can ever give it.
    /// </summary>
    /// <param name="holder">A workspace at rest, or a lane's batch.</param>
    /// <param name="laysOut">Whether the caller lays the workspace out, and so holds it already.</param>
    /// <param name="cancellationToken">Ends the wait; never a layout of another work's state, which goes to its end.</param>
    internal async ValueTask<bool> TurnAsync(MemoryHolder holder, bool laysOut, CancellationToken cancellationToken)
    {
        while (true)
        {
            Waiter waiter = Ask(holder, laysOut);
            Answer answer;
            CancellationTokenRegistration cancellation = cancellationToken.UnsafeRegister(static (state, token) => ((Waiter)state!).Cancel(token), waiter);
            await using (cancellation.ConfigureAwait(false))
            {
                answer = await HeldLane.AwaitAsync(new ValueTask<Answer>(waiter.Task)).ConfigureAwait(false);
            }

            switch (answer.Kind)
            {
                case AnswerKind.Granted:
                    return true;

                case AnswerKind.TooMuch:
                    return false;

                case AnswerKind.Write:
                    if (await WriteAsync(waiter, answer.Pages!).ConfigureAwait(false))
                    {
                        return true;
                    }

                    break;

                case AnswerKind.LayOut:
                    try
                    {
                        await answer.Space!.LayOutAsync(answer.Promised, answer.Space == holder ? cancellationToken : CancellationToken.None).ConfigureAwait(false);
                    }
                    finally
                    {
                        Done(waiter);
                    }

                    break;

                default:
                    throw new ObjectDisposedException(holder.GetType().FullName, "The work ended while a lane of it waited for memory.");
            }
        }
    }

    /// <summary>A step of <paramref name="work"/> ended, and gives back <paramref name="unused"/> bytes: whoever waits may be served.</summary>
    internal void StepEnded(Work work, long unused)
    {
        if (unused != 0 || Volatile.Read(ref _busy) != 0)
        {
            Release(work, unused);
        }
    }

    /// <summary>The owner of a state goes on, or is done, with a layout nobody asked it for: one that a failure stopped halfway.</summary>
    internal void GoesOn(bool begins)
    {
        lock (Gate)
        {
            _moving += begins ? 1 : -1;
            Count();
            Serve();
        }
    }

    /// <summary>A state of <paramref name="work"/> was laid out, or could not be, which was counted on for <paramref name="promised"/> bytes.</summary>
    internal void LaidOut(Work work, long promised, long unused)
    {
        lock (Gate)
        {
            _promised -= promised;
            Release(work, unused);
        }
    }

    /// <summary><paramref name="bytes"/> of <paramref name="work"/>'s memory are free.</summary>
    internal void Release(Work work, long bytes)
    {
        lock (Gate)
        {
            _taken -= bytes;
            work.Taken -= bytes;
            Serve();
        }
    }

    /// <summary><paramref name="bytes"/> of the place of a lane's batches are free.</summary>
    internal void Release(FixedSpace space, long bytes)
    {
        lock (Gate)
        {
            _fixed -= bytes;
            Release(space.Work, bytes);
        }
    }

    /// <summary>Whether <paramref name="space"/> holds more than its part while others wait: it gives its place back between two batches then.</summary>
    internal bool OutgrowsPart(FixedSpace space)
    {
        if (Volatile.Read(ref _busy) == 0)
        {
            return false;
        }

        lock (Gate)
        {
            return space.Capacity > Part(space, Guarantee());
        }
    }

    /// <summary>Whether <paramref name="space"/>, which got less than a page while memory was short, would get more now that nobody waits.</summary>
    internal bool HasMoreFor(FixedSpace space)
    {
        lock (Gate)
        {
            long needs = space.Needs(Part(space, Guarantee()));
            return _busy == 0 && needs > space.Capacity && _fixed - space.Capacity + needs <= Ceiling / 2 && _taken - space.Capacity + needs <= Ceiling;
        }
    }

    /// <summary>The page <paramref name="space"/> gave is anyone's to write from now on.</summary>
    internal void Forget(Workspace space)
    {
        lock (Gate)
        {
            space.ForgetGiven();
        }
    }

    /// <summary><paramref name="space"/>, which its caller holds for good, leaves its work.</summary>
    internal void End(Workspace space)
    {
        lock (Gate)
        {
            space.ForgetGiven();
            Leave(space.Work.Spaces, space);
        }
    }

    /// <summary><paramref name="space"/> leaves its work.</summary>
    internal void End(FixedSpace space)
    {
        lock (Gate)
        {
            if (!space.Ended)
            {
                Leave(space.Work.FixedSpaces, space);
            }
        }
    }

    /// <summary><paramref name="spool"/> leaves its work.</summary>
    internal void End(Spool spool)
    {
        lock (Gate)
        {
            Leave(spool.Work.Spools, spool);
        }
    }

    /// <summary><paramref name="work"/> ends: it opens nothing more, and what it had open is returned, to be disposed.</summary>
    internal (Workspace[] Spaces, FixedSpace[] Rooms, Spool[] Spools) End(Work work)
    {
        lock (Gate)
        {
            if (!work.Ended)
            {
                work.Ended = true;
                _works.Remove(work);
                _active -= work.IsAtCaller ? 0 : 1;
                Serve();
            }

            return ([.. work.Spaces], [.. work.FixedSpaces], [.. work.Spools]);
        }
    }

    private static int PageFor(long ceiling) =>
        (int)Math.Clamp((long)BitOperations.RoundUpToPowerOf2((ulong)Math.Max(ceiling / PagesPerCeiling, 0) + 1) / 2, SmallestPage, LargestPage);

    /// <summary>What each work is sure of: an equal part of half the ceiling, those whose caller reads a batch aside.</summary>
    private long Guarantee() => Ceiling / 2 / Math.Max(1, _active);

    /// <summary>A lane's part of what its work is sure of, a power of two: it never waits for the work's other lanes.</summary>
    private static long Part(FixedSpace space, long guarantee)
    {
        long part = guarantee / Math.Max(1, space.Work.FixedSpaces.Count);
        return part <= 1 ? 1 : 1L << BitOperations.Log2((ulong)part);
    }

    private void Take(Work work, long bytes)
    {
        _taken += bytes;
        work.Taken += bytes;
        _peak = Math.Max(_peak, _taken);
        Debug.Assert(_taken <= Ceiling, "The memory passed its ceiling.");
    }

    /// <summary>A holder leaves its work, in the list of its kind; one that waits is told.</summary>
    private void Leave<T>(List<T> kind, T holder)
        where T : MemoryHolder
    {
        T last = kind[^1];
        last.Listed = holder.Listed;
        kind[last.Listed] = last;
        kind.RemoveAt(kind.Count - 1);
        holder.Ended = true;

        for (int at = _line.Count - 1; at >= 0; at--)
        {
            if (_line[at].Holder == holder)
            {
                Reply(_line[at], new Answer(AnswerKind.Ended));
            }
        }
    }

    /// <summary>Joins the line, and serves it: the answer may be there when this returns.</summary>
    private Waiter Ask(MemoryHolder holder, bool laysOut)
    {
        lock (Gate)
        {
            // A state being laid out is held by who asks: disposed meanwhile, it ends with the layout.
            ObjectDisposedException.ThrowIf(holder.Ended, holder);
            Waiter waiter = new Waiter(this, holder, laysOut, gives: laysOut || holder is Workspace { IsOwed: true }, _arrivals++);
            _waits++;
            _line.Add(waiter);
            _moving -= laysOut ? 1 : 0;

            // Seen by a step that ends from here on, before the engine looks which steps are under way.
            Count();
            Serve();
            return waiter;
        }
    }

    /// <summary>A wait is cancelled, unless it was answered already: the answer is then carried out first.</summary>
    private void Cancel(Waiter waiter, CancellationToken cancellationToken)
    {
        lock (Gate)
        {
            if (_line.Remove(waiter))
            {
                _moving += waiter.LaysOut ? 1 : 0;
                Count();
                waiter.TrySetCanceled(cancellationToken);
                Serve();
            }
        }
    }

    /// <summary>What <paramref name="waiter"/> was told to do is done, or failed.</summary>
    private void Done(Waiter waiter)
    {
        lock (Gate)
        {
            _moving -= waiter.LaysOut ? 0 : 1;
            Count();
            Serve();
        }
    }

    private void Count() => Interlocked.Exchange(ref _busy, _line.Count + _moving);

    /// <summary>
    /// Answers <paramref name="waiter"/>, which leaves the line. A flow that lays a state out moves for as long as it does not
    /// wait; any other, for as long as it carries out what it is told.
    /// </summary>
    private void Reply(Waiter waiter, Answer answer)
    {
        _line.Remove(waiter);
        _moving += waiter.LaysOut || answer.Kind is AnswerKind.Write or AnswerKind.LayOut ? 1 : 0;
        Count();
        waiter.TrySetResult(answer);
    }

    /// <summary>
    /// Writes the pages the engine chose, whose room then goes to whoever is first, but for a workspace that gives pages back:
    /// it takes the room of its own at once. True when it did, and has what it asked for.
    /// </summary>
    private async ValueTask<bool> WriteAsync(Waiter waiter, List<LeavingPage> pages)
    {
        List<PageAddress?> written = new List<PageAddress?>(pages.Count);
        bool granted = false;
        try
        {
            foreach (LeavingPage page in pages)
            {
                written.Add(await page.Spool.Work.File.WriteAsync(page.Bytes.AsMemory(0, page.Used)).ConfigureAwait(false));
            }
        }
        finally
        {
            lock (Gate)
            {
                for (int at = 0; at < pages.Count; at++)
                {
                    LeavingPage page = pages[at];
                    bool isWritten = at < written.Count;
                    long left = isWritten ? page.Spool.Left(page.Number, written[at]) : page.Spool.Stays(page.Number);
                    _written += isWritten && written[at] is not null ? 1 : 0;
                    _leaving -= page.Bytes.Length;
                    _taken -= left;
                    page.Spool.Work.Taken -= left;
                }

                granted = written.Count == pages.Count && waiter.Gives && TryGrantGiver(waiter);
                Done(waiter);
            }
        }

        return granted;
    }

    /// <summary>The room of the page a workspace gave comes back to it.</summary>
    private bool TryGrantGiver(Waiter waiter)
    {
        Workspace space = (Workspace)waiter.Holder;
        long bytes = space.Wanted;
        if (space.Ended || space.Away != 0 || _taken + bytes > Ceiling || !(waiter.LaysOut || space.TryHold()))
        {
            return false;
        }

        Take(space.Work, bytes);
        space.Grant(bytes);
        return true;
    }

    /// <summary>Answers everyone who can be, in order (<see cref="First"/>), without ever waiting. Under the lock.</summary>
    private void Serve()
    {
        while (_line.Count > 0)
        {
            long guarantee = Guarantee();
            _pass++;
            Verdict verdict = Verdict.Passed;
            while (verdict == Verdict.Passed && First(guarantee) is { } waiter)
            {
                waiter.Pass = _pass;
                verdict = Try(waiter, guarantee);
            }

            if (verdict != Verdict.Answered)
            {
                return;
            }
        }
    }

    /// <summary>
    /// Who comes first, of those this pass has not seen: who needs nothing any more, its state laid out while it waited; who
    /// gives memory back; then the works below what they are sure of, then the oldest, then the first to come.
    /// </summary>
    private Waiter? First(long guarantee)
    {
        Waiter? first = null;
        (int Kind, long Age, long Arrival) rank = default;
        foreach (Waiter waiter in CollectionsMarshal.AsSpan(_line))
        {
            if (waiter.Pass == _pass)
            {
                continue;
            }

            MemoryHolder holder = waiter.Holder;
            long wanted = holder.Wanted + (holder is Workspace space ? space.Away : 0);
            int kind = wanted == 0 && holder is Workspace ? 0 : waiter.Gives ? 1 : holder.Work.Taken + wanted <= guarantee ? 2 : 3;
            (int Kind, long Age, long Arrival) own = (kind, holder.Work.Age, waiter.Arrival);
            if (first is null || own.CompareTo(rank) < 0)
            {
                first = waiter;
                rank = own;
            }
        }

        return first;
    }

    /// <summary>
    /// Answers <paramref name="waiter"/> if it can be. If it cannot, whoever comes after waits too, so that what is given back
    /// meets who is first; unless it waits for what its own kind will give back, which holds up nobody else.
    /// </summary>
    private Verdict Try(Waiter waiter, long guarantee)
    {
        MemoryHolder holder = waiter.Holder;
        Workspace? space = holder as Workspace;
        if (holder is FixedSpace room)
        {
            room.Wanted = room.Needs(Part(room, guarantee));
            if (room.Wanted > Ceiling / 2)
            {
                return Tell(waiter, new Answer(AnswerKind.TooMuch));
            }

            if (_fixed + room.Wanted > Ceiling / 2)
            {
                // Other lanes give back what passes their part as their batches end.
                return Verdict.Passed;
            }
        }
        else if (!waiter.LaysOut)
        {
            if (!space!.IsAtRest)
            {
                // Someone lays it out, and tells the engine at the end.
                return Verdict.Passed;
            }

            // A state that would pass half the ceiling is laid out first, and grows again from an empty one.
            long whole = space.Present + space.Credit + space.Away + space.Wanted;
            if (space.Wanted > 0 && !waiter.Gives && ((whole > Ceiling / 2 && space.CanGive) || (whole > Ceiling && space.HasMore)))
            {
                return TryLayOut(waiter, space) ? Verdict.Answered : Verdict.Passed;
            }

            if (space.Away + space.Wanted > Ceiling || (whole > Ceiling && !waiter.Gives))
            {
                return Tell(waiter, new Answer(AnswerKind.TooMuch));
            }
        }

        long need = holder.Wanted + (space is null || waiter.LaysOut ? 0 : space.Away);
        if (_taken + need <= Ceiling)
        {
            return Grant(waiter, need);
        }

        long lack = _taken + need - Ceiling - _leaving - (waiter.Gives ? 0 : _promised);
        if (lack <= 0)
        {
            // What is on its way will do.
            return Verdict.Waits;
        }

        List<LeavingPage>? pages = null;
        long leaving = Choose(holder, lack, ref pages);
        if (leaving > 0)
        {
            _leaving += leaving;
            return Tell(waiter, new Answer(AnswerKind.Write, Pages: pages));
        }

        return waiter.Gives ? TryLastResort(waiter) : TryStates(waiter, space, need, guarantee);
    }

    /// <summary>The memory is there: <paramref name="waiter"/> gets it.</summary>
    private Verdict Grant(Waiter waiter, long bytes)
    {
        if (waiter.Holder is FixedSpace room)
        {
            _fixed += bytes;
            Take(room.Work, bytes);
            room.Grant(bytes);
        }
        else if (waiter.Holder is Workspace space)
        {
            if (!waiter.LaysOut && !space.TryHold())
            {
                return Verdict.Passed;
            }

            Take(space.Work, bytes);
            space.Grant(bytes);
        }

        return Tell(waiter, new Answer(AnswerKind.Granted));
    }

    /// <summary>
    /// Chooses pages set aside to write, for <paramref name="lack"/> bytes: the youngest works' first, the asker's own last.
    /// </summary>
    private long Choose(MemoryHolder asker, long lack, ref List<LeavingPage>? pages)
    {
        long chosen = 0;
        for (int at = _works.Count - 1; at >= 0 && chosen < lack; at--)
        {
            if (_works[at] != asker.Work)
            {
                chosen += ChooseOf(_works[at], asker, lack - chosen, ref pages);
            }
        }

        return chosen < lack ? chosen + ChooseOf(asker.Work, asker, lack - chosen, ref pages) : chosen;
    }

    private static long ChooseOf(Work work, MemoryHolder asker, long lack, ref List<LeavingPage>? pages)
    {
        long chosen = 0;
        for (int at = work.Spools.Count - 1; at >= 0 && chosen < lack; at--)
        {
            chosen += work.Spools[at].Choose(asker, lack - chosen, ref pages);
        }

        return chosen;
    }

    /// <summary>
    /// No page is set aside any more: a state at rest goes. The largest of a younger work that holds more than it is sure of,
    /// or whose caller reads a batch; then the asker's; then its other lanes'. An asker below what it is sure of looks at the
    /// older works too.
    /// </summary>
    private Verdict TryStates(Waiter waiter, Workspace? space, long need, long guarantee)
    {
        Work own = waiter.Holder.Work;
        bool isDue = own.Taken + need <= guarantee;
        bool isHeld = false;
        for (int at = _works.Count - 1; at >= 0; at--)
        {
            Work work = _works[at];
            if (work != own && (isDue || work.Age > own.Age) && (work.Taken > guarantee || work.IsAtCaller) && TryLayOutLargest(waiter, work, ref isHeld))
            {
                return Verdict.Answered;
            }
        }

        if (isHeld)
        {
            // They all work: the end of a step will do.
            return Verdict.Waits;
        }

        if (space is { CanGive: true })
        {
            return TryLayOut(waiter, space) ? Verdict.Answered : Verdict.Passed;
        }

        return TryLayOutLargest(waiter, own, ref isHeld) ? Verdict.Answered : isHeld ? Verdict.Waits : TryLastResort(waiter);
    }

    /// <summary>
    /// Nothing gives enough to be worth it. While anything moves, a step, a write, a layout, its end may do. When nothing
    /// does, any state that holds more than its last layout left goes, whoever's it is; and if there is none, whoever comes
    /// after is served with what is free: it moves then, and gives back.
    /// </summary>
    private Verdict TryLastResort(Waiter waiter)
    {
        if (_moving > 0)
        {
            return Verdict.Waits;
        }

        Workspace? largest = null;
        for (int at = _works.Count - 1; at >= 0; at--)
        {
            foreach (Workspace space in CollectionsMarshal.AsSpan(_works[at].Spaces))
            {
                if (!space.IsAtRest)
                {
                    if (!space.IsGiving)
                    {
                        return Verdict.Waits;
                    }
                }
                else if (space.HasMore && space.Present > (largest?.Present ?? 0))
                {
                    largest = space;
                }
            }
        }

        return largest is not null && TryLayOut(waiter, largest) ? Verdict.Answered : Verdict.Passed;
    }

    /// <summary>Tells <paramref name="waiter"/> to lay out the largest state of <paramref name="work"/> at rest, if one gives enough; <paramref name="isHeld"/> if a step holds one that does.</summary>
    private bool TryLayOutLargest(Waiter waiter, Work work, ref bool isHeld)
    {
        while (true)
        {
            Workspace? largest = null;
            foreach (Workspace space in CollectionsMarshal.AsSpan(work.Spaces))
            {
                if (!space.CanGive)
                {
                    continue;
                }

                if (!space.IsAtRest)
                {
                    isHeld = true;
                }
                else if (largest is null || space.Present > largest.Present)
                {
                    largest = space;
                }
            }

            if (largest is null)
            {
                return false;
            }

            if (TryLayOut(waiter, largest))
            {
                return true;
            }
        }
    }

    /// <summary>Tells <paramref name="waiter"/> to lay <paramref name="space"/> out in pages; false when a step took hold of it meanwhile.</summary>
    private bool TryLayOut(Waiter waiter, Workspace space)
    {
        if (!space.TryHold())
        {
            return false;
        }

        _laidOut++;
        long promised = space.Promise;
        _promised += promised;
        Reply(waiter, new Answer(AnswerKind.LayOut, Space: space, Promised: promised));
        return true;
    }

    private Verdict Tell(Waiter waiter, Answer answer)
    {
        Reply(waiter, answer);
        return Verdict.Answered;
    }

    /// <summary>What came of a waiter's turn: answered; passed over, those after it served all the same; or first, and waiting.</summary>
    private enum Verdict
    {
        Answered,
        Passed,
        Waits,
    }

    /// <summary>What the engine answers.</summary>
    private enum AnswerKind
    {
        /// <summary>The memory is there, counted, and the workspace held.</summary>
        Granted,

        /// <summary>The memory will never have that much.</summary>
        TooMuch,

        /// <summary>Write these pages, then ask again.</summary>
        Write,

        /// <summary>Lay this state out in pages, then ask again.</summary>
        LayOut,

        /// <summary>What asked was disposed.</summary>
        Ended,
    }

    /// <summary>An answer, and what it is about.</summary>
    private readonly record struct Answer(AnswerKind Kind, List<LeavingPage>? Pages = null, Workspace? Space = null, long Promised = 0);

    /// <summary>A request in the line.</summary>
    private sealed class Waiter : TaskCompletionSource<Answer>
    {
        private readonly MemoryEngine _engine;

        internal Waiter(MemoryEngine engine, MemoryHolder holder, bool laysOut, bool gives, long arrival)
            : base(TaskCreationOptions.RunContinuationsAsynchronously)
        {
            _engine = engine;
            Holder = holder;
            LaysOut = laysOut;
            Gives = gives;
            Arrival = arrival;
        }

        /// <summary>Who asks.</summary>
        internal MemoryHolder Holder { get; }

        /// <summary>Whether it lays the workspace out, and so holds it.</summary>
        internal bool LaysOut { get; }

        /// <summary>Whether it asks in order to give more back: first in the line.</summary>
        internal bool Gives { get; }

        /// <summary>Its rank among those that came.</summary>
        internal long Arrival { get; }

        /// <summary>The last pass over the line that saw it.</summary>
        internal long Pass { get; set; }

        /// <summary>The wait is cancelled.</summary>
        internal void Cancel(CancellationToken cancellationToken) => _engine.Cancel(this, cancellationToken);
    }
}

/// <summary>What a <see cref="MemoryEngine"/> has done so far.</summary>
/// <param name="Works">The works that have not ended.</param>
/// <param name="Taken">The bytes they hold.</param>
/// <param name="Peak">The most they held at once.</param>
/// <param name="Waiting">The requests that wait.</param>
/// <param name="Written">The pages that went to disk.</param>
/// <param name="LaidOut">The states laid out in pages for want of room.</param>
/// <param name="Waits">The requests that did not find their memory at once.</param>
internal readonly record struct MemoryEngineState(int Works, long Taken, long Peak, int Waiting, long Written, long LaidOut, long Waits);
