using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Buffers;
using Vorticity.Execution;

namespace Vorticity.Paging;

/// <summary>
/// The memory of a lane that cannot go to disk: the segments it reads, the batch it decodes, the batch it hands over. Its
/// blocks are at addresses that do not move, and whoever reads them gives them back, on any flow.
/// </summary>
/// <remarks>
/// <para>
/// Nothing is counted ahead: a block is counted as it is taken (<see cref="Account"/>). One that finds no room fails the
/// attempt, whose blocks go back as it unwinds; the lane then waits, holding nothing, for all the attempt had and what it
/// lacked (<see cref="FitAsync"/>), and makes it again. An attempt may ask for more than the last one, never for the same
/// again: it ends, or it asks for more than the memory has, and its lane cuts it.
/// </para>
/// <para>
/// The rooms of every lane together keep to half of the memory, since they cannot go, unless nobody else has anything to
/// give back. What a room gave and nobody returned when it closes is its reader's: it is no longer counted.
/// </para>
/// <para>
/// A writer's lane cannot go back on a chunk half encoded. Whoever drives it has the bytes whose size it knows lent ahead,
/// and waits for them between two chunks (<see cref="StockAsync"/>); what the lane takes past them, it takes
/// (<see cref="Owing"/>), and the next wait lasts until it is back.
/// </para>
/// </remarks>
internal sealed class Room : MemoryHolder, IDisposable
{
    // Over what follows; never held while the engine is called, which takes it under its own.
    private readonly Lock _gate = new Lock();

    // What the blocks out hold, what is there for the next ones, and what a second attempt keeps of both until it ends.
    private long _out;
    private long _credit;
    private long _kept;

    // What was lent ahead of blocks whose size is known, until those who asked for it are done: the credit is kept at that.
    private long _stocked;

    // What the attempt that was refused needs in all; 0 when none was.
    private long _need;
    private bool _closed;

    /// <summary>A room of <paramref name="work"/> (<see cref="Work.OpenRoom"/>), empty.</summary>
    internal Room(Work work)
        : base(work)
    {
        Account = new RoomAccount(this, RoomUse.Attempt);
    }

    private RoomAccount? _ahead;
    private RoomAccount? _owing;

    /// <summary>What the lane's blocks are charged to.</summary>
    internal MemoryAccount Account { get; }

    /// <summary>
    /// What is made ready ahead of the lane's reader is charged to, on other lanes: refused, it stops, and its reader makes it
    /// in its turn. Nobody waits for what it lacked.
    /// </summary>
    internal MemoryAccount Ahead => _ahead ??= new RoomAccount(this, RoomUse.Ahead);

    /// <summary>
    /// What cannot stop halfway is charged to: it is refused nothing. What it takes past the memory, whose every other holder
    /// waits meanwhile, is what the chunk under way needs beyond the bytes lent for it (<see cref="TryStock"/>).
    /// </summary>
    internal MemoryAccount Owing => _owing ??= new RoomAccount(this, RoomUse.Owing);

    /// <summary>
    /// Lets go of what was made ready ahead of the reader, who makes it again: called by whoever lacks the room, on any flow,
    /// at any time. Null when there is never any.
    /// </summary>
    internal Action? LetAheadGo { get; set; }

    /// <summary>Whether something was made ready ahead since it was last let go of.</summary>
    internal bool HasAhead => LetAheadGo is not null && Volatile.Read(ref _hasAhead);

    private bool _hasAhead;

    /// <summary>What the lane made last is ahead of its reader: whoever lacks the room may have it let go of.</summary>
    internal void HoldAhead() => Volatile.Write(ref _hasAhead, true);

    /// <summary>Lets go of what was made ready ahead, for the engine.</summary>
    internal void DropAhead()
    {
        Volatile.Write(ref _hasAhead, false);
        LetAheadGo?.Invoke();
    }

    /// <summary>The bytes the engine counts for it: its blocks out, and what is left for the next ones. Under the engine's lock.</summary>
    internal long Held { get; set; }

    /// <summary>The bytes of its blocks out.</summary>
    internal long Out => Atomic.Read(in _out);

    /// <summary>Whether an attempt was refused a block since the last <see cref="FitAsync"/>: it is to be made again, whole.</summary>
    internal bool IsRefused => Atomic.Read(in _need) != 0;

    /// <summary>Whether what it holds stays for as long as its work: no one waits for it to come back.</summary>
    internal bool IsKept { get; init; }

    /// <summary>The attempt is done: what it was lent for all it needed and did not keep goes back.</summary>
    internal void Settle()
    {
        long over;
        lock (_gate)
        {
            _kept = 0;
            over = _closed ? 0 : Over();
        }

        LetGo(over);
    }

    /// <summary>
    /// Before an attempt, the first or one that was refused: waits for all the last one lacked. The attempt gave back all it
    /// had taken by then.
    /// </summary>
    /// <returns>
    /// <see langword="false"/> when the memory will never have that much, or has nobody left to wait for: what the lane does is
    /// to be cut, or fails (<see cref="TooMuch"/>).
    /// </returns>
    internal ValueTask<bool> FitAsync(CancellationToken cancellationToken)
    {
        long more;
        long over;
        Use();
        lock (_gate)
        {
            _kept = 0;
            if (_isHeapFull)
            {
                // Waited for, the same block would be refused again.
                _isHeapFull = false;
                return new ValueTask<bool>(false);
            }

            more = _need == 0 ? 0 : Work.InPages(_need) - _out - _credit;
            if (more <= 0)
            {
                Atomic.Write(ref _need, 0);
            }

            over = more <= 0 ? Over() : 0;
        }

        LetGo(over);
        return more <= 0 ? new ValueTask<bool>(true) : WaitAsync(cancellationToken);
    }

    /// <summary>
    /// <see cref="FitAsync"/> without waiting: whether the next attempt has all the last one lacked now. What a lane asks
    /// between two things it gives back itself, before it waits for others.
    /// </summary>
    internal bool TryFit()
    {
        long more;
        Use();
        lock (_gate)
        {
            _kept = 0;
            more = _need == 0 ? 0 : Work.InPages(_need) - _out - _credit;
            if (more <= 0)
            {
                Atomic.Write(ref _need, 0);
                return true;
            }
        }

        if (!Engine.TryTake(this, more))
        {
            return false;
        }

        lock (_gate)
        {
            _credit += more;
            _kept = _out + _credit;
            Atomic.Write(ref _need, 0);
        }

        return true;
    }

    /// <summary>What the attempt that was refused needs in all; 0 when none was.</summary>
    internal long Need => Atomic.Read(in _need);

    /// <summary>
    /// What <paramref name="attempt"/> gives, which takes its blocks from <see cref="Account"/> and gives back all it took when
    /// it is refused one: made again once the lane has waited for all it lacked.
    /// </summary>
    /// <exception cref="VortexMemoryException">The memory will never have as much as it asks for.</exception>
    internal ValueTask<T> DoAsync<T>(Func<T> attempt, CancellationToken cancellationToken) =>
        DoAsync(static attempt => attempt(), attempt, cancellationToken);

    /// <summary>
    /// <see cref="DoAsync{T}(Func{T}, CancellationToken)"/> of an attempt told what it is on, <paramref name="on"/>: nothing is
    /// allocated for it, a batch after the other.
    /// </summary>
    /// <exception cref="VortexMemoryException">The memory will never have as much as it asks for.</exception>
    internal async ValueTask<T> DoAsync<TOn, T>(Func<TOn, T> attempt, TOn on, CancellationToken cancellationToken)
    {
        while (await FitAsync(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                T done = attempt(on);
                Settle();
                return done;
            }
            catch (VortexMemoryException) when (IsRefused)
            {
                // Made again, once the lane has waited for all it lacked.
                continue;
            }
        }

        throw TooMuch();
    }

    /// <summary><see cref="DoAsync{T}(Func{T}, CancellationToken)"/> of an attempt that waits for others, a read or lanes beside it.</summary>
    /// <exception cref="VortexMemoryException">The memory will never have as much as it asks for.</exception>
    internal async ValueTask<T> DoAsync<T>(Func<CancellationToken, ValueTask<T>> attempt, CancellationToken cancellationToken)
    {
        while (await FitAsync(cancellationToken).ConfigureAwait(false))
        {
            try
            {
                T done = await attempt(cancellationToken).ConfigureAwait(false);
                Settle();
                return done;
            }
            catch (VortexMemoryException) when (IsRefused)
            {
                // Made again, once the lane has waited for all it lacked.
                continue;
            }
        }

        throw TooMuch();
    }

    /// <summary>
    /// The process's heap has no room for a block of <paramref name="bytes"/>, though the engine has: the attempt is one the memory
    /// will never have room for, as it is (<see cref="FitAsync"/>).
    /// </summary>
    private void HeapRefused(long bytes)
    {
        lock (_gate)
        {
            _isHeapFull = true;
            Atomic.Write(ref _need, Math.Max(_need, _out + bytes));
        }
    }

    // Whether the heap refused the last attempt what the engine had room for.
    private bool _isHeapFull;

    /// <summary>The next attempt is another one, smaller than the one refused: it waits for nothing the last one lacked.</summary>
    internal void Smaller() => Atomic.Write(ref _need, 0);

    /// <summary>
    /// Half of the <paramref name="rows"/> of the attempt just refused, which the memory will never have room for: the next one,
    /// of as many, waits for nothing that one lacked.
    /// </summary>
    /// <exception cref="VortexMemoryException">It was of one row, which nothing cuts.</exception>
    internal int Halve(int rows)
    {
        if (rows <= 1)
        {
            throw TooMuch();
        }

        Smaller();
        return rows / 2;
    }

    /// <summary>
    /// The attempt that was just refused cannot be cut: the failure that says so. Whoever catches it does something else, which
    /// waits for nothing this one lacked.
    /// </summary>
    internal VortexMemoryException TooMuch()
    {
        long need = Atomic.Read(in _need);
        Smaller();
        return Work.TooMuch("block that nothing cuts", need);
    }

    /// <summary>
    /// Has <paramref name="bytes"/> lent ahead of blocks of a known size, which take them first, until <see cref="Unstock"/>;
    /// false, and nothing lent, when there is no room for them now.
    /// </summary>
    internal bool TryStock(long bytes)
    {
        long more = Stock(bytes);
        if (more <= 0)
        {
            return true;
        }

        if (Engine.TryTake(this, more))
        {
            lock (_gate)
            {
                _credit += more;
            }

            return true;
        }

        Unstock(bytes);
        return false;
    }

    /// <summary><see cref="TryStock"/>, waiting for the room: one flow of the room's at a time. False when there will never be any.</summary>
    internal async ValueTask<bool> StockAsync(long bytes, CancellationToken cancellationToken)
    {
        if (TryStock(bytes))
        {
            return true;
        }

        Use();
        lock (_gate)
        {
            Wanted = Math.Max(Work.PageBytes, Work.InPages(_stocked + bytes - _credit));
        }

        if (!await Engine.TurnAsync(this, laysOut: false, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        lock (_gate)
        {
            // Kept by what it is lent for from now on, and not by an attempt.
            _kept = 0;
            _stocked += bytes;
        }

        return true;
    }

    /// <summary>The blocks <paramref name="bytes"/> were lent for are taken, or never will be: what is left of them goes back.</summary>
    internal void Unstock(long bytes)
    {
        long over;
        lock (_gate)
        {
            _stocked = Math.Max(0, _stocked - bytes);
            over = _closed ? 0 : Over();
        }

        LetGo(over);
    }

    /// <summary>Whether <paramref name="bytes"/> more fit now.</summary>
    internal bool HasRoomFor(long bytes) => Engine.HasRoomFor(this, bytes);

    /// <summary>Whether anyone, itself or another, waits for memory it may give back.</summary>
    internal bool IsShort => Engine.IsShort(Work);

    /// <summary>Notes <paramref name="bytes"/> more to keep, and tells how many of them the credit does not hold.</summary>
    private long Stock(long bytes)
    {
        lock (_gate)
        {
            _stocked += bytes;
            return _closed || _stocked <= _credit ? 0 : Work.InPages(_stocked - _credit);
        }
    }

    /// <summary>The engine lends <paramref name="bytes"/> more. Under its lock.</summary>
    internal void Grant(long bytes)
    {
        lock (_gate)
        {
            Wanted = 0;
            _credit += bytes;
            _kept = _out + _credit;
        }
    }

    /// <summary>Gives everything back; what is still out is its reader's from now on.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            _closed = true;
            _credit = 0;
        }

        Engine.End(this);
    }

    private async ValueTask<bool> WaitAsync(CancellationToken cancellationToken)
    {
        // What was lent to the last attempt goes back meanwhile: lanes that each kept theirs would wait for one another.
        long lent;
        lock (_gate)
        {
            lent = Math.Max(0, _credit - _stocked);
            _credit -= lent;
            Wanted = Math.Max(Work.PageBytes, Work.InPages(_need) - _out - _credit);
        }

        LetGo(lent);
        if (!await Engine.TurnAsync(this, laysOut: false, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        Atomic.Write(ref _need, 0);
        return true;
    }

    private bool TryTake(long bytes, RoomUse use)
    {
        long more;
        lock (_gate)
        {
            if (_closed || _credit >= bytes)
            {
                Cut(bytes);
                return true;
            }

            more = Work.InPages(bytes - _credit);
        }

        bool taken = Engine.TryTake(this, more);
        lock (_gate)
        {
            _credit += taken ? more : 0;
            if (_closed || _credit >= bytes)
            {
                Cut(bytes);
                return true;
            }

            if (use != RoomUse.Owing)
            {
                Atomic.Write(ref _need, use == RoomUse.Ahead ? _need : Math.Max(_need, _out + bytes));
                return false;
            }

            // Between the two locks, blocks came back or others left: what is lacked now.
            more = Work.InPages(bytes - _credit);
        }

        Engine.TakeOwing(this, more);
        lock (_gate)
        {
            _credit += more;
            Cut(bytes);
            return true;
        }
    }

    private void Cut(long bytes)
    {
        if (!_closed)
        {
            _credit -= bytes;
            Atomic.Write(ref _out, _out + bytes);
        }
    }

    private void Give(long bytes)
    {
        long over;
        lock (_gate)
        {
            if (_closed)
            {
                return;
            }

            Atomic.Write(ref _out, _out - bytes);
            _credit += bytes;
            over = Over();
        }

        LetGo(over);
    }

    /// <summary>
    /// Takes off the credit the whole pages the room can do without: past one, or all of them while others wait; but for what a
    /// second attempt keeps for itself, and what was lent ahead.
    /// </summary>
    private long Over()
    {
        long over = Math.Min(_credit - _stocked, _out + _credit - _kept);
        over -= Engine.IsShort(Work) ? 0 : Work.PageBytes;
        over = Math.Max(0, over - (over % Work.PageBytes));
        _credit -= over;
        return over;
    }

    /// <summary>
    /// What is there for its next blocks, but for what a second attempt keeps for itself and what was lent ahead, which it gives
    /// back. Under the engine's lock, for whoever lacks room.
    /// </summary>
    internal long GiveIdle()
    {
        lock (_gate)
        {
            long idle = _closed ? 0 : Math.Max(0, Math.Min(_credit - _stocked, _out + _credit - _kept));
            _credit -= idle;
            return idle;
        }
    }

    private void LetGo(long bytes)
    {
        if (bytes > 0)
        {
            Engine.Release(this, bytes);
        }
    }

    /// <summary>What a block that finds no room leads to.</summary>
    private enum RoomUse
    {
        /// <summary>Its attempt is made again, once there is.</summary>
        Attempt,

        /// <summary>It is not made ready ahead.</summary>
        Ahead,

        /// <summary>It is taken all the same.</summary>
        Owing,
    }

    /// <summary>What the lane's blocks are charged to.</summary>
    private sealed class RoomAccount(Room room, RoomUse use) : MemoryAccount
    {
        internal override long Limit => room.Work.Limit;

        internal override bool HasFree(long bytes) => room.Engine.HasFree(room.Work, bytes);

        internal override bool TryTake(long bytes)
        {
            if (use == RoomUse.Ahead && !Volatile.Read(ref room._hasAhead))
            {
                Volatile.Write(ref room._hasAhead, true);
            }

            return room.TryTake(bytes, use);
        }

        internal override bool TrySpare(long bytes) => room.TryTake(bytes, RoomUse.Ahead);

        internal override void Give(long bytes) => room.Give(bytes);

        internal override VortexMemoryException HeapRefused(long bytes)
        {
            room.HeapRefused(bytes);
            return Refused(bytes);
        }

        internal override VortexMemoryException Refused(long bytes) =>
            new VortexMemoryException(string.Create(
                CultureInfo.InvariantCulture,
                $"A block of {bytes:N0} bytes waits for room: the lane holds {room.Out:N0} already."))
            {
                Asked = bytes,
            };
    }
}
