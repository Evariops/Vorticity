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
/// </remarks>
internal sealed class Room : MemoryHolder, IDisposable
{
    // Over what follows; never held while the engine is called, which takes it under its own.
    private readonly Lock _gate = new Lock();

    // What the blocks out hold, what is there for the next ones, and what a second attempt keeps of both until it ends.
    private long _out;
    private long _credit;
    private long _kept;

    // What the attempt that was refused needs in all; 0 when none was.
    private long _need;
    private bool _closed;

    /// <summary>A room of <paramref name="work"/> (<see cref="Work.OpenRoom"/>), empty.</summary>
    internal Room(Work work)
        : base(work)
    {
        Account = new RoomAccount(this, isAhead: false);
        Ahead = new RoomAccount(this, isAhead: true);
    }

    /// <summary>What the lane's blocks are charged to.</summary>
    internal MemoryAccount Account { get; }

    /// <summary>
    /// What is made ready ahead of the lane's reader is charged to, on other lanes: refused, it stops, and its reader makes it
    /// in its turn. Nobody waits for what it lacked.
    /// </summary>
    internal MemoryAccount Ahead { get; }

    /// <summary>
    /// Lets go of what was made ready ahead of the reader, who makes it again: called by whoever lacks the room, on any flow,
    /// at any time. Null when there is never any.
    /// </summary>
    internal Action? LetAheadGo { get; set; }

    /// <summary>Whether something was made ready ahead since it was last let go of.</summary>
    internal bool HasAhead => LetAheadGo is not null && Volatile.Read(ref _hasAhead);

    private bool _hasAhead;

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
        lock (_gate)
        {
            _kept = 0;
            more = _need == 0 ? 0 : Work.InPages(_need) - _out - _credit;
            if (more <= 0)
            {
                Atomic.Write(ref _need, 0);
            }

            over = more <= 0 ? Over() : 0;
        }

        LetGo(over);
        return more <= 0 ? new ValueTask<bool>(true) : WaitAsync(more, cancellationToken);
    }

    /// <summary>
    /// What <paramref name="attempt"/> gives, which takes its blocks from <see cref="Account"/> and gives back all it took when
    /// it is refused one: made again once the lane has waited for all it lacked.
    /// </summary>
    /// <exception cref="VortexMemoryException">The memory will never have as much as it asks for.</exception>
    internal async ValueTask<T> DoAsync<T>(Func<T> attempt, CancellationToken cancellationToken)
    {
        while (await FitAsync(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (TryDo(attempt, out T done))
            {
                return done;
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
                return await attempt(cancellationToken).ConfigureAwait(false);
            }
            catch (VortexMemoryException) when (IsRefused)
            {
                // Made again, once the lane has waited for all it lacked.
            }
        }

        throw TooMuch();
    }

    /// <summary>The next attempt is another one, smaller than the one refused: it waits for nothing the last one lacked.</summary>
    internal void Smaller() => Atomic.Write(ref _need, 0);

    /// <summary>The attempt that was just refused cannot be cut: the failure that says so.</summary>
    internal VortexMemoryException TooMuch() => Work.TooMuch("block that nothing cuts", Atomic.Read(in _need));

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

    private bool TryDo<T>(Func<T> attempt, out T done)
    {
        try
        {
            done = attempt();
            return true;
        }
        catch (VortexMemoryException) when (IsRefused)
        {
            done = default!;
            return false;
        }
    }

    private async ValueTask<bool> WaitAsync(long more, CancellationToken cancellationToken)
    {
        Wanted = more;
        if (!await Engine.TurnAsync(this, laysOut: false, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        Atomic.Write(ref _need, 0);
        return true;
    }

    private bool TryTake(long bytes, bool spare)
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

            Atomic.Write(ref _need, spare ? _need : Math.Max(_need, _out + bytes));
            return false;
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
    /// second attempt keeps for itself.
    /// </summary>
    private long Over()
    {
        long over = Math.Min(_credit, _out + _credit - _kept);
        over -= Engine.IsShort(Work) ? 0 : Work.PageBytes;
        over = Math.Max(0, over - (over % Work.PageBytes));
        _credit -= over;
        return over;
    }

    private void LetGo(long bytes)
    {
        if (bytes > 0)
        {
            Engine.Release(this, bytes);
        }
    }

    /// <summary>What the lane's blocks are charged to.</summary>
    private sealed class RoomAccount(Room room, bool isAhead) : MemoryAccount
    {
        internal override bool TryTake(long bytes)
        {
            if (isAhead && !Volatile.Read(ref room._hasAhead))
            {
                Volatile.Write(ref room._hasAhead, true);
            }

            return room.TryTake(bytes, spare: isAhead);
        }

        internal override bool TrySpare(long bytes) => room.TryTake(bytes, spare: true);

        internal override void Give(long bytes) => room.Give(bytes);

        internal override VortexMemoryException Refused(long bytes) =>
            new VortexMemoryException(string.Create(
                CultureInfo.InvariantCulture,
                $"A block of {bytes:N0} bytes waits for room: the lane holds {room.Out:N0} already."))
            {
                Asked = bytes,
            };
    }
}
