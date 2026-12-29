using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Arrays;
using Vorticity.Execution;
using Vorticity.Writing;

namespace Vorticity.Aggregating;

/// <summary>
/// The batches of a result its question holds in memory until they are read. A reader that has one in hand may take its time
/// over it, or never come back: once another question needs the memory, this one goes on without its reader, sets the rows
/// left aside on the scratch and gives back what it held (<see cref="UnreadRows"/>).
/// </summary>
internal abstract class ResultBatches : IAsyncEnumerator<RecordBatch>
{
    private RecordBatch? _given;
    private UnreadRows? _unread;

    /// <summary>The batch the reader has in hand, valid until the next <see cref="MoveNextAsync"/>.</summary>
    public RecordBatch Current => _given ?? throw new InvalidOperationException("The stream has no current batch.");

    /// <summary>What the question holds its result under; null before it ran, and once it holds nothing of it any more.</summary>
    private protected abstract QueryMemory? Memory { get; }

    /// <summary>What holds the rest of the result, when it is not <see cref="Memory"/>: the pass a <c>Distinct</c> tells its values from.</summary>
    internal virtual QueryMemory? Holder => Memory;

    /// <summary>Whether the pass counts itself among the work that goes on while its next batch is awaited.</summary>
    internal virtual bool GoesOnByItself => false;

    /// <summary>The batch the question built last.</summary>
    internal abstract RecordBatch Built { get; }

    internal abstract VortexSession Session { get; }

    internal abstract VortexSchema Schema { get; }

    /// <summary>The most rows of a batch.</summary>
    internal abstract int BatchRows { get; }

    internal abstract CancellationToken CancellationToken { get; }

    /// <summary>The next batch built, as <see cref="Built"/>; false past the last, everything held given back.</summary>
    internal abstract ValueTask<bool> BuildAsync();

    /// <summary>The batch built last left to its reader with what it lies in, which goes once disposed: the next is built elsewhere.</summary>
    internal abstract IDisposable? Leave();

    /// <summary>The question stopped, and all it holds given back.</summary>
    private protected abstract ValueTask LetGoAsync();

    /// <summary>Moves to the next batch.</summary>
    /// <returns>Whether there is one.</returns>
    public ValueTask<bool> MoveNextAsync()
    {
        if (_unread is { } unread && !unread.ReadsOn())
        {
            return ComeBackAsync(unread);
        }

        return ReadOnAsync();
    }

    [AsyncMethodBuilder(typeof(KeptAsyncMethodBuilder<>))]
    private async ValueTask<bool> ReadOnAsync() => Give(await BuildAsync().ConfigureAwait(false) ? Built : null);

    private async ValueTask<bool> ComeBackAsync(UnreadRows unread) => Give(await unread.NextAsync().ConfigureAwait(false));

    private bool Give(RecordBatch? batch)
    {
        _given = batch;
        if (batch is null)
        {
            return false;
        }

        if (_unread is null && Memory is { } memory)
        {
            _unread = new UnreadRows(this, memory);
        }

        _unread?.Wait();
        return true;
    }

    public async ValueTask DisposeAsync()
    {
        _given = null;
        if (_unread is { } unread)
        {
            await unread.StopAsync().ConfigureAwait(false);
        }

        await LetGoAsync().ConfigureAwait(false);
    }
}

/// <summary>A stream of batches whose reader may be left the last one, for the stream to go on without it.</summary>
internal interface ILeavesBatches
{
    /// <summary>The batch given last left to its reader with what it lies in, which goes once disposed: the next is built elsewhere.</summary>
    IDisposable? Leave();
}

/// <summary>A batch left to its reader, and what it lies in: given back once the reader is done with it.</summary>
internal sealed class LeftBatch(RecordBatch? batch, StructStore? store, CanonicalArena? arena, IDisposable? under = null) : IDisposable
{
    public void Dispose()
    {
        batch?.Dispose();
        store?.Release();
        arena?.Reset();
        under?.Dispose();
    }
}

/// <summary>
/// The rows of a result its reader has not read: held by the question that found them until its budget lacks the room for
/// another's, then set aside on the scratch by the question itself, which goes on without its reader (<see cref="TryGoOn"/>).
/// The reader keeps the batch it has in hand, and reads those set aside when it comes back, then the rest as before.
/// </summary>
/// <remarks>
/// <para>
/// A question that waits for its reader does nothing that gives memory back: four readers that stopped held a budget of
/// 4 MiB between them, and no question after them answered under it.
/// </para>
/// <para>
/// It goes on until its last row, or until its reader comes back: a reader that is slow and not gone has it set aside no more
/// than what it built meanwhile. Asked by the question at the head of the budget's line, once nothing else goes on that would
/// make its room, never before: most readers come back before another question lacks memory.
/// </para>
/// </remarks>
internal sealed class UnreadRows
{
    private readonly ResultBatches _result;
    private readonly QueryMemory _memory;
    private readonly WeakReference<UnreadRows> _known;
    private readonly Lock _gate = new Lock();

    // The reader has a batch in hand, and the question has more to give: it may be asked to go on.
    private bool _waits;

    // The question going on without its reader until the signal closes, and whether the reader is back.
    private LaneSignal<bool>? _stopped;
    private Task? _going;
    private volatile bool _wanted;

    // The batch the reader had in hand as the question went on; the rows set aside since, in turn, and what they are counted
    // under; whether the question built its last; and what it failed of.
    private IDisposable? _left;
    private readonly Queue<RowsAside> _aside = [];
    private QueryMemory? _own;
    private bool _ended;
    private bool _full;
    private ExceptionDispatchInfo? _failure;

    // The rows given so far, and the view a batch read back is given through, its rows counted after them.
    private long _rows;
    private RecordBatch? _view;

    internal UnreadRows(ResultBatches result, QueryMemory memory)
    {
        _result = result;
        _memory = memory;
        Budget = memory.Budget;
        _known = new WeakReference<UnreadRows>(this);
        Budget.Read(_known);
    }

    /// <summary>The budget the result is held under.</summary>
    internal QueryMemoryBudget Budget { get; }

    /// <summary>The bytes the question holds while it waits for its reader; 0 when it does not, or has nothing more to give.</summary>
    internal long Waiting
    {
        get
        {
            lock (_gate)
            {
                return _waits ? _result.Holder?.HeldWhole ?? 0 : 0;
            }
        }
    }

    /// <summary>The reader has a batch in hand.</summary>
    internal void Wait()
    {
        RecordBatch given = _result.Current;
        _rows = given.StartRow + given.RowCount;
        lock (_gate)
        {
            _waits = !_ended && !_full;
        }
    }

    /// <summary>The reader is back: whether it reads on from the question itself, which did not go on meanwhile and set nothing aside.</summary>
    internal bool ReadsOn()
    {
        lock (_gate)
        {
            _waits = false;
            _wanted = true;
            return _going is null && _aside.Count == 0 && !_ended;
        }
    }

    /// <summary>The next batch for a reader that is back: those set aside first, then those the question builds; null past the last.</summary>
    internal async ValueTask<RecordBatch?> NextAsync()
    {
        await CameBackAsync().ConfigureAwait(false);
        _failure?.Throw();
        CancellationToken cancellationToken = _result.CancellationToken;
        _view?.Dispose();
        while (_aside.TryPeek(out RowsAside? aside))
        {
            if (await aside.NextAsync(cancellationToken).ConfigureAwait(false) is { } batch)
            {
                if (_view is null)
                {
                    _view = batch.Rebased(_rows);
                }
                else
                {
                    _view.RebindRebased(batch, _rows);
                }

                return _view;
            }

            _ = _aside.Dequeue();
            await aside.DisposeAsync().ConfigureAwait(false);
        }

        if (_ended)
        {
            LetOwnGo();
            return null;
        }

        return await _result.BuildAsync().ConfigureAwait(false) ? _result.Built : null;
    }

    /// <summary>What the question does without its reader awaited, and the batch it left the reader given back.</summary>
    private async ValueTask CameBackAsync()
    {
        if (_going is not null)
        {
            await Execution.HeldLane.AwaitAsync(_stopped!.WaitAsync()).ConfigureAwait(false);
            _going = null;
        }

        _left?.Dispose();
        _left = null;
    }

    /// <summary>The reader leaves: the question stopped where it was, the rows set aside deleted.</summary>
    internal async ValueTask StopAsync()
    {
        _ = ReadsOn();
        Budget.Unread(_known);
        await CameBackAsync().ConfigureAwait(false);
        _view?.Dispose();
        while (_aside.TryDequeue(out RowsAside? aside))
        {
            await aside.DisposeAsync().ConfigureAwait(false);
        }

        LetOwnGo();
    }

    private void LetOwnGo()
    {
        _own?.Dispose();
        _own = null;
    }

    /// <summary>
    /// Has the question go on without its reader, among the work that goes on under its budget from now on; false when its
    /// reader came back first, or it has nothing more to give.
    /// </summary>
    internal bool TryGoOn()
    {
        lock (_gate)
        {
            if (!_waits)
            {
                return false;
            }

            _waits = false;
            _wanted = false;
            _stopped ??= new LaneSignal<bool>();
            _stopped.Reset();
            QueryMemory.Doing running = _memory.Runs();
            if (ExecutionContext.IsFlowSuppressed())
            {
                _going = GoOnAsync(running);
                return true;
            }

            // Under the context of no question: the one that asks is another's.
            using (ExecutionContext.SuppressFlow())
            {
                _going = GoOnAsync(running);
            }

            return true;
        }
    }

    /// <summary>The rows built and set aside until the last, the reader back, or the scratch full; what fails is the reader's to meet.</summary>
    private async Task GoOnAsync(QueryMemory.Doing running)
    {
        await Lanes.LeaveFromTask();
        HeldLane lane = new HeldLane(_result.Session.Lanes);
        try
        {
            // It computes on a lane of its own, the reader's going with its steps: awaited holding nothing, as a step's is.
            await lane.EnterAsync(_result.CancellationToken).ConfigureAwait(false);
            HeldLane.MakeCurrent(lane);
            // The batch in hand is the question's own, but when it was read back.
            if (_aside.Count == 0)
            {
                _left = _result.Leave();
            }

            CancellationToken cancellationToken = _result.CancellationToken;
            QueryMemory own = _own ??= _memory.Beside();
            RowsAside aside = new RowsAside(_result.Session, _result.Schema, own, _result.BatchRows);
            _aside.Enqueue(aside);
            while (!_wanted && !_full)
            {
                ValueTask<bool> built = _result.BuildAsync();
                if (_result.GoesOnByItself)
                {
                    running.Dispose();
                    running = default;
                }

                if (!await built.ConfigureAwait(false))
                {
                    _ended = true;
                    break;
                }

                // One of the two always goes on, or the questions that wait would be served as if this one gave nothing more.
                QueryMemory.Doing setting = own.Runs();
                running.Dispose();
                try
                {
                    _full = !await aside.AddAsync(_result.Built, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    running = _memory.Runs();
                    setting.Dispose();
                }
            }

            using QueryMemory.Doing completing = own.Runs();
            _full |= !await aside.CompleteAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception failure)
        {
            _failure = ExceptionDispatchInfo.Capture(failure);
        }
        finally
        {
            running.Dispose();
            lane.Exit();
            _stopped!.Set(true);
        }
    }
}
