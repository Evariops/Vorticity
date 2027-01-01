using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Buffers;
using Vorticity.Execution;

namespace Vorticity.Paging;

/// <summary>
/// The one that decides: who gets memory, who waits, what goes to disk and when. Ceilings in bytes, never passed, shared by
/// the works that began under them (<see cref="Begin(MemoryCeiling, PageFileOptions)"/>).
/// </summary>
/// <remarks>
/// <para>
/// Nothing leaves the memory while there is room. When a request finds none, the engine takes back what is left of the pages
/// of those at rest, less than one each; then it answers with the least that makes room, and whoever asked carries it out, on
/// its own flow: write pages that are set aside, the youngest works' first; lay out in pages a state at rest, the largest of
/// a younger work's, then of its own; or wait, for a step or a write under way.
/// </para>
/// <para>
/// There is no clock, no thread and no guess. The engine wakes when a request comes, when a step, a write or a work ends, and
/// answers under one lock, without ever waiting itself. It always gets on: a step waits for nothing, so it ends; a write waits
/// for the disk alone; laying a state out waits for writes alone, a page being kept free for it to begin with; everything else
/// is at rest, and whoever needs the room can lay it out. Who gives memory back goes before who asks, and keeps the room of
/// each page it gives for the next one.
/// </para>
/// <para>
/// Each work is sure of an equal part of half its ceiling, and the rest goes to the oldest first. A state that would
/// pass half the ceiling is laid out in pages. What cannot go, the batches being decoded or read, keeps to half of it
/// together; when nobody is left to give any back, it may take more, all but the few pages a state begins with.
/// </para>
/// <para>
/// Ceilings are under one another (<see cref="MemoryCeiling"/>): a request has its room when it has it under each. The
/// nearest to its work that lacks some decides, and only the works under that one make room, or wait for it.
/// </para>
/// </remarks>
internal sealed class MemoryEngine
{
    /// <summary>The page under any memory of 256 MiB or more: 1 MiB, past which 16 lanes gain nothing, to take pages or to write them.</summary>
    internal const int LargestPage = 1 << 20;

    /// <summary>The least page, under 16 MiB of memory.</summary>
    internal const int SmallestPage = 64 << 10;

    /// <summary>The pages that what cannot go to disk leaves to the states in any case: an empty one begins again with them.</summary>
    private const int StatePages = 4;

    /// <summary>The pages a memory is cut in, while they are neither too small nor too large.</summary>
    private const int PagesPerCeiling = 256;

    // The works, the oldest first; the ages they had.
    private readonly List<Work> _works = [];
    private long _ages;

    // Who waits for an answer, in no order (First).
    private readonly List<Waiter> _line = [];

    // Those that had a state laid out for what they lack, while they carry out an answer: they ask again.
    private readonly List<Waiter> _clearing = [];
    private long _arrivals;
    private long _pass;

    // Whether the line is being served; and whether memory came back meanwhile, for one more pass over it.
    private bool _isServing;
    private bool _isMore;

    // The page of every work, when a test sets it; otherwise each has its own ceiling's.
    private readonly int _pageBytes;

    private long _written;
    private long _laidOut;
    private long _waits;

    /// <summary>
    /// An engine that lends <paramref name="ceiling"/> bytes, by pages of a 256th of them, 64 KiB to 1 MiB. 4 MiB is the least
    /// a query gets on with, one lane of it, slowly.
    /// </summary>
    internal MemoryEngine(long ceiling)
        : this(new MemoryCeiling(ceiling))
    {
    }

    /// <summary>An engine of pages of <paramref name="pageBytes"/>, a power of two: for tests, whose memories are small.</summary>
    internal MemoryEngine(long ceiling, int pageBytes)
        : this(new MemoryCeiling(ceiling))
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(ceiling, pageBytes);
        if (!BitOperations.IsPow2(pageBytes))
        {
            throw new ArgumentException("A page is a power of two of bytes.", nameof(pageBytes));
        }

        _pageBytes = pageBytes;
    }

    /// <summary>The engine of the tree of ceilings <paramref name="top"/> is the first of.</summary>
    internal MemoryEngine(MemoryCeiling top) => Top = top;

    /// <summary>The ceiling all the others are under.</summary>
    internal MemoryCeiling Top { get; }

    /// <summary>The bytes the works hold together at most.</summary>
    internal long Ceiling => Top.Limit;

    /// <summary>The page of a work under the first ceiling (<see cref="PageUnder"/>).</summary>
    internal int PageBytes => PageUnder(Top);

    /// <summary>The lock everything the engine reads to decide is under; never held across a wait.</summary>
    internal Lock Gate { get; } = new Lock();

    /// <summary>What the works hold, and what the engine had to do for it.</summary>
    internal MemoryEngineState State
    {
        get
        {
            lock (Gate)
            {
                return new MemoryEngineState(_works.Count, Top.Taken, Top.Peak, _line.Count, _written, _laidOut, _waits);
            }
        }
    }

    /// <summary>
    /// The bytes of a page under <paramref name="ceiling"/>, the one size a work has: what a workspace takes at once, what
    /// goes to disk, what a batch holds. The lanes and the packets of a work follow from how many its ceiling has, never the
    /// other way round.
    /// </summary>
    internal int PageUnder(MemoryCeiling ceiling)
    {
        if (_pageBytes != 0)
        {
            return _pageBytes;
        }

        long pages = LeastLimit(ceiling) / PagesPerCeiling;
        return (int)Math.Clamp((long)BitOperations.RoundUpToPowerOf2((ulong)Math.Max(pages, 0) + 1) / 2, SmallestPage, LargestPage);
    }

    /// <summary>A work begins under the first ceiling (<see cref="Begin(MemoryCeiling, PageFileOptions)"/>).</summary>
    internal Work Begin(PageFileOptions? pages = null) => Begin(Top, pages);

    /// <summary>A work begins under <paramref name="ceiling"/>, the youngest: it takes nothing before its first step.</summary>
    /// <param name="ceiling">One of this engine's tree.</param>
    /// <param name="pages">Where its pages go if they must leave; null for the default directory, in clear.</param>
    internal Work Begin(MemoryCeiling ceiling, PageFileOptions? pages = null)
    {
        Work work = new Work(this, ceiling, pages ?? new PageFileOptions());
        lock (Gate)
        {
            work.Age = ++_ages;
            _works.Add(work);
            Activate(work, 1);
            Begins(work, 1);
        }

        return work;
    }

    /// <summary>The least any ceiling from <paramref name="ceiling"/> up lets it have.</summary>
    internal static long LeastLimit(MemoryCeiling ceiling)
    {
        long least = ceiling.Limit;
        for (MemoryCeiling? above = ceiling.Parent; above is not null; above = above.Parent)
        {
            least = Math.Min(least, above.Limit);
        }

        return least;
    }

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
            Activate(work, atCaller ? -1 : 1);
            Serve();
        }
    }

    /// <summary>
    /// Takes <paramref name="bytes"/> for a step of <paramref name="space"/>, if they are free and nobody waits: what is free
    /// then belongs to who does. A layout goes first, and takes the page kept for it, but for what it can do without
    /// (<paramref name="isNeeded"/>).
    /// </summary>
    internal bool TryTake(Workspace space, long bytes, bool isNeeded)
    {
        Work work = space.Work;
        bool laysOut = space.IsGiving && isNeeded;
        if (!laysOut && InjectedRefusals.Refuse())
        {
            return false;
        }

        // Whether anyone waits is asked under the lock alone: outside it, who asks and is answered at once seems to.
        lock (Gate)
        {
            if (!HasRoom(work, bytes, laysOut) || (!laysOut && (IsBusy(work) || space.Present + space.Credit + bytes > work.Limit / 2 || IsHeldBack(space, bytes))))
            {
                return false;
            }

            Take(work, bytes);
            return true;
        }
    }

    /// <summary>
    /// Takes <paramref name="bytes"/> for <paramref name="room"/>, if they are free, nobody waits, and what cannot go keeps to
    /// its half. A room that ended counts nothing.
    /// </summary>
    internal bool TryTake(Room room, long bytes)
    {
        Work work = room.Work;
        if (InjectedRefusals.Refuse())
        {
            return false;
        }

        lock (Gate)
        {
            if (room.Ended)
            {
                return true;
            }

            if (!HasRoom(work, bytes, laysOut: false) || IsBusy(work) || PassesHalf(work, bytes) is not null)
            {
                return false;
            }

            Take(room, bytes);
            return true;
        }
    }

    /// <summary>
    /// Takes <paramref name="bytes"/> for <paramref name="room"/> whether they are free or not: what is under way there cannot
    /// stop halfway (<see cref="Room.Owing"/>). Nobody is granted anything until what was taken past the ceilings is back.
    /// </summary>
    internal void TakeOwing(Room room, long bytes)
    {
        lock (Gate)
        {
            if (!room.Ended)
            {
                Take(room, bytes);
            }
        }
    }

    /// <summary>Whether <paramref name="bytes"/> more fit in <paramref name="room"/> now (<see cref="TryTake(Room, long)"/>).</summary>
    internal bool HasRoomFor(Room room, long bytes)
    {
        lock (Gate)
        {
            return !IsBusy(room.Work) && HasRoom(room.Work, bytes, laysOut: false) && PassesHalf(room.Work, bytes) is null;
        }
    }

    /// <summary>Whether <paramref name="bytes"/> more fit for <paramref name="work"/> now, nobody waiting: what comes next may tell.</summary>
    internal bool HasRoomFor(Work work, long bytes)
    {
        lock (Gate)
        {
            return !IsBusy(work) && HasRoom(work, bytes, laysOut: false);
        }
    }

    /// <summary>Whether <paramref name="bytes"/> more are free for <paramref name="work"/>, whoever waits for more than there is.</summary>
    internal bool HasFree(Work work, long bytes)
    {
        lock (Gate)
        {
            return HasRoom(work, bytes, laysOut: false);
        }
    }

    /// <summary>
    /// Waits for what <paramref name="holder"/> asks for (<see cref="MemoryHolder.Wanted"/>), making room for it if it is told
    /// to. Granted when it returns, a workspace held; false for more than the memory can ever give it.
    /// </summary>
    /// <param name="holder">A workspace at rest, or a lane's room.</param>
    /// <param name="laysOut">Whether the caller lays the workspace out, and so holds it already.</param>
    /// <param name="cancellationToken">Ends the wait; never a layout of another work's state, which goes to its end.</param>
    internal async ValueTask<bool> TurnAsync(MemoryHolder holder, bool laysOut, CancellationToken cancellationToken)
    {
        Lacking(holder, laysOut)?.Relieve(holder.Wanted);
        Waiter? before = null;
        while (true)
        {
            Waiter waiter = Ask(holder, laysOut, before);
            Answer answer;
            CancellationTokenRegistration cancellation = cancellationToken.UnsafeRegister(static (state, token) => ((Waiter)state!).Cancel(token), waiter);
            await using (cancellation.ConfigureAwait(false))
            {
                answer = await HeldLane.AwaitMemoryAsync(new ValueTask<Answer>(waiter.Task)).ConfigureAwait(false);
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

                    before = waiter;
                    break;

                case AnswerKind.LayOut:
                    try
                    {
                        await answer.Space!.LayOutAsync(answer.Promised, answer.Space == holder ? cancellationToken : CancellationToken.None).ConfigureAwait(false);
                    }
                    catch
                    {
                        Done(waiter);
                        throw;
                    }

                    before = waiter;
                    break;

                case AnswerKind.Drop:
                    try
                    {
                        answer.Room!.DropAhead();
                    }
                    catch
                    {
                        Done(waiter);
                        throw;
                    }

                    before = waiter;
                    break;

                default:
                    throw new ObjectDisposedException(holder.GetType().FullName, "The work ended while a lane of it waited for memory.");
            }
        }
    }

    /// <summary>A step of <paramref name="work"/> ended, and gives back <paramref name="unused"/> bytes: whoever waits may be served.</summary>
    internal void StepEnded(Work work, long unused)
    {
        if (unused != 0 || IsBusy(work))
        {
            Release(work, unused);
        }
    }

    /// <summary>
    /// The state <paramref name="space"/> does without the room its last step was refused, between two steps of it. Nothing where
    /// another flow is laying it out: what it wants is then the room of its next page, and is forgotten as that ends.
    /// </summary>
    internal void Forgoes(Workspace space)
    {
        // A layout takes hold of a state under the lock.
        lock (Gate)
        {
            if (!space.IsHeld)
            {
                space.Wanted = 0;
            }
        }
    }

    /// <summary>Whether anyone lacks room under a ceiling of <paramref name="work"/>'s.</summary>
    internal bool IsShort(Work work) => IsBusy(work);

    // The engines that someone waits at: the process's, and those of tests. How many, read without the lock.
    private static readonly Lock s_gate = new Lock();
    private static MemoryEngine[] s_waitedAt = [];

    /// <summary>
    /// A lane computes no more, for a while or for good, and not for want of memory: whoever waits for what it holds is told
    /// so, and does without. Nothing where nobody waits.
    /// </summary>
    internal static void LaneLeft()
    {
        foreach (MemoryEngine engine in Volatile.Read(ref s_waitedAt))
        {
            engine.Moved();
        }
    }

    /// <summary>Someone waits here from now on, or nobody any more (<see cref="LaneLeft"/>). Under the engine's lock.</summary>
    private void IsWaitedAt(bool isWaitedAt)
    {
        lock (s_gate)
        {
            MemoryEngine[] others = Array.FindAll(s_waitedAt, engine => engine != this);
            Volatile.Write(ref s_waitedAt, isWaitedAt ? [.. others, this] : others);
        }
    }

    /// <summary>A ceiling moved: whoever waits may be served.</summary>
    internal void Moved()
    {
        lock (Gate)
        {
            Serve();
        }
    }

    /// <summary>The owner of a state goes on, or is done, with a layout nobody asked it for: one that a failure stopped halfway.</summary>
    internal void GoesOn(Work work, bool begins)
    {
        lock (Gate)
        {
            // No one lacks anything for that: the others take what is free meanwhile.
            Moves(work.Ceiling, begins ? 1 : -1);
            Serve();
        }
    }

    /// <summary>A state of <paramref name="work"/> was laid out, or could not be, which was counted on for <paramref name="promised"/> bytes.</summary>
    internal void LaidOut(Work work, long promised, long unused)
    {
        lock (Gate)
        {
            Promise(work, -promised);
            Release(work, unused);
        }
    }

    /// <summary><paramref name="bytes"/> of <paramref name="work"/>'s memory are free.</summary>
    internal void Release(Work work, long bytes)
    {
        lock (Gate)
        {
            Leave(work, bytes);
            Serve();
        }
    }

    /// <summary><paramref name="bytes"/> of what <paramref name="room"/> had are free.</summary>
    internal void Release(Room room, long bytes)
    {
        lock (Gate)
        {
            // One that ended meanwhile gave everything back.
            LetGo(room, Math.Min(bytes, room.Held));
            Serve();
        }
    }

    /// <summary>
    /// What a batch of <paramref name="work"/> had better keep to: a page, and while others wait its lane's part of what the
    /// work is sure of, a power of two. A size to aim at, never one to count on.
    /// </summary>
    internal long BatchFor(Work work)
    {
        if (!IsBusy(work))
        {
            return work.PageBytes;
        }

        lock (Gate)
        {
            if (!IsBusy(work))
            {
                return work.PageBytes;
            }

            long part = Guarantee(work) / Math.Max(1, work.Rooms.Count);
            return part <= 1 ? 1 : Math.Min(work.PageBytes, 1L << BitOperations.Log2((ulong)part));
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

    /// <summary>
    /// <paramref name="space"/>, which its caller holds for good, leaves its work, and gives back the <paramref name="bytes"/> it had:
    /// at once, or whoever waits would see neither it nor its memory in between, and give up.
    /// </summary>
    internal void End(Workspace space, long bytes)
    {
        lock (Gate)
        {
            space.ForgetGiven();
            Leave(space.Work.Spaces, space);
            Leave(space.Work, bytes);
            Serve();
        }
    }

    /// <summary><paramref name="room"/> leaves its work, and gives back all it has.</summary>
    internal void End(Room room)
    {
        lock (Gate)
        {
            if (!room.Ended)
            {
                LetGo(room, room.Held);
                Leave(room.Work.Rooms, room);
                Serve();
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
    internal (Workspace[] Spaces, Room[] Rooms, Spool[] Spools) End(Work work)
    {
        lock (Gate)
        {
            if (!work.Ended)
            {
                work.Ended = true;
                _works.Remove(work);
                Activate(work, work.IsAtCaller ? 0 : -1);
                Begins(work, -1);
                Serve();
            }

            return ([.. work.Spaces], [.. work.Rooms], [.. work.Spools]);
        }
    }

    /// <summary>What each work is sure of: an equal part of half the ceiling, those whose caller reads a batch aside; the least of its ceilings'. Under the lock.</summary>
    internal static long Guarantee(Work work)
    {
        long least = long.MaxValue;
        for (MemoryCeiling? ceiling = work.Ceiling; ceiling is not null; ceiling = ceiling.Parent)
        {
            least = Math.Min(least, ceiling.Limit / 2 / Math.Max(1, ceiling.Active));
        }

        return least;
    }

    /// <summary>Whether half of each ceiling over <paramref name="work"/> is free, and nobody lacks room under any. Under the lock.</summary>
    internal static bool HasPlenty(Work work)
    {
        for (MemoryCeiling? ceiling = work.Ceiling; ceiling is not null; ceiling = ceiling.Parent)
        {
            if (ceiling.IsBusy || ceiling.Taken > ceiling.Limit / 2)
            {
                return false;
            }
        }

        return true;
    }

    private static void Activate(Work work, int change)
    {
        for (MemoryCeiling? ceiling = work.Ceiling; ceiling is not null; ceiling = ceiling.Parent)
        {
            ceiling.Active += change;
        }
    }

    private static void Begins(Work work, int change)
    {
        for (MemoryCeiling? ceiling = work.Ceiling; ceiling is not null; ceiling = ceiling.Parent)
        {
            ceiling.Works += change;
            ceiling.Spare = Math.Max(ceiling.Spare, work.PageBytes);
        }
    }

    private static void Take(Work work, long bytes, bool isFixed = false)
    {
        work.Taken += bytes;
        work.Peak = Math.Max(work.Peak, work.Taken);
        work.Ceiling.Count(taken: bytes, isFixed: isFixed ? bytes : 0);
    }

    /// <summary>A room takes <paramref name="bytes"/>, which count as what cannot go to disk too.</summary>
    private static void Take(Room room, long bytes)
    {
        room.Held += bytes;
        Take(room.Work, bytes, isFixed: true);
    }

    private static void LetGo(Room room, long bytes) => Take(room, -bytes);

    private static void Leave(Work work, long bytes) => Take(work, -bytes);

    private static void Promise(Work work, long bytes) => work.Ceiling.Count(promised: bytes);

    private static void Moves(MemoryCeiling ceiling, int change) => ceiling.Count(moving: change);

    private static void Depart(Work work, long bytes) => work.Ceiling.Count(leaving: bytes);

    /// <summary>Whether anyone lacks room under a ceiling <paramref name="work"/> is under.</summary>
    private static bool IsBusy(Work work)
    {
        for (MemoryCeiling? ceiling = work.Ceiling; ceiling is not null; ceiling = ceiling.Parent)
        {
            if (ceiling.IsBusy)
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasRoom(Work work, long bytes, bool laysOut) => Short(work, bytes, laysOut) is null;

    /// <summary>
    /// The nearest ceiling of <paramref name="work"/> that <paramref name="bytes"/> more would pass; of its spare page too,
    /// but for who lays a state out (<see cref="MemoryCeiling.Spare"/>).
    /// </summary>
    private static MemoryCeiling? Short(Work work, long bytes, bool laysOut)
    {
        // Who asks for nothing lacks nothing, whatever the others hold.
        MemoryCeiling? ceiling = bytes > 0 ? work.Ceiling : null;
        while (ceiling is not null && ceiling.HasRoom(bytes, laysOut))
        {
            ceiling = ceiling.Parent;
        }

        return ceiling;
    }

    /// <summary>
    /// The most <paramref name="work"/> is ever granted, alone: all but the spare page of its ceilings. One that moves tells nothing
    /// for good under the least budget there is: it rises again, and a work has as much all the same (<see cref="TryRelease"/>).
    /// </summary>
    private static long Most(Work work)
    {
        long most = long.MaxValue;
        for (MemoryCeiling? ceiling = work.Ceiling; ceiling is not null; ceiling = ceiling.Parent)
        {
            long room = ceiling.Limit - ceiling.Spare;
            most = Math.Min(most, ceiling.Falls ? Math.Max(room, QueryMemoryBudget.LeastBytes - work.PageBytes) : room);
        }

        return most;
    }

    /// <summary>The nearest ceiling half of which <paramref name="bytes"/> more that cannot go to disk would pass.</summary>
    private static MemoryCeiling? PassesHalf(Work work, long bytes)
    {
        MemoryCeiling? ceiling = work.Ceiling;
        while (ceiling is not null && ceiling.Fixed + bytes <= ceiling.Limit / 2)
        {
            ceiling = ceiling.Parent;
        }

        return ceiling;
    }

    /// <summary>
    /// The nearest ceiling where <paramref name="bytes"/> more that cannot go to disk would leave the states less than
    /// <see cref="StatePages"/> pages, the spare one aside.
    /// </summary>
    private static MemoryCeiling? LeavesNoState(Work work, long bytes)
    {
        MemoryCeiling? ceiling = work.Ceiling;
        while (ceiling is not null && ceiling.Fixed + bytes <= ceiling.Limit - ((StatePages + 1) * ceiling.Spare))
        {
            ceiling = ceiling.Parent;
        }

        return ceiling;
    }

    /// <summary>The ceiling <paramref name="holder"/> would lack room under, as things are.</summary>
    private MemoryCeiling? Lacking(MemoryHolder holder, bool laysOut)
    {
        lock (Gate)
        {
            return Short(holder.Work, Needed(holder), laysOut);
        }
    }

    /// <summary>What <paramref name="holder"/> asks for, its pages to read back with it.</summary>
    private static long Needed(MemoryHolder holder) => holder.Wanted + (holder is Workspace space ? space.Away : 0);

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

    /// <summary>
    /// Joins the line, and serves it: the answer may be there when this returns. Who did what it was told when it waited as
    /// <paramref name="before"/> joins it in the same move, or others would have what it made room for in between.
    /// </summary>
    private Waiter Ask(MemoryHolder holder, bool laysOut, Waiter? before)
    {
        lock (Gate)
        {
            if (before is not null)
            {
                IsDone(before);
            }

            if (holder.Ended)
            {
                // A state being laid out is held by who asks: disposed meanwhile, it ends with the layout.
                Serve();
                throw new ObjectDisposedException(holder.GetType().FullName);
            }

            Waiter waiter = new Waiter(this, holder, laysOut, gives: laysOut || holder is Workspace { IsOwed: true }, _arrivals++)
            {
                Cleared = before?.Cleared ?? 0,
            };
            _waits++;
            _line.Add(waiter);
            if (_line.Count == 1)
            {
                IsWaitedAt(true);
            }

            Moves(holder.Work.Ceiling, laysOut ? -1 : 0);

            // Seen by a step that ends from here on, before the engine looks which steps are under way.
            waiter.LacksUnder(holder.Work.Ceiling);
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
                LineIsShorter();
                Moves(waiter.Holder.Work.Ceiling, waiter.LaysOut ? 1 : 0);
                waiter.LacksUnder(null);
                waiter.TrySetCanceled(cancellationToken);
                Serve();
            }
        }
    }

    private void LineIsShorter()
    {
        if (_line.Count == 0)
        {
            IsWaitedAt(false);
        }
    }

    /// <summary>What <paramref name="waiter"/> was told to do is done, or failed.</summary>
    private void Done(Waiter waiter)
    {
        lock (Gate)
        {
            IsDone(waiter);
            Serve();
        }
    }

    private void IsDone(Waiter waiter)
    {
        if (waiter.Moves is { } ceiling)
        {
            Moves(ceiling, -1);
            waiter.Moves = null;
        }

        waiter.LacksUnder(null);
        _clearing.Remove(waiter);
    }

    /// <summary>
    /// Answers <paramref name="waiter"/>, which leaves the line. A flow that lays a state out moves for as long as it does not
    /// wait; any other, for as long as it carries out what it is told.
    /// </summary>
    private void Reply(Waiter waiter, Answer answer)
    {
        _line.Remove(waiter);
        LineIsShorter();
        bool isMoving = answer.Kind is AnswerKind.Write or AnswerKind.LayOut or AnswerKind.Drop;
        if (waiter.LaysOut)
        {
            Moves(waiter.Holder.Work.Ceiling, 1);
        }
        else if (isMoving)
        {
            // Where what it makes room of is: the layout itself, as it waits for a page, counts there too.
            waiter.Moves = (answer.Space?.Work ?? answer.Room?.Work)?.Ceiling ?? waiter.Under ?? waiter.Holder.Work.Ceiling;
            Moves(waiter.Moves, 1);
        }

        if (isMoving && waiter.HasCleared)
        {
            _clearing.Add(waiter);
        }

        if (!isMoving)
        {
            waiter.LacksUnder(null);
        }

        waiter.Lane?.Resumes();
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
                    bool isWritten = at < written.Count;
                    Lands(pages[at], isWritten, isWritten ? written[at] : null);
                }

                bool isWhole = written.Count == pages.Count;
                granted = isWhole && waiter.Gives && TryGrantGiver(waiter);
                if (granted || !isWhole)
                {
                    IsDone(waiter);
                }

                Serve();
            }
        }

        return granted;
    }

    /// <summary>Writes <paramref name="page"/> alone, which its reader could not take in memory (<see cref="Departs"/>).</summary>
    internal async Task WriteAsync(LeavingPage page)
    {
        PageAddress? written = null;
        bool isWritten = false;
        try
        {
            written = await page.Spool.Work.File.WriteAsync(page.Bytes.AsMemory(0, page.Used)).ConfigureAwait(false);
            isWritten = true;
        }
        finally
        {
            lock (Gate)
            {
                Moves(page.Spool.Work.Ceiling, -1);
                Lands(page, isWritten, written);
                Serve();
            }
        }
    }

    /// <summary><paramref name="page"/> is about to be written. Under the lock.</summary>
    internal void Departs(LeavingPage page)
    {
        Moves(page.Spool.Work.Ceiling, 1);
        Depart(page.Spool.Work, page.Bytes.Length);
    }

    /// <summary><paramref name="page"/> is on disk, at <paramref name="written"/>, or stays when it could not be written. Under the lock.</summary>
    private void Lands(LeavingPage page, bool isWritten, PageAddress? written)
    {
        long left = isWritten ? page.Spool.Left(page.Number, written) : page.Spool.Stays(page.Number);
        _written += isWritten && written is not null ? 1 : 0;
        Depart(page.Spool.Work, -page.Bytes.Length);
        Leave(page.Spool.Work, left);
    }

    /// <summary>Whether the page kept for who lays a state out is free, under each ceiling of <paramref name="work"/>. Under the lock.</summary>
    internal bool HasSpare(Work work)
    {
        for (MemoryCeiling? ceiling = work.Ceiling; ceiling is not null; ceiling = ceiling.Parent)
        {
            if (ceiling.Taken + ceiling.Spare > ceiling.Limit)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The room of the page a workspace gave comes back to it.</summary>
    private bool TryGrantGiver(Waiter waiter)
    {
        Workspace space = (Workspace)waiter.Holder;
        long bytes = space.Wanted;
        if (space.Ended || space.Away != 0 || !HasRoom(space.Work, bytes, waiter.LaysOut) || !(waiter.LaysOut || space.TryHold()))
        {
            return false;
        }

        Take(space.Work, bytes);
        space.Grant(bytes);
        return true;
    }

    /// <summary>
    /// Answers everyone who can be, in order (<see cref="First"/>), without ever waiting. Under the lock. Who is first under a
    /// ceiling and waits holds up those after it under the same one, and nobody else.
    /// </summary>
    private void Serve()
    {
        if (_isServing)
        {
            // A state let go of meanwhile was disposed of, and gave back what it held.
            _isMore = true;
            return;
        }

        _isServing = true;
        try
        {
            ServeLine();
        }
        finally
        {
            _isServing = false;
        }
    }

    private void ServeLine()
    {
        while (_line.Count > 0)
        {
            _pass++;
            _isMore = false;
            Verdict verdict = Verdict.Passed;
            while (verdict != Verdict.Answered && First() is { } waiter)
            {
                waiter.Pass = _pass;
                verdict = Try(waiter);
                if (verdict == Verdict.Waits)
                {
                    waiter.Under!.HeldPass = _pass;
                }
            }

            if (verdict != Verdict.Answered && !_isMore && !TryRelease())
            {
                return;
            }
        }
    }

    /// <summary>
    /// Nobody could be served this pass. When a waiter found that nothing will ever give it room, all there is being kept by
    /// lanes that wait as well: who lays a state out has its page, whatever the ceiling; or any state that gives something
    /// goes, an older work's too, since that does not go on by itself; or one of them is told, and gives up what it keeps or
    /// does with less, once no other waiter has a state that would give it all it lacks: one that waits for a batch, which can
    /// be cut, then a merge, which can read fewer runs at once, where any other step cannot do with less; of a lane that has
    /// something to give up (<see cref="MemoryHolder.Yields"/>); the one that has the most, or the others would still lack it;
    /// then the youngest work's. Whether there was one.
    /// </summary>
    private bool TryRelease()
    {
        Waiter? told = null;
        Waiter? layer = null;
        (int DoesWithLess, bool Yields, long Held, long Age, long Arrival) rank = default;
        foreach (Waiter waiter in CollectionsMarshal.AsSpan(_line))
        {
            if (waiter.StuckPass != _pass)
            {
                continue;
            }

            if (waiter.LaysOut)
            {
                if (!FitsBudgets(waiter))
                {
                    // Its budget's page is another layout's, which goes first.
                    layer ??= waiter;
                    continue;
                }

                // The page kept for it is gone: the process's ceiling fell under what is held. It goes past it by one page, which is
                // all that brings any back; nobody else does meanwhile.
                return Grant(waiter, waiter.Holder.Wanted) == Verdict.Answered;
            }

            (bool yields, long held) = Kept(waiter);
            int doesWithLess = waiter.Holder switch
            {
                Room => 2,
                Workspace { TakesBack: true } => 1,
                _ => 0,
            };
            (int DoesWithLess, bool Yields, long Held, long Age, long Arrival) own = (doesWithLess, yields, held, waiter.Holder.Work.Age, waiter.Arrival);
            if (told is null || own.CompareTo(rank) > 0)
            {
                told = waiter;
                rank = own;
            }
        }

        if (layer is not null)
        {
            // Of layouts that all lack their budget's page, one goes past it, or none would end.
            return Grant(layer, layer.Holder.Wanted) == Verdict.Answered;
        }

        if (told is null)
        {
            return false;
        }

        if (told.Under is { } lacks && !(told.Holder is Room && HadAllGo(told, lacks, lacks.Lack(Needed(told.Holder), laysOut: false)))
            && Largest(told, lacks, spares: false, out _) is { } largest && TryLayOut(told, largest))
        {
            return true;
        }

        // Its own state may be what another waits for, which nothing else would have go: told first, a question would fail.
        for (int at = 0; at < _line.Count; at++)
        {
            Waiter waiter = _line[at];
            if (waiter != told && waiter.StuckPass == _pass && waiter.Under is { } under && Largest(waiter, under, spares: false, out long all) is { } other
                && all >= under.Lack(Needed(waiter.Holder), laysOut: false) && TryLayOut(waiter, other))
            {
                return true;
            }
        }

        // What was set aside goes to the disk before anyone is told: who waits for the batches of the others to be given back never
        // came to choose any of it.
        List<LeavingPage>? pages = null;
        if (Short(told.Holder.Work, Needed(told.Holder), laysOut: false) is { } full
            && Choose(told.Holder, full, full.Lack(Needed(told.Holder), laysOut: false), ref pages) > 0)
        {
            Reply(told, new Answer(AnswerKind.Write, Pages: pages));
            return true;
        }

        // Nobody has anything to give. The process's ceiling alone may lack the room, having fallen for what else its memory holds
        // now: what the least budget would let a question hold, it may have all the same, one at a time, the oldest first. It goes
        // on by that and gives it back, where it, or another, would fail for what may be gone in a moment. Never more: that memory
        // is the process's last.
        Waiter? sure = null;
        foreach (Waiter waiter in CollectionsMarshal.AsSpan(_line))
        {
            if (waiter.StuckPass == _pass && waiter.Under is { Falls: true } && waiter.Holder.Work.Taken + Needed(waiter.Holder) <= QueryMemoryBudget.LeastBytes
                && FitsBudgets(waiter) && (sure is null || (waiter.Holder.Work.Age, waiter.Arrival).CompareTo((sure.Holder.Work.Age, sure.Arrival)) < 0))
            {
                sure = waiter;
            }
        }

        if (sure is not null)
        {
            return Grant(sure, Needed(sure.Holder)) == Verdict.Answered;
        }

        Reply(told, new Answer(AnswerKind.TooMuch));
        return true;
    }

    /// <summary>
    /// Whether what <paramref name="waiter"/> asks fits under each ceiling over it that stays where it was set, a budget, whatever
    /// those that move leave (<see cref="MemoryCeiling.Falls"/>).
    /// </summary>
    private static bool FitsBudgets(Waiter waiter)
    {
        long need = waiter.LaysOut ? waiter.Holder.Wanted : Needed(waiter.Holder);
        for (MemoryCeiling? ceiling = waiter.Holder.Work.Ceiling; ceiling is not null; ceiling = ceiling.Parent)
        {
            if (!ceiling.Falls && !ceiling.HasRoom(need, waiter.LaysOut))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Whether <paramref name="waiter"/> had as many states go as there are, and would still not have the <paramref name="lack"/> it
    /// waits for if they all went again: it then does with less, or waits, and they get on.
    /// </summary>
    /// <remarks>
    /// What a merge reads comes back as soon as it goes. Two readers whose tables stay had it go for batches of 786 KiB and
    /// 1.8 MiB, 12 000 times a second and for good, where all that three merges shared was 425 KiB (2026-12-31).
    /// </remarks>
    private bool HadAllGo(Waiter waiter, MemoryCeiling under, long lack)
    {
        if (!waiter.HasCleared)
        {
            return false;
        }

        int states = 0;
        long gives = 0;
        foreach (Work work in CollectionsMarshal.AsSpan(_works))
        {
            if (!work.Ceiling.IsUnder(under))
            {
                continue;
            }

            foreach (Workspace space in CollectionsMarshal.AsSpan(work.Spaces))
            {
                if (space != waiter.Holder && !space.IsPinned && space.Present + space.Away > 0)
                {
                    states++;
                    gives += space.Present;
                }
            }
        }

        return waiter.Cleared >= states && gives < lack;
    }

    /// <summary>
    /// What the lane of <paramref name="waiter"/>, and unless it <paramref name="isAlone"/> those it was started by, keep that the
    /// engine cannot have go: whether they can let go of it themselves, and its bytes.
    /// </summary>
    private (bool Yields, long Held) Kept(Waiter waiter, bool isAlone = false)
    {
        bool yields = waiter.Holder.Yields;
        long held = 0;
        foreach (Work work in CollectionsMarshal.AsSpan(_works))
        {
            foreach (Room room in CollectionsMarshal.AsSpan(work.Rooms))
            {
                if (room.Held > 0 && room.Lane is { } lane && (isAlone ? waiter.Lane == lane : waiter.IsOf(lane)))
                {
                    held += room.Held;
                    yields |= room.Yields;
                }
            }

            foreach (Workspace space in CollectionsMarshal.AsSpan(work.Spaces))
            {
                if (space.IsPinned && space.Lane is { } lane && (isAlone ? waiter.Lane == lane : waiter.IsOf(lane)))
                {
                    held += space.Present;
                }
            }
        }

        return (yields, held);
    }

    /// <summary>
    /// Who comes first, of those this pass has not seen: who needs nothing any more, its state laid out while it waited; who
    /// gives memory back; who had another state go for what it lacks, or that one, below what its work is sure of by then, would
    /// take it all back, and go again for good; then the works below what they are sure of, then the oldest, then the first to come.
    /// </summary>
    private Waiter? First()
    {
        Waiter? first = null;
        (int Kind, long Age, long Arrival) rank = default;
        foreach (Waiter waiter in CollectionsMarshal.AsSpan(_line))
        {
            if (waiter.Pass == _pass || IsHeldUp(waiter))
            {
                continue;
            }

            MemoryHolder holder = waiter.Holder;
            long needed = Needed(holder);
            int kind = needed == 0 && holder is Workspace ? 0 : waiter.Gives ? 1 : waiter.HasCleared ? 2 : holder.Work.Taken + needed <= Guarantee(holder.Work) ? 3 : 4;
            if (kind > 2 && IsCleared(holder.Work))
            {
                continue;
            }

            (int Kind, long Age, long Arrival) own = (kind, holder.Work.Age, waiter.Arrival);
            if (first is null || own.CompareTo(rank) < 0)
            {
                first = waiter;
                rank = own;
            }
        }

        return first;
    }

    /// <summary>Whether a state goes, for someone else, under a ceiling <paramref name="work"/> is under: what it gives is not for this one.</summary>
    private bool IsCleared(Work work)
    {
        foreach (Waiter waiter in CollectionsMarshal.AsSpan(_clearing))
        {
            if (waiter.Under is { } ceiling && work.Ceiling.IsUnder(ceiling))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Whether someone before <paramref name="waiter"/> waits, this pass, for room under one of its ceilings.</summary>
    private bool IsHeldUp(Waiter waiter)
    {
        for (MemoryCeiling? ceiling = waiter.Holder.Work.Ceiling; ceiling is not null; ceiling = ceiling.Parent)
        {
            if (ceiling.HeldPass == _pass)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Answers <paramref name="waiter"/> if it can be. If it cannot, whoever comes after waits too, so that what is given back
    /// meets who is first; unless it waits for what its own kind will give back, which holds up nobody else.
    /// </summary>
    private Verdict Try(Waiter waiter)
    {
        MemoryHolder holder = waiter.Holder;
        Work work = holder.Work;
        long limit = work.Limit;
        long most = Most(work);
        Workspace? space = holder as Workspace;
        if (holder is Room room)
        {
            if (room.Wanted + room.Held > most)
            {
                return Tell(waiter, new Answer(AnswerKind.TooMuch));
            }

            if (PassesHalf(work, room.Wanted) is { } half)
            {
                if (Kept(waiter, isAlone: true).Held + room.Wanted > most)
                {
                    // Beside what its own lane keeps from going, whatever the others give: it is the one that has to.
                    return Tell(waiter, new Answer(AnswerKind.TooMuch));
                }

                waiter.LacksUnder(half);
                if (half.Fixed - GivenBack(half, room) + room.Wanted <= half.Limit / 2)
                {
                    // Those who read or decode give back what they hold as they go, and that will do.
                    return Verdict.Passed;
                }

                if (LeavesNoState(work, room.Wanted) is { } full)
                {
                    // Granted, no lane could add what it decoded to its state.
                    waiter.LacksUnder(full);
                    if (TryDrop(waiter, full, isAtCaller: false))
                    {
                        return Verdict.Answered;
                    }

                    waiter.StuckPass = full.IsMoving || AnyGivesBack(full, room) ? waiter.StuckPass : _pass;
                    return Verdict.Passed;
                }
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
            if (space.Wanted > 0 && !waiter.Gives && !space.GaveNothing && ((whole > limit / 2 && space.CanGive) || (whole > most && space.HasMore)))
            {
                return TryLayOut(waiter, space) ? Verdict.Answered : Verdict.Passed;
            }

            // One that asks for nothing goes on with what it holds, though a ceiling that moves is under that by now.
            if (space.Away + space.Wanted > most || (whole > most && !waiter.Gives && space.Away + space.Wanted > 0))
            {
                return Tell(waiter, new Answer(AnswerKind.TooMuch));
            }

            if (space.Wanted > 0 && !waiter.Gives && !waiter.HasCleared && IsHeldBack(space, space.Wanted))
            {
                // Room there is, for others, who lack none: it is looked at again as the older works give theirs back.
                waiter.LacksUnder(null);
                return Verdict.Passed;
            }
        }

        long need = waiter.LaysOut ? holder.Wanted : Needed(holder);
        MemoryCeiling? under = Short(work, need, waiter.LaysOut);
        while (under is not null && TakeIdle(under, holder) > 0)
        {
            under = Short(work, need, waiter.LaysOut);
        }

        if (under is null)
        {
            return Grant(waiter, need);
        }

        waiter.LacksUnder(under);
        long lack = under.Lack(need, waiter.LaysOut) - under.Leaving - (waiter.Gives ? 0 : under.Promised);
        if (lack <= 0)
        {
            // What is on its way will do.
            return Verdict.Waits;
        }

        List<LeavingPage>? pages = null;
        if (Choose(holder, under, lack, ref pages) > 0)
        {
            return Tell(waiter, new Answer(AnswerKind.Write, Pages: pages));
        }

        return waiter.Gives ? TryLastResort(waiter, under, lack) : TryStates(waiter, under, space, need, lack);
    }

    /// <summary>
    /// Whether the state <paramref name="space"/> is to wait though there is room for <paramref name="bytes"/> more: the half of
    /// a memory past what each work is sure of is for the oldest first. The oldest may take all of it, the next half of it,
    /// the one after a quarter, each of what is left of the whole memory. The younger ones' lanes go to the older meanwhile,
    /// which end the sooner; all of them growing at once would each go to disk before the end. Not a state of a few pages, whose
    /// lane has as much in batches that it gives back once they are folded; nor when no lane of the others computes: an older
    /// work may wait for the end of this one, whose question is a part of its own.
    /// </summary>
    private bool IsHeldBack(Workspace space, long bytes)
    {
        Work work = space.Work;
        if (work.IsEnding || space.Present < (long)Work.LanePages * work.PageBytes || work.Taken + bytes <= Guarantee(work))
        {
            return false;
        }

        for (MemoryCeiling? ceiling = work.Ceiling; ceiling is not null; ceiling = ceiling.Parent)
        {
            if (ceiling.Active <= 1 || ceiling.Taken + bytes <= ceiling.Limit / 2)
            {
                continue;
            }

            int older = 0;
            foreach (Work other in CollectionsMarshal.AsSpan(_works))
            {
                if (other == work)
                {
                    break;
                }

                older += !other.IsAtCaller && other.Ceiling.IsUnder(ceiling) ? 1 : 0;
            }

            if (older > 0 && ceiling.Taken + bytes > (ceiling.Limit / 2) + ((ceiling.Limit / 2) >> Math.Min(older, 62)) && AnyGivesBack(ceiling, space, oneDay: false))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// What the lanes that go on read and decode in under <paramref name="ceiling"/>, <paramref name="asker"/> aside: the
    /// bytes that come back soon, whatever this one does.
    /// </summary>
    private long GivenBack(MemoryCeiling ceiling, Room asker)
    {
        long bytes = 0;
        foreach (Work work in CollectionsMarshal.AsSpan(_works))
        {
            if (work.IsAtCaller || !work.Ceiling.IsUnder(ceiling))
            {
                continue;
            }

            foreach (Room room in CollectionsMarshal.AsSpan(work.Rooms))
            {
                if (room != asker && room.Held > 0 && !room.IsKept && GoesOn(room, asker, oneDay: false))
                {
                    bytes += room.Held;
                }
            }
        }

        return bytes;
    }

    /// <summary>
    /// Whether anything held under <paramref name="ceiling"/> beside <paramref name="asker"/> comes back without this one's
    /// help: what any lane holds that goes on, <paramref name="oneDay"/> or now (<see cref="GoesOn(MemoryHolder, MemoryHolder, bool)"/>).
    /// </summary>
    private bool AnyGivesBack(MemoryCeiling ceiling, MemoryHolder asker, bool oneDay = true)
    {
        foreach (Work work in CollectionsMarshal.AsSpan(_works))
        {
            if (work.IsAtCaller || !work.Ceiling.IsUnder(ceiling))
            {
                continue;
            }

            foreach (Room room in CollectionsMarshal.AsSpan(work.Rooms))
            {
                if (room != asker && room.Held > 0 && !room.IsKept && GoesOn(room, asker, oneDay))
                {
                    return true;
                }
            }

            foreach (Workspace space in CollectionsMarshal.AsSpan(work.Spaces))
            {
                if (space != asker && space.Present > 0 && GoesOn(space, asker, oneDay))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Whether the lane that uses <paramref name="holder"/> goes on: it did not end, and does not wait for memory, by this
    /// or by another of what it uses; nor does a lane it started, which it waits for. One that waits for something else, the
    /// disk or another lane, goes on <paramref name="oneDay"/> only; and so does a flow of no lane, of which nothing tells,
    /// unless its work waits for memory, whose only flow it is as far as anyone knows.
    /// </summary>
    /// <remarks>
    /// To who asks for what cannot go to disk, a lane that waits by its state goes on soon: the states have a part of the memory
    /// that nothing else takes, and it gives its batch back once it is added there. Not when nobody could be served.
    /// </remarks>
    private bool GoesOn(MemoryHolder holder, MemoryHolder asker, bool oneDay)
    {
        HeldLane? lane = holder.Lane;
        if (lane is { IsOut: true })
        {
            return false;
        }

        // Computing, or about to, it does not wait for the lanes it started.
        bool isComputing = lane is { IsComputing: true };
        bool waitsByState = false;
        foreach (Waiter waiter in CollectionsMarshal.AsSpan(_line))
        {
            bool isOwn = waiter.Holder == holder || (lane is null ? waiter.Holder.Work == holder.Work : waiter.Lane == lane);
            if (isOwn || (lane is not null && !isComputing && waiter.IsOf(lane)))
            {
                if (oneDay || asker is not Room || waiter.Holder is Room)
                {
                    return false;
                }

                waitsByState = true;
            }
        }

        return oneDay || waitsByState || isComputing;
    }

    /// <summary>
    /// Takes back what the states at rest and the rooms under <paramref name="ceiling"/> have and hold no block in, less than a
    /// page each: how much. It costs nobody anything but to ask again.
    /// </summary>
    private long TakeIdle(MemoryCeiling ceiling, MemoryHolder asker)
    {
        long taken = 0;
        foreach (Work work in CollectionsMarshal.AsSpan(_works))
        {
            if (!work.Ceiling.IsUnder(ceiling))
            {
                continue;
            }

            foreach (Room room in CollectionsMarshal.AsSpan(work.Rooms))
            {
                long idle = Math.Min(room.GiveIdle(), room.Held);
                LetGo(room, idle);
                taken += idle;
            }

            // One that was disposed of meanwhile leaves the list as it is let go of.
            for (int at = work.Spaces.Count - 1; at >= 0; at--)
            {
                if (at < work.Spaces.Count && work.Spaces[at] is { Credit: > 0 } space && space != asker)
                {
                    long idle = space.GiveIdle();
                    Leave(work, idle);
                    taken += idle;
                }
            }
        }

        return taken;
    }

    /// <summary>The memory is there: <paramref name="waiter"/> gets it.</summary>
    private Verdict Grant(Waiter waiter, long bytes)
    {
        if (waiter.Holder is Room room)
        {
            Take(room, bytes);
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
    /// Chooses pages set aside under <paramref name="under"/> to write, for <paramref name="lack"/> bytes: the youngest works'
    /// first, the asker's own last.
    /// </summary>
    private long Choose(MemoryHolder asker, MemoryCeiling under, long lack, ref List<LeavingPage>? pages)
    {
        long chosen = 0;
        for (int at = _works.Count - 1; at >= 0 && chosen < lack; at--)
        {
            if (_works[at] != asker.Work && _works[at].Ceiling.IsUnder(under))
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

        Depart(work, chosen);
        return chosen;
    }

    /// <summary>
    /// No page is set aside any more: a state at rest goes. The largest of a younger work that holds more than it is sure of,
    /// or whose caller reads a batch; then the asker's, or a larger one of its other lanes. An asker below what it is sure of looks at the
    /// older works too.
    /// </summary>
    private Verdict TryStates(Waiter waiter, MemoryCeiling under, Workspace? space, long need, long lack)
    {
        // What a reader who is elsewhere would find ready when it comes back: made again, it costs less than a write.
        if (TryDrop(waiter, under, isAtCaller: true))
        {
            return Verdict.Answered;
        }

        Work own = waiter.Holder.Work;
        bool isDue = own.Taken + need <= Guarantee(own);
        bool isHeld = false;
        for (int at = HadAllGo(waiter, under, lack) ? -1 : _works.Count - 1; at >= 0; at--)
        {
            Work work = _works[at];
            if (work != own && work.Ceiling.IsUnder(under) && (isDue || work.Age > own.Age) && (work.IsAtCaller || work.Taken > Guarantee(work))
                && TryLayOutLargest(waiter, work, ref isHeld))
            {
                return Verdict.Answered;
            }
        }

        if (isHeld)
        {
            // They all work: the end of a step will do.
            return Verdict.Waits;
        }

        if (space is { CanGive: true, GaveNothing: false } && !IsPassedBy(space))
        {
            return TryLayOut(waiter, space) ? Verdict.Answered : Verdict.Passed;
        }

        return TryLayOutLargest(waiter, own, ref isHeld) ? Verdict.Answered : isHeld ? Verdict.Waits : TryLastResort(waiter, under, lack);
    }

    /// <summary>Whether another state of its work, at rest, gives more than <paramref name="space"/> would.</summary>
    private static bool IsPassedBy(Workspace space)
    {
        foreach (Workspace other in CollectionsMarshal.AsSpan(space.Work.Spaces))
        {
            if (other != space && other.Present > space.Present && other.CanGive && other.IsAtRest)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Nothing gives enough to be worth it. While anything moves under the ceiling, a step, a write, a layout, its end may do. When nothing
    /// does, any state that holds more than its last layout left goes, if they give the <paramref name="lack"/> together: gone for
    /// less, they would come back and go again for good. Not an older work's that waits as well, which would have this one's go in
    /// its turn: two that had each other's go would write for good, neither getting on. If there is none, whoever comes after is
    /// served with what is free: it moves then, and gives back. If nobody can be, one of them is told
    /// (<see cref="TryRelease"/>).
    /// </summary>
    private Verdict TryLastResort(Waiter waiter, MemoryCeiling under, long lack)
    {
        if (under.IsMoving)
        {
            return Verdict.Waits;
        }

        if (TryDrop(waiter, under, isAtCaller: false))
        {
            return Verdict.Answered;
        }

        if (IsStepUnder(under))
        {
            return Verdict.Waits;
        }

        if (waiter.LaysOut)
        {
            // Another layout may have its page to write, which nobody else does (TryRelease).
            waiter.StuckPass = _pass;
            return Verdict.Passed;
        }

        if (Largest(waiter, under, spares: true, out long all) is { } largest && all >= lack && TryLayOut(waiter, largest))
        {
            return Verdict.Answered;
        }

        if (!waiter.Gives && !AnyGivesBack(under, waiter.Holder))
        {
            waiter.StuckPass = _pass;
        }

        return Verdict.Passed;
    }

    /// <summary>Whether a step holds a state under <paramref name="ceiling"/>, which its end may have go.</summary>
    private bool IsStepUnder(MemoryCeiling ceiling)
    {
        foreach (Work work in CollectionsMarshal.AsSpan(_works))
        {
            if (work.Ceiling.IsUnder(ceiling) && work.Spaces.Exists(static space => !space.IsAtRest && !space.IsGiving))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The largest state at rest under <paramref name="under"/> that gives anything back; with <paramref name="spares"/>, but
    /// those of an older work than <paramref name="waiter"/>'s that waits as well. What they would give together is <paramref name="all"/>.
    /// </summary>
    private Workspace? Largest(Waiter waiter, MemoryCeiling under, bool spares, out long all)
    {
        all = 0;
        Workspace? largest = null;
        foreach (Work work in CollectionsMarshal.AsSpan(_works))
        {
            if (!work.Ceiling.IsUnder(under) || (spares && work.Age < waiter.Holder.Work.Age && Waits(work)))
            {
                continue;
            }

            foreach (Workspace space in CollectionsMarshal.AsSpan(work.Spaces))
            {
                if (space.HasMore && space.IsAtRest && !IsInVain(waiter, space))
                {
                    all += space.Promise;
                    largest = space.Present > (largest?.Present ?? 0) ? space : largest;
                }
            }
        }

        return largest;
    }

    /// <summary>
    /// Whether laying <paramref name="space"/> out for <paramref name="waiter"/> would get neither anywhere: it gave nothing the last
    /// time; or it is what a merge reads of its runs, which went twice before the merge had it all at once. Two merges would each
    /// have the other's go for good. An older work may have it: it ends first, whatever the younger does; and so may any state
    /// that rows are added to, which gets further, and then gives their batch back.
    /// </summary>
    private static bool IsInVain(Waiter waiter, Workspace space) =>
        space.GaveNothing && (space == waiter.Holder || (space.TakesBack && waiter.Holder is not Workspace { TakesBack: false } && waiter.Holder.Work.Age >= space.Work.Age));

    /// <summary>Whether a lane of <paramref name="work"/> waits for memory.</summary>
    private bool Waits(Work work)
    {
        foreach (Waiter waiter in CollectionsMarshal.AsSpan(_line))
        {
            if (waiter.Holder.Work == work)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Tells <paramref name="waiter"/> to have a room let go of what was made ready ahead of its reader, the youngest work's
    /// first: of the works whose caller reads a batch, or of any.
    /// </summary>
    private bool TryDrop(Waiter waiter, MemoryCeiling under, bool isAtCaller)
    {
        for (int at = _works.Count - 1; at >= 0; at--)
        {
            Work work = _works[at];
            if ((isAtCaller && !work.IsAtCaller) || !work.Ceiling.IsUnder(under))
            {
                continue;
            }

            foreach (Room room in CollectionsMarshal.AsSpan(work.Rooms))
            {
                if (room != waiter.Holder && room.HasAhead)
                {
                    Reply(waiter, new Answer(AnswerKind.Drop, Room: room));
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>Tells <paramref name="waiter"/> to lay out the largest state of <paramref name="work"/> at rest, if one gives enough; <paramref name="isHeld"/> if a step holds one that does.</summary>
    private bool TryLayOutLargest(Waiter waiter, Work work, ref bool isHeld)
    {
        while (true)
        {
            Workspace? largest = null;
            foreach (Workspace space in CollectionsMarshal.AsSpan(work.Spaces))
            {
                if (!space.CanGive || IsInVain(waiter, space))
                {
                    continue;
                }

                if (!space.IsAtRest)
                {
                    // One being laid out already gives as it can, and may wait for a page itself.
                    isHeld |= !space.IsGiving;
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

    /// <summary>Tells <paramref name="waiter"/> to lay <paramref name="space"/> out in pages; false when a step took hold of it, or pinned it, meanwhile.</summary>
    private bool TryLayOut(Waiter waiter, Workspace space)
    {
        if (!space.TryHold())
        {
            return false;
        }

        if (space.IsPinned)
        {
            // By its lane, in a step between the choice of it and now.
            space.EndHold();
            return false;
        }

        _laidOut++;
        long promised = space.Promise;
        Promise(space.Work, promised);
        if (space != waiter.Holder && !waiter.Gives)
        {
            waiter.Cleared++;
        }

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

        /// <summary>Have this room let go of what was made ready ahead of its reader, then ask again.</summary>
        Drop,

        /// <summary>What asked was disposed.</summary>
        Ended,
    }

    /// <summary>An answer, and what it is about.</summary>
    private readonly record struct Answer(AnswerKind Kind, List<LeavingPage>? Pages = null, Workspace? Space = null, long Promised = 0, Room? Room = null);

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
            Lane = HeldLane.Current;
        }

        /// <summary>The lane that waits; null for a flow that has none.</summary>
        internal HeldLane? Lane { get; }

        /// <summary>Whether <paramref name="lane"/> waits here, or for the one that does, which it started.</summary>
        internal bool IsOf(HeldLane lane)
        {
            HeldLane? own = Lane;
            while (own is not null && own != lane)
            {
                own = own.Parent;
            }

            return own is not null;
        }

        /// <summary>Who asks.</summary>
        internal MemoryHolder Holder { get; }

        /// <summary>Whether it lays the workspace out, and so holds it.</summary>
        internal bool LaysOut { get; }

        /// <summary>Whether it asks in order to give more back: first in the line.</summary>
        internal bool Gives { get; }

        /// <summary>Whether it had another state laid out for what it asks: it has what that gave before those that did not.</summary>
        internal bool HasCleared => Cleared > 0;

        /// <summary>The ceiling it makes room under, as it carries out an answer; null when it waits, or lays its own state out.</summary>
        internal MemoryCeiling? Moves { get; set; }

        /// <summary>The states it had laid out for what it asks.</summary>
        internal int Cleared { get; set; }

        /// <summary>Its rank among those that came.</summary>
        internal long Arrival { get; }

        /// <summary>The last pass over the line that saw it.</summary>
        internal long Pass { get; set; }

        /// <summary>The last pass that found nothing would ever give it room, as things are.</summary>
        internal long StuckPass { get; set; }

        /// <summary>The ceiling it lacks room under, until it has it: nobody takes what is free there meanwhile.</summary>
        internal MemoryCeiling? Under { get; private set; }

        /// <summary>It lacks room under <paramref name="ceiling"/> from now on; under none, null, once it is served.</summary>
        internal void LacksUnder(MemoryCeiling? ceiling)
        {
            if (Under != ceiling)
            {
                ceiling?.Lacks(1);
                Under?.Lacks(-1);
                Under = ceiling;
            }
        }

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
