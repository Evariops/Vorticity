using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Aggregating;
using Vorticity.Buffers;
using Vorticity.Execution;

namespace Vorticity.Paging;

/// <summary>
/// The memory of a piece of state: a lane's, a packet's. It is at rest, or it is held, by its owner's step or by whoever lays
/// it out in pages; there is no other state.
/// </summary>
/// <remarks>
/// <para>
/// It takes whole pages from the engine and cuts its blocks from them on its own: a small block disturbs nobody. What it
/// has taken and not cut is its credit, which goes back at the end of the step but for less than a page.
/// </para>
/// <para>
/// Only who holds it touches its blocks, its credit and its scratch, which need no lock: taking hold is one exchange, 4 ns
/// for a step that finds its memory there.
/// </para>
/// </remarks>
internal sealed class Workspace : MemoryHolder, IDisposable
{
    /// <summary>The pages a state must hold, past its scratch, to be worth laying out: fewer come back as they went.</summary>
    private const int LeastPages = 4;

    private const int AtRest = 0;
    private const int Held = 1;

    // One reader of a state shared; one more for each beside it.
    private const int Shared = 2;

    private readonly ISpillable _user;
    private readonly int _scratchBytes;
    private byte[]? _scratch;
    private int _scratchUsed;

    // The blocks by number; the first place names no block, so that a block never rented is not one.
    private static readonly Place[] s_none = [new Place { Turn = uint.MaxValue }];
    private Place[] _places = s_none;
    private Stack<int>? _free;
    private int _placed = 1;

    // The pages received from a spool while they were on disk, read back before the next step.
    private Stack<AwayPage>? _away;

    private int _state;
    private int _doomed;
    private bool _pinned;

    // Nothing stands between the space and its next step: no room to wait for, no page to read back, no state half laid out.
    private bool _ready;

    private long _present;
    private long _credit;
    private long _least;

    // The last page it gave, for as long as it has not taken another in its place. Under the engine's lock.
    private Spool? _gaveTo;
    private long _gave;

    // A layout that a failure of the disk stopped halfway, which goes on before anything else; one the state itself failed.
    private bool _halfway;

    // Whether its lane lays it out: it asks for nothing first, neither what its last step lacked nor its pages on disk, which go
    // back as they are. Refused that room, it would never give any.
    private bool _isEmptying;

    // Whether the heap refused the step under way what the engine had room for: the state goes to pages before the next.
    private bool _isHeapFull;

    private bool _gaveNothing;
    private int _layouts;
    private bool _gavePage;
    private ExceptionDispatchInfo? _failure;

    /// <summary>The memory of <paramref name="user"/>'s state, a lane of <paramref name="work"/> (<see cref="Work.Open"/>).</summary>
    internal Workspace(Work work, ISpillable user, int scratchBytes)
        : base(work)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(scratchBytes);
        _user = user;
        _scratchBytes = (int)Blocks.BytesFor<byte>(scratchBytes);
        _ready = _scratchBytes == 0;
        Wanted = Work.InPages(_scratchBytes);
        Account = new SpaceAccount(this);
    }

    /// <summary>The bytes of its blocks in memory, its scratch among them. Written by who holds it, read by the engine to choose.</summary>
    internal long Present => Atomic.Read(in _present);

    /// <summary>
    /// What the columns a state gathers its rows in are charged to (<see cref="Writing.ColumnStore"/>): within a step alone, as
    /// its blocks are. A refusal is a <see cref="VortexMemoryException"/> thrown before the block is there, and the space then
    /// asks for something (<see cref="IsRefused"/>): the step undoes what it had begun, ends, and is made again.
    /// </summary>
    internal MemoryAccount Account { get; }

    /// <summary>Whether the step was refused memory, which the next one waits for.</summary>
    internal bool IsRefused => Wanted > 0;

    /// <summary>The bytes it took from the engine and did not cut into blocks.</summary>
    internal long Credit => _credit;

    /// <summary>The bytes of the pages it received that lie on disk, which its next step needs; none for a layout.</summary>
    internal long Away => Volatile.Read(ref _isEmptying) ? 0 : (long)(_away?.Count ?? 0) * Work.PageBytes;

    /// <summary>Whether nobody holds it.</summary>
    internal bool IsAtRest => Volatile.Read(ref _state) == AtRest;

    /// <summary>Whether a step has it, or a layout, and not only who reads its blocks beside others (<see cref="TryShare"/>).</summary>
    internal bool IsHeld => Volatile.Read(ref _state) == Held;

    /// <summary>Whether it is being laid out in pages: what it asks for then is to give more back.</summary>
    internal bool IsGiving { get; private set; }

    /// <summary>Whether it gave a page and has not taken one since: the room of that page waits for it.</summary>
    internal bool IsOwed => _gaveTo is not null;

    /// <summary>Whether laying it out gives enough back: it holds a quarter more than the last layout left it with.</summary>
    internal bool CanGive => !IsPinned && _failure is null && Present > Math.Max(Atomic.Read(in _least) * 5 / 4, _scratchBytes + ((long)LeastPages * Work.PageBytes));

    /// <summary>
    /// Whether the last layout gave no page, or was the second of a state that takes back what it gives (<see cref="TakesBack"/>),
    /// and no step went further since: what the state holds is what the step it is refused leaves behind each time. It may go for
    /// others to get on, but laid out again for itself it would get nowhere.
    /// </summary>
    internal bool GaveNothing => _gaveNothing;

    /// <summary>
    /// Whether the state is what it reads of queues of pages, and laid out goes back there: its next step takes the same again. It
    /// says itself when it got further (<see cref="GoesFurther"/>), a step that took a page and waits for another having not.
    /// </summary>
    internal bool TakesBack { get; init; }

    /// <summary>Whether laying it out gives anything back: for the last resort, when nothing else moves.</summary>
    internal bool HasMore => !IsPinned && _failure is null && Present > Math.Max(Atomic.Read(in _least), _scratchBytes);

    /// <summary>Of what the last layout left, what the next one gives back all the same: blocks the state left open. Within a layout.</summary>
    internal long LeftOpen { get; set; }

    /// <summary>What a layout is known to give back.</summary>
    internal long Promise => Math.Max(0, Present - Atomic.Read(in _least));

    /// <summary>
    /// The next step, once the space has the room the last one lacked and its pages are in memory: at once most of the time.
    /// </summary>
    /// <exception cref="VortexMemoryException">The step asks for more than the engine's whole memory, or a page had no room on disk either.</exception>
    /// <exception cref="ObjectDisposedException">The space, or its work, ended.</exception>
    internal StepAwaitable StepAsync(CancellationToken cancellationToken)
    {
        // Known by the engine as this lane's, whoever opened it.
        Use();
        if (!cancellationToken.IsCancellationRequested && TryHold())
        {
            if (_ready)
            {
                _scratchUsed = 0;
                return new StepAwaitable(this, null);
            }

            LetGo();
        }

        return new StepAwaitable(this, SettleAsync(cancellationToken));
    }

    /// <summary>
    /// Whether the state stays in memory, read outside any step: by who builds rows out of it, or merges it into another.
    /// Set within a step alone, or the engine might be laying it out; never kept while its lane waits for a reader.
    /// </summary>
    internal bool IsPinned
    {
        get => Volatile.Read(ref _pinned);
        set
        {
            if (value)
            {
                // Whoever pins it reads it.
                Use();
            }

            Volatile.Write(ref _pinned, value);
        }
    }

    /// <summary>
    /// The lane is done with its state: lays it out in pages, as the engine would for want of room. The pages stay in memory
    /// for as long as there is some.
    /// </summary>
    internal async ValueTask EmptyAsync(CancellationToken cancellationToken)
    {
        if (_scratchBytes == 0 || _scratch is not null)
        {
            Engine.Forgoes(this);
        }

        Volatile.Write(ref _isEmptying, true);
        bool isLaid;
        using (Step step = await StepAsync(cancellationToken))
        {
            // One that lacked something was laid out on the way to this step; one that was ready is on the way to the next.
            isLaid = !_isEmptying;
            _halfway |= !isLaid;
            _ready &= isLaid;
            Volatile.Write(ref _isEmptying, false);
        }

        if (!isLaid)
        {
            using Step step = await StepAsync(cancellationToken);
        }
    }

    /// <summary>Takes hold of the space, if nobody does.</summary>
    internal bool TryHold() => Interlocked.CompareExchange(ref _state, Held, AtRest) == AtRest;

    /// <summary>The bytes of <paramref name="block"/> (<see cref="Step.Span"/>).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal Span<byte> Bytes(Block block)
    {
        ref Place place = ref _places[block.Place];
        if (place.Turn != block.Turn)
        {
            ThrowReturned();
        }

        return new Span<byte>(place.Bytes, 0, block.Length);
    }

    /// <summary>The bytes of <paramref name="block"/>, as the array they lie in: for what writes in several calls of one step.</summary>
    internal byte[] ArrayOf(Block block)
    {
        ref Place place = ref _places[block.Place];
        if (place.Turn != block.Turn)
        {
            ThrowReturned();
        }

        return place.Bytes!;
    }

    /// <summary>A block cut from the credit, more pages taken for it when there is room (<see cref="Step.TryRent"/>).</summary>
    internal bool TryRent(int bytes, bool clears, out Block block)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bytes);
        if (!TryTake(Blocks.BytesFor<byte>(bytes)))
        {
            block = default;
            return false;
        }

        byte[] rented;
        try
        {
            rented = Blocks.Rent<byte>(bytes).Array();
        }
        catch (OutOfMemoryException) when (HeapRefused(Blocks.BytesFor<byte>(bytes)))
        {
            Give(Blocks.BytesFor<byte>(bytes));
            block = default;
            return false;
        }

        if (clears)
        {
            rented.AsSpan(0, bytes).Clear();
        }

        block = new Block(Put(rented), bytes);
        return true;
    }

    /// <summary>
    /// Counts <paramref name="size"/> bytes the state takes, more pages taken for them when there is room: what a table holds
    /// behind views of its elements, and not as blocks of the space (<see cref="TableArrays"/>).
    /// </summary>
    internal bool TryTake(long size)
    {
        if (IsAtRest)
        {
            throw new InvalidOperationException("A state takes memory within a step alone: nothing else keeps it from being laid out meanwhile.");
        }

        if (_credit < size)
        {
            // Laid out, what it lacks and no more: the one page kept for that is then enough, whatever is left of the last.
            long more = IsGiving ? size - _credit : Work.InPages(size - _credit);
            if (!Engine.TryTake(this, more, isNeeded: true))
            {
                Wanted = more;
                return false;
            }

            _credit += more;
        }

        if (IsOwed)
        {
            Engine.Forget(this);
        }

        Cut(size);
        return true;
    }

    /// <summary>
    /// Whether the step has <paramref name="bytes"/> to rent without being refused: asked for ahead of a change of many
    /// arrays that a refusal would leave half done, and that the state can do without.
    /// </summary>
    /// <remarks>Refused, the step wants nothing: it goes on without that change.</remarks>
    internal bool TryStock(long bytes)
    {
        if (_credit >= bytes)
        {
            return true;
        }

        long pages = Work.InPages(bytes - _credit);
        if (IsAtRest || !Engine.TryTake(this, pages, isNeeded: false))
        {
            return false;
        }

        _credit += pages;
        return true;
    }

    /// <summary>The step got further than the last one: what the state holds is worth laying out, if it must be. Within the step.</summary>
    internal void GoesFurther() => (_gaveNothing, _layouts) = (false, 0);

    /// <summary>
    /// The process's heap has no room for a block of <paramref name="bytes"/>, though the engine has: more is in it than the library
    /// knows of, or no piece of it is as long. The step ends as one that was refused, and the state is laid out before the next,
    /// which is all it can give the heap. False when it holds nothing that would go. Within the step.
    /// </summary>
    internal bool HeapRefused(long bytes)
    {
        if (IsGiving || IsPinned || Present <= _scratchBytes)
        {
            return false;
        }

        Wanted = Math.Max(Wanted, bytes);
        _isHeapFull = true;
        return true;
    }

    /// <summary>The step does with less than it was refused: the next one waits for nothing. Within the step.</summary>
    internal void AsksNothing() => (Wanted, _isHeapFull) = (0, false);

    /// <summary>The <paramref name="size"/> bytes the state took go back to the credit (<see cref="TryTake"/>).</summary>
    internal void Give(long size) => Cut(-size);

    /// <summary>Gives a block back to the credit (<see cref="Step.Return"/>).</summary>
    internal void Return(Block block)
    {
        byte[] bytes = Out(block);
        Cut(-bytes.Length);
        Blocks.ReturnBytes(bytes);
    }

    /// <summary>Scratch for the step (<see cref="Step.Scratch"/>), each piece on cache lines of its own.</summary>
    internal Span<byte> Scratch(int bytes)
    {
        const int Line = 64;
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        int at = _scratchUsed;
        if (bytes > _scratchBytes - at)
        {
            throw new InvalidOperationException(string.Create(
                CultureInfo.InvariantCulture,
                $"The step takes {bytes:N0} bytes of scratch past the {at:N0} it has: its workspace was opened for {_scratchBytes:N0}."));
        }

        _scratchUsed = Math.Min(_scratchBytes, at + ((bytes + Line - 1) & -Line));
        return _scratch.AsSpan(at, bytes);
    }

    /// <summary>A whole page leaves for a spool: its array, no longer the space's. Under the engine's lock.</summary>
    internal byte[] GivePage(Block page)
    {
        byte[] bytes = Out(page);
        Atomic.Write(ref _present, _present - bytes.Length);
        _gavePage = true;
        return bytes;
    }

    /// <summary>
    /// A page received while it lay on disk, and not read back since, leaves as it came: where it lies. False for one in
    /// memory. Under the engine's lock.
    /// </summary>
    internal bool TryGiveAway(Block page, out PageAddress address)
    {
        address = default;
        if (_away is null)
        {
            return false;
        }

        AwayPage[] away = _away.ToArray();
        int at = Array.FindIndex(away, one => one.Place == page.Place);
        if (at < 0 || _places[page.Place].Turn != page.Turn)
        {
            return false;
        }

        // The last pushed comes first in the array.
        _away.Clear();
        for (int i = away.Length - 1; i >= 0; i--)
        {
            if (i != at)
            {
                _away.Push(away[i]);
            }
        }

        address = away[at].Address;
        Leave(page.Place);
        return true;
    }

    /// <summary>A page arrives from a spool, in memory. Under the engine's lock.</summary>
    internal Block Receive(byte[] page)
    {
        Block block = new Block(Put(page), page.Length);
        Atomic.Write(ref _present, _present + page.Length);
        return block;
    }

    /// <summary>A page arrives from a spool, on disk: the next step begins once it is read back. Under the engine's lock.</summary>
    internal Block Receive(PageAddress address, int used)
    {
        uint id = Put(null);
        Block block = new Block(id, Work.PageBytes);
        (_away ??= new Stack<AwayPage>()).Push(new AwayPage(block.Place, address, used));
        _ready = false;
        return block;
    }

    /// <summary>It gave page <paramref name="number"/> to <paramref name="spool"/>: the room is its own until it takes another. Under the engine's lock.</summary>
    internal void Gave(Spool spool, long number)
    {
        ForgetGiven();
        _gaveTo = spool;
        _gave = number;
        spool.Mark(number, this);
    }

    /// <summary>The page it gave is anyone's to write from now on. Under the engine's lock.</summary>
    internal void ForgetGiven()
    {
        _gaveTo?.Mark(_gave, null);
        _gaveTo = null;
    }

    /// <summary>The engine grants <paramref name="bytes"/>, which it counted. Under its lock, the space held.</summary>
    internal void Grant(long bytes)
    {
        _credit += bytes;
        Wanted = 0;
    }

    /// <summary>
    /// What a space at rest took and did not cut into blocks, which it gives back: 0 while a step holds it. Under the engine's
    /// lock, for whoever lacks room.
    /// </summary>
    internal long GiveIdle()
    {
        if (!TryHold())
        {
            return 0;
        }

        long idle = _credit;
        _credit = 0;
        LetGo();
        return idle;
    }

    /// <summary>
    /// The step ends. Short of room, it asks again for all it needed: a growth that takes two blocks and is refused the second
    /// returned the first, whose room someone else may have by then. Unless it gives pages back, and keeps the room it has.
    /// </summary>
    internal void EndStep()
    {
        long unused = _credit;
        if (_isHeapFull)
        {
            // Room is not what it lacks.
            (_isHeapFull, _halfway, _ready) = (false, true, false);
            Wanted = 0;
            if (IsOwed)
            {
                Engine.Forget(this);
            }
        }
        else if (Wanted > 0)
        {
            _ready = false;
            if (IsOwed)
            {
                unused = 0;
            }
            else
            {
                Wanted = Work.InPages(Wanted + unused);
            }
        }
        else
        {
            if (!TakesBack)
            {
                GoesFurther();
            }

            unused -= unused % Work.PageBytes;
            if (IsOwed)
            {
                Engine.Forget(this);
            }
        }

        _credit -= unused;
        LetGo();
        Engine.StepEnded(Work, unused);
    }

    /// <summary>
    /// Lays the state out in pages, on the flow of whoever needs the room, who holds the space by now: another work's most
    /// often. <paramref name="promised"/> is what the engine counts on meanwhile.
    /// </summary>
    internal async ValueTask LayOutAsync(long promised, CancellationToken cancellationToken)
    {
        try
        {
            await LayAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Wanted = 0;
            long unused = _credit;
            _credit = 0;
            LetGo();
            Engine.LaidOut(Work, promised, unused);
        }
    }

    /// <summary>
    /// Gives everything back; what a step, or a layout, holds, as that ends.
    /// </summary>
    public void Dispose()
    {
        if (!TryHold())
        {
            // Told, then tried again: whoever holds it lets go, then looks whether it was told (LetGo).
            Interlocked.Exchange(ref _doomed, 1);
            if (!TryHold())
            {
                return;
            }
        }

        // Held for good from here on: nobody takes it, and a second call stops above.
        foreach (ref Place place in _places.AsSpan(1, _placed - 1))
        {
            Blocks.ReturnBytes(place.Bytes);
            place = default;
        }

        while (_away is not null && _away.TryPop(out AwayPage page))
        {
            Work.File.Free(page.Address);
        }

        Blocks.ReturnBytes(_scratch);
        _scratch = null;
        long held = _present + _credit;
        Atomic.Write(ref _present, 0);
        _credit = 0;
        Engine.End(this, held);
    }

    /// <summary>
    /// Waits for what stands between the space and its next step: the room the last one lacked, the pages that lie on disk, a
    /// layout to go on with. Held when it returns.
    /// </summary>
    private async Task SettleAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        while (true)
        {
            if (!await Engine.TurnAsync(this, laysOut: false, cancellationToken).ConfigureAwait(false))
            {
                throw new VortexMemoryException(string.Create(
                    CultureInfo.InvariantCulture,
                    $"One step asks for {Wanted:N0} bytes at once, and its state holds {Present:N0}: more than the {Work.Limit:N0} bytes its memory budget has."));
            }

            bool isSettled = false;
            try
            {
                // First of all: its room is asked for once, and what follows can fail.
                if (_scratchBytes > 0 && _scratch is null)
                {
                    _scratch = Blocks.Rent<byte>(_scratchBytes).Array();
                    Cut(_scratchBytes);
                }

                _failure?.Throw();
                bool isEmptying = _isEmptying;
                if (_halfway || isEmptying)
                {
                    await GoOnAsync(cancellationToken).ConfigureAwait(false);
                    Volatile.Write(ref _isEmptying, false);
                    _failure?.Throw();
                }
                else
                {
                    await ReadBackAsync(cancellationToken).ConfigureAwait(false);
                    _ready = true;
                }

                _scratchUsed = 0;
                isSettled = _ready || isEmptying;
            }
            finally
            {
                if (!isSettled)
                {
                    long unused = _credit;
                    _credit = 0;
                    LetGo();
                    Engine.StepEnded(Work, unused);
                }
            }

            if (isSettled)
            {
                return;
            }

            // Laid out, it asks for the room of its pages on disk again: a layout waits holding nothing.
        }
    }

    /// <summary>Goes on with a layout that a failure stopped halfway.</summary>
    private async ValueTask GoOnAsync(CancellationToken cancellationToken)
    {
        Engine.GoesOn(Work, begins: true);
        try
        {
            await LayAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Engine.GoesOn(Work, begins: false);
        }
    }

    /// <summary>Reads the pages received while they lay on disk, whose room was lent.</summary>
    private async ValueTask ReadBackAsync(CancellationToken cancellationToken)
    {
        while (_away is not null && _away.TryPeek(out AwayPage page))
        {
            byte[] bytes = Blocks.Rent<byte>(Work.PageBytes).Array();
            bool read = false;
            try
            {
                await Work.File.ReadAsync(page.Address, bytes.AsMemory(0, page.Used), cancellationToken).ConfigureAwait(false);
                read = true;
            }
            finally
            {
                if (!read)
                {
                    Blocks.ReturnBytes(bytes);
                }
            }

            _away.Pop();
            Work.File.Free(page.Address);
            _places[page.Place].Bytes = bytes;
            Cut(bytes.Length);
        }
    }

    /// <summary>
    /// Has the state lay itself out, page after page, the room for the next one waited for in between. Held throughout; done,
    /// the space has nothing left to give. A failure of the disk leaves it halfway, and goes to whoever needed the room.
    /// </summary>
    private async ValueTask LayAsync(CancellationToken cancellationToken)
    {
        IsGiving = true;
        _gavePage &= _halfway;
        _halfway = true;
        _ready = false;
        LeftOpen = 0;
        try
        {
            while (!Lay())
            {
                if (Volatile.Read(ref _doomed) != 0)
                {
                    return;
                }

                // It waits holding no more than its state: what is left of the page kept for layouts would be missing to
                // another, that this one may wait for.
                long unused = _credit;
                _credit = 0;
                Wanted += unused;
                Engine.StepEnded(Work, unused);
                await Engine.TurnAsync(this, laysOut: true, cancellationToken).ConfigureAwait(false);
            }

            _halfway = false;
            _gaveNothing = !_gavePage || (TakesBack && ++_layouts > 1);
            _gavePage = false;
            _ready = _failure is null && _away is not { Count: > 0 } && (_scratchBytes == 0 || _scratch is not null);
            Atomic.Write(ref _least, _present - LeftOpen);
        }
        finally
        {
            IsGiving = false;
            Engine.Forget(this);
        }
    }

    /// <summary>One call of the state's: true once it is all in pages, or failed, which its owner is told at its next step.</summary>
    private bool Lay()
    {
        _scratchUsed = 0;
        Wanted = 0;
        try
        {
            if (_user.ToPages(new Step(this)))
            {
                return true;
            }

            return Wanted > 0 ? false : throw new InvalidOperationException("A state stopped laying itself out in pages with no page refused.");
        }
        catch (Exception failure)
        {
            _failure = ExceptionDispatchInfo.Capture(failure);
            return true;
        }
    }

    /// <summary>
    /// Takes hold of the space beside others who read its blocks as this one does, if nobody else has it: within a step of
    /// another state's, for as long as that lasts. It is counted as a step under way.
    /// </summary>
    internal bool TryShare()
    {
        int state = Volatile.Read(ref _state);
        while (state != Held)
        {
            int seen = Interlocked.CompareExchange(ref _state, state == AtRest ? Shared : state + 1, state);
            if (seen == state)
            {
                return true;
            }

            state = seen;
        }

        return false;
    }

    /// <summary>One of those who share the space (<see cref="TryShare"/>) reads it no more.</summary>
    internal void EndShare()
    {
        int state = Volatile.Read(ref _state);
        while (state > Shared)
        {
            int seen = Interlocked.CompareExchange(ref _state, state - 1, state);
            if (seen == state)
            {
                return;
            }

            state = seen;
        }

        // The last, and nobody comes in between: one who did would have been seen.
        if (Interlocked.CompareExchange(ref _state, AtRest, Shared) != Shared)
        {
            EndShare();
            return;
        }

        if (Volatile.Read(ref _doomed) != 0)
        {
            Dispose();
        }

        Engine.StepEnded(Work, 0);
    }

    /// <summary>
    /// <see cref="Dispose()"/>, once <paramref name="letGo"/> gave what <paramref name="owner"/> keeps in the space back to the
    /// pool, for the next query, if nobody lays it out meanwhile. Whether it did: otherwise it goes with who does.
    /// </summary>
    internal bool Dispose<T>(T owner, Action<T> letGo)
    {
        bool isHeld = TryHold();
        if (isHeld)
        {
            letGo(owner);
            LetGo();
        }

        Dispose();
        return isHeld;
    }

    /// <summary>Lets go of a space <see cref="TryHold"/> gave.</summary>
    internal void EndHold() => LetGo();

    /// <summary>Lets go of the space, then of its memory if it was disposed meanwhile (<see cref="Dispose"/>).</summary>
    private void LetGo()
    {
        Interlocked.Exchange(ref _state, AtRest);
        if (Volatile.Read(ref _doomed) != 0)
        {
            Dispose();
        }
    }

    /// <summary><paramref name="size"/> bytes go from the credit to the blocks, or come back.</summary>
    private void Cut(long size)
    {
        Debug.Assert(size <= _credit, "More bytes cut into blocks than were taken.");
        _credit -= size;
        Atomic.Write(ref _present, _present + size);
    }

    /// <summary>A place for <paramref name="bytes"/>; its number and its turn.</summary>
    private uint Put(byte[]? bytes)
    {
        int at = 0;
        if (_free is null || !_free.TryPop(out at))
        {
            if (_placed == 1 << Block.PlaceBits)
            {
                throw new InvalidOperationException("A workspace holds a million blocks at most: states that small share one, a piece each.");
            }

            if (_placed == _places.Length)
            {
                Array.Resize(ref _places, Math.Max(8, _placed * 2));
            }

            at = _placed++;
        }

        ref Place place = ref _places[at];
        place.Bytes = bytes;
        return (place.Turn << Block.PlaceBits) | (uint)at;
    }

    /// <summary>Takes <paramref name="block"/>'s bytes out of its place, which serves again under another turn.</summary>
    private byte[] Out(Block block)
    {
        ref Place place = ref _places[block.Place];
        if (place.Turn != block.Turn || place.Bytes is not { } bytes)
        {
            ThrowReturned();
            return [];
        }

        Leave(block.Place);
        return bytes;
    }

    /// <summary>The place <paramref name="at"/> is free, and serves again under another turn.</summary>
    private void Leave(int at)
    {
        ref Place place = ref _places[at];
        place.Bytes = null;
        place.Turn = (place.Turn + 1) & (uint.MaxValue >> Block.PlaceBits);
        (_free ??= new Stack<int>()).Push(at);
    }

    private static void ThrowReturned() => throw new InvalidOperationException("The block was returned, or never rented.");

    /// <summary>The space as an account.</summary>
    private sealed class SpaceAccount(Workspace space) : MemoryAccount
    {
        internal override long Limit => space.Work.Limit;

        internal override bool TryTake(long bytes) => space.TryTake(bytes);

        internal override bool TrySpare(long bytes) => space.TryStock(bytes) && space.TryTake(bytes);

        internal override void Give(long bytes) => space.Give(bytes);

        internal override VortexMemoryException HeapRefused(long bytes)
        {
            _ = space.HeapRefused(bytes);
            return Refused(bytes);
        }

        internal override VortexMemoryException Refused(long bytes) =>
            new VortexMemoryException(string.Create(CultureInfo.InvariantCulture, $"A state of {space.Present:N0} bytes waits for room for {bytes:N0} more."))
            {
                Asked = bytes,
            };
    }

    /// <summary>Where a block lies, and the turn that tells it from those before it at the same place.</summary>
    private struct Place
    {
        internal byte[]? Bytes;
        internal uint Turn;
    }

    /// <summary>A page received while it lay on disk.</summary>
    private readonly record struct AwayPage(int Place, PageAddress Address, int Used);
}
