using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Arrays;
using Vorticity.Execution;
using Vorticity.File;
using Vorticity.Parquet.Codecs;

namespace Vorticity.Parquet.Reading;

/// <summary>
/// A row group's batches decoded a field at a time ahead of the scan's read, by the loops of the scan's crew and by the read
/// itself: each field's batches one after the other, up to <see cref="Slots"/> batches past the last one the read released,
/// each into a context of its own, so that a batch no longer waits for the field that begins a page in it while the others
/// idle.
/// </summary>
/// <remarks>
/// <para>
/// A field decodes batch <c>j</c> into slot <c>j % Slots</c> once the read has released batch
/// <c>j - Slots</c>, the slot's last: the slot's context reset, and the pages its reader held for the
/// batches released given back. A loop takes a field it decoded last, of the earliest batch it has
/// one of, before another's: the field's dictionary and the blocks its contexts keep from batch to
/// batch lie in that thread's cache. Else it takes the field of the earliest batch that may run. The
/// read awaits every field of the batch it asks for, rethrows the first error one met, and
/// releases each batch as it asks for the next.
/// </para>
/// <para>
/// A batch's nodes reference their pages where they lie, so a reader holds the pages a batch retires
/// until the read releases it. A field of lists, maps or structs is one chain like a flat one, the
/// columns under it read together into the slot's context. The fields take part within a row group
/// read in place, every batch of which is released before the group ends: the batches the page index
/// leaves, each field stepping over those it rules out before each of its own.
/// </para>
/// <para>
/// A work of the crew, offered for as many turns as fields may run, up to <c>lanes</c> at once: a turn is a loop's, on a lane
/// it holds, and decodes fields while one may run, leaving room between two of them for the pages that wait. The read
/// decodes the fields of the batch it waits for itself while no loop took them, so that it never waits on a lane. A field
/// whose next batch begins in a page a loop still decompresses is put aside until that page is done, which makes it runnable
/// again: no lane is held for it meanwhile.
/// </para>
/// <para>
/// No thread waits. The read awaits its batch (<see cref="WaitAsync"/>) and the turns' end (<see cref="FinishAsync"/>),
/// the pipeline itself the source of what it awaits, and goes on on the pool once the loop that completes it gave its lane
/// back.
/// </para>
/// </remarks>
internal sealed class FieldPipeline : CrewWork, IDisposable
{
    /// <summary>The batches of a field decoded ahead of the read's, the one it holds included.</summary>
    internal const int Slots = 2;

    // What the read awaits: a batch's slot, every field of it decoded; the turns' end; or nothing.
    private const int Nothing = -1;
    private const int Ending = -2;

    private readonly FieldReader[] _readers;
    private readonly PageLanes? _pages;
    private readonly LaneCrew _crew;

    /// <summary>The turns that run at once at most.</summary>
    private readonly int _most;
    private readonly ScanContext[] _contexts;
    private readonly int[] _nodes;
    private readonly int[] _next;
    private readonly bool[] _idle;

    /// <summary>Per field, the managed thread that decoded it last, which takes it again first.</summary>
    private readonly int[] _thread;
    private readonly int[] _pending = new int[Slots];
    private readonly ExceptionDispatchInfo?[] _errors = new ExceptionDispatchInfo?[Slots];

    /// <summary>The first error a field met, after which its later batches are not decoded: any batch awaited then rethrows it.</summary>
    private ExceptionDispatchInfo? _failed;
    private readonly List<int> _runnable = [];
    private readonly object _gate = new();

    /// <summary>The turns offered to the crew and not yet claimed, and those a loop runs.</summary>
    private int _offered;
    private int _running;
    private int _batches;

    /// <summary>Per batch of the row group, the rows its fields step over before it, pruned, and its own.</summary>
    private (int Skip, int Rows)[] _steps = [];
    private int _released;
    private bool _stopping;

    // What the read awaits, closed past the gate by whichever makes it due: a loop's turn, once the loop gave its lane back,
    // or the loop that finishes the page the last field aside waited for. The read goes on on the pool: on the loop's thread,
    // it held the loop until the consumer of the batch awaited again, and the fields of the next batch waited for it.
    private readonly LaneSignal<int> _ready = new LaneSignal<int>();
    private int _awaited = Nothing;

    // What a turn that made the read due completes it with, once its loop gave its lane back (Signal).
    private int _dueSlot;
    private ExceptionDispatchInfo? _dueError;

    /// <summary>The fields put aside until a loop finishes the page their next batch begins in.</summary>
    private int _parked;

    /// <summary>Per field, what makes it runnable again once that page is done.</summary>
    private readonly Action[] _resume;

    /// <summary>
    /// A pipeline of <paramref name="readers"/>, one a field, on <paramref name="lanes"/> turns of <paramref name="crew"/>'s
    /// at most, which run the pages <paramref name="pages"/> queues ahead before the fields, their contexts' blocks counted
    /// for <paramref name="account"/>, the scan's.
    /// </summary>
    internal FieldPipeline(FieldReader[] readers, VortexReadOptions options, int lanes, PageLanes? pages, LaneCrew crew, Buffers.MemoryAccount account)
    {
        _readers = readers;
        _pages = pages;
        _most = lanes;
        _crew = crew;
        _contexts = new ScanContext[readers.Length * Slots];
        for (int i = 0; i < _contexts.Length; i++)
        {
            _contexts[i] = DetachedContexts.Shared.RentDetached(options, account);
        }

        _nodes = new int[readers.Length * Slots];
        _next = new int[readers.Length];
        _idle = new bool[readers.Length];
        _thread = new int[readers.Length];
        _resume = new Action[readers.Length];
        for (int field = 0; field < readers.Length; field++)
        {
            int resumed = field;
            _resume[field] = () => Resume(resumed);
        }
    }

    /// <summary>
    /// Starts the decode of the readers' next batches, each the rows its fields step over first,
    /// pruned, and its own, in <paramref name="steps"/>: the read then asks for batches 0, 1 and on.
    /// </summary>
    internal void Start(ReadOnlySpan<(int Skip, int Rows)> steps)
    {
        int offer;
        lock (_gate)
        {
            if (_steps.Length < steps.Length)
            {
                _steps = new (int Skip, int Rows)[steps.Length];
            }

            steps.CopyTo(_steps);
            _batches = steps.Length;
            _released = -1;
            _stopping = false;
            _failed = null;
            for (int slot = 0; slot < Slots; slot++)
            {
                _pending[slot] = slot < _batches ? _readers.Length : 0;
                _errors[slot] = null;
            }

            for (int field = 0; field < _readers.Length; field++)
            {
                _readers[field].HoldRetired(true);
                _next[field] = 0;
                _idle[field] = false;
                if (_batches > 0)
                {
                    _runnable.Add(field);
                }
            }

            offer = Offers();
        }

        Offer(offer);
    }

    /// <summary>
    /// Completes once every field of batch <paramref name="batch"/> is decoded, with the slot its nodes lie in; rethrows
    /// the first error a field met. The read decodes itself the fields of the batch no loop took, and completes then with
    /// no async state; else it awaits the loops at work on the others, a field decoded or one put aside for its page.
    /// </summary>
    internal ValueTask<int> WaitAsync(int batch, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        int slot = batch % Slots;
        return TryDecodeOwn(slot, out int ready) ? new ValueTask<int>(ready) : _ready.ResultAsync();
    }

    /// <summary>
    /// The read's own decode of what batch slot <paramref name="slot"/> waits for, the fields no loop took: whether the batch
    /// is ready then, its slot in <paramref name="ready"/>; else what the read awaits is set. Every field of the batch not
    /// decoded is a loop's then, which holds a lane: one decoding it, or one decompressing the page it was put aside for,
    /// which takes its turn as the page is done.
    /// </summary>
    private bool TryDecodeOwn(int slot, out int ready)
    {
        int thread = Environment.CurrentManagedThreadId;
        while (true)
        {
            int field;
            lock (_gate)
            {
                if (_pending[slot] == 0 || _failed is not null)
                {
                    if (_pending[slot] > 0)
                    {
                        _failed!.Throw();
                    }

                    _errors[slot]?.Throw();
                    ready = slot;
                    return true;
                }

                field = _stopping ? -1 : Take(thread);
                if (field < 0)
                {
                    _ready.Reset();
                    _awaited = slot;
                    ready = -1;
                    return false;
                }
            }

            if (!Park(field))
            {
                _ = Decode(field, thread, turn: false);
            }
        }
    }

    /// <summary>Field <paramref name="field"/>'s node in slot <paramref name="slot"/>, and the context whose arena holds it.</summary>
    internal int Node(int field, int slot, out ScanContext context)
    {
        context = _contexts[(field * Slots) + slot];
        return _nodes[(field * Slots) + slot];
    }

    /// <summary>Releases batch <paramref name="batch"/>, dead: its slot is free for the batch <see cref="Slots"/> on.</summary>
    internal void Release(int batch)
    {
        int offer;
        lock (_gate)
        {
            int slot = batch % Slots;
            _released = batch;
            _errors[slot] = null;
            if (batch + Slots < _batches)
            {
                _pending[slot] = _readers.Length;
            }

            for (int field = 0; field < _idle.Length; field++)
            {
                if (_idle[field] && _next[field] <= batch + Slots)
                {
                    _idle[field] = false;
                    _runnable.Add(field);
                }
            }

            offer = Offers();
        }

        Offer(offer);
    }

    /// <summary>
    /// Ends the decode: the turns running awaited, and the fields put aside, then the fields' pages held given back. Every
    /// batch the read asked for must be released first.
    /// </summary>
    internal ValueTask FinishAsync()
    {
        lock (_gate)
        {
            // The turns offered and not yet claimed are refused as a loop comes to them (TryClaim).
            _stopping = true;
            _runnable.Clear();
            _offered = 0;
            if (_running > 0 || _parked > 0)
            {
                _ready.Reset();
                _awaited = Ending;
                return EndAsync(_ready.ResultAsync());
            }
        }

        _crew.TryWithdraw(this);
        Ended();
        return default;
    }

    private async ValueTask EndAsync(ValueTask<int> turns)
    {
        await turns.ConfigureAwait(false);
        _crew.TryWithdraw(this);
        Ended();
    }

    /// <summary>The fields' pages held given back, no loop at work.</summary>
    private void Ended()
    {
        foreach (FieldReader reader in _readers)
        {
            reader.ReleaseHeld();
            reader.HoldRetired(false);
        }
    }

    public void Dispose()
    {
        foreach (ScanContext context in _contexts)
        {
            DetachedContexts.Shared.Return(context);
        }
    }

    /// <summary>A turn for a loop, under the crew's lock, while one is offered: none once the decode ends.</summary>
    internal override bool TryClaim(out bool more, out long ticket)
    {
        ticket = 0;
        lock (_gate)
        {
            if (_stopping || _offered <= 0)
            {
                _offered = 0;
                more = false;
                return false;
            }

            _offered--;
            _running++;
            more = _offered > 0;
            return true;
        }
    }

    /// <summary>
    /// A loop's turn: the fields of the earliest batches decoded, a batch at a time, while one may run and no page waits for
    /// a loop, the next taken in the same turn of the gate as the last one ends. Whether it made the read due, which the loop
    /// completes once it gave its lane back (<see cref="Signal"/>).
    /// </summary>
    internal override bool Run(long ticket)
    {
        int thread = Environment.CurrentManagedThreadId;
        int field;
        lock (_gate)
        {
            field = _stopping ? -1 : Take(thread);
        }

        bool due = false;
        while (field >= 0)
        {
            // A field whose next batch begins in a page a loop still decompresses waits aside for it, holding no lane, and the
            // turn takes another.
            if (Park(field))
            {
                lock (_gate)
                {
                    field = _stopping || _pages?.Waiting == true ? -1 : Take(thread);
                }

                continue;
            }

            (field, due) = Decode(field, thread, turn: true);
            if (due)
            {
                break;
            }
        }

        int offer;
        lock (_gate)
        {
            _running--;
            if (!due && Due(out int slot, out ExceptionDispatchInfo? error))
            {
                due = true;
                _dueSlot = slot;
                _dueError = error;
            }

            offer = Offers();
        }

        Offer(offer);
        return due;
    }

    /// <summary>Completes what the read awaits, once the loop whose turn made it due gave its lane back.</summary>
    internal override void Signal() => Complete(_dueSlot, _dueError);

    /// <summary>
    /// Under the gate: whether what the read awaits is due, cleared then, with the slot it completes with or the error it
    /// rethrows.
    /// </summary>
    private bool Due(out int slot, out ExceptionDispatchInfo? error)
    {
        slot = _awaited;
        error = null;
        if (slot >= 0)
        {
            if (_pending[slot] > 0 && _failed is null)
            {
                return false;
            }

            error = _pending[slot] > 0 ? _failed : _errors[slot];
        }
        else if (slot != Ending || _running > 0 || _parked > 0)
        {
            return false;
        }

        _awaited = Nothing;
        return true;
    }

    /// <summary>Completes what the read awaits, past the gate.</summary>
    private void Complete(int slot, ExceptionDispatchInfo? error)
    {
        if (error is not null)
        {
            _ready.Fail(error.SourceException);
        }
        else
        {
            _ready.Set(slot);
        }
    }

    /// <summary>
    /// Puts field <paramref name="field"/> aside when its next batch begins in a page a loop still decompresses, the read
    /// being unable to await it: runnable again once the page is done (<see cref="Resume"/>). Whether it did.
    /// </summary>
    private bool Park(int field)
    {
        if (_pages is null)
        {
            return false;
        }

        FieldReader reader = _readers[field];
        (int skip, int rows) = _steps[_next[field]];
        if (reader.Unready(skip + rows) is not { } page)
        {
            return false;
        }

        // Counted aside before the loop can finish and resume it.
        lock (_gate)
        {
            _parked++;
        }

        if (page.OnFinished(_resume[field]))
        {
            reader.Columns[0].Counters?.AddAwaited();
            return true;
        }

        // Done meanwhile: the field goes now.
        lock (_gate)
        {
            _parked--;
        }

        return false;
    }

    /// <summary>
    /// The page field <paramref name="field"/> was put aside for is done, on the thread of the loop that decompressed it: the
    /// field runnable again, unless the decode ends, and offered to the crew, whose loop takes the turn as it leaves the page
    /// with its lane, if no other did first. The end of the decode completes here, the last field aside resumed.
    /// </summary>
    private void Resume(int field)
    {
        int offer;
        bool due;
        int slot;
        ExceptionDispatchInfo? error;
        lock (_gate)
        {
            _parked--;
            if (!_stopping)
            {
                _runnable.Add(field);
            }

            due = Due(out slot, out error);
            offer = Offers();
        }

        Offer(offer);
        if (due)
        {
            Complete(slot, error);
        }
    }

    /// <summary>
    /// Decodes field <paramref name="field"/>'s next batch into its slot, then makes it runnable again, or idle until a release.
    /// On a loop's <paramref name="turn"/>, the field the turn takes next in the same turn of the gate, or -1 when none may run
    /// or pages wait for a loop, which go first; and whether the decode made the read due, which ends the turn.
    /// </summary>
    private (int Next, bool Due) Decode(int field, int thread, bool turn)
    {
        int batch = _next[field];
        int slot = batch % Slots;
        FieldReader reader = _readers[field];
        ScanContext context = _contexts[(field * Slots) + slot];
        (int skip, int rows) = _steps[batch];
        ExceptionDispatchInfo? error = null;
        try
        {
            // The slot's batch before was released: its arena reset, and the pages it held given back.
            reader.Begin(batch, Volatile.Read(ref _released));
            context.ResetBatch();
            if (skip > 0)
            {
                // The batches the page index ruled out before this one: stepped over, whole pages unread.
                reader.Skip(context, skip);
            }

            _nodes[(field * Slots) + slot] = reader.Read(context, rows);
        }
        catch (Exception exception)
        {
            error = ExceptionDispatchInfo.Capture(exception);
        }

        int offer;
        int next = -1;
        bool due = false;
        lock (_gate)
        {
            _next[field] = batch + 1;
            if (error is not null)
            {
                _errors[slot] ??= error;
                _failed ??= error;
            }
            else if (batch + 1 < _batches)
            {
                if (batch + 1 <= _released + Slots)
                {
                    _runnable.Add(field);
                }
                else
                {
                    _idle[field] = true;
                }
            }

            _pending[slot]--;
            if (turn)
            {
                // The turn that makes what the read awaits due completes it once its loop gave its lane back, holding no field
                // meanwhile.
                if (Due(out int ready, out ExceptionDispatchInfo? failed))
                {
                    due = true;
                    _dueSlot = ready;
                    _dueError = failed;
                }
                else if (!_stopping && _pages?.Waiting != true)
                {
                    next = Take(thread);
                }
            }

            offer = Offers();
        }

        Offer(offer);
        return (next, due);
    }

    /// <summary>
    /// The runnable field the turn on <paramref name="thread"/> decodes next, or -1; under the gate: one
    /// it decoded last, of the earliest batch it has one of, else the field of the earliest batch.
    /// </summary>
    private int Take(int thread)
    {
        int at = -1;
        int mine = -1;
        for (int i = 0; i < _runnable.Count; i++)
        {
            if (at < 0 || _next[_runnable[i]] < _next[_runnable[at]])
            {
                at = i;
            }

            if (_thread[_runnable[i]] == thread && (mine < 0 || _next[_runnable[i]] < _next[_runnable[mine]]))
            {
                mine = i;
            }
        }

        if (mine >= 0)
        {
            at = mine;
        }

        if (at < 0)
        {
            return -1;
        }

        int field = _runnable[at];
        _thread[field] = thread;
        _runnable[at] = _runnable[^1];
        _runnable.RemoveAt(_runnable.Count - 1);
        return field;
    }

    /// <summary>
    /// The turns to offer the crew for the runnable fields, under the gate: as many as fields no turn offered already will
    /// take, the turns running and offered at most <see cref="_most"/>. None once the decode ends.
    /// </summary>
    private int Offers()
    {
        if (_stopping)
        {
            return 0;
        }

        int offer = Math.Min(_most - _running - _offered, _runnable.Count - _offered);
        if (offer <= 0)
        {
            return 0;
        }

        _offered += offer;
        return offer;
    }

    /// <summary>Offers <paramref name="turns"/> turns to the crew, past the gate: an offer may wake a loop, which the gate would be held for.</summary>
    private void Offer(int turns)
    {
        if (turns > 0)
        {
            _crew.Offer(this, turns);
        }
    }
}
