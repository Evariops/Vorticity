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
/// A field is a chain of batches, but for those a scan's filter reads when it reads others past them
/// (<see cref="FilterFirst"/>): these make one chain together, the first, which decodes them for the
/// batches the page index leaves and judges the filter on each. A batch it keeps no row of takes no
/// slot: the chain decodes the next one in its place, and the other fields' chains, which know their
/// next batch once the filter kept it, step over its rows.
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

    /// <summary>The first chain when the fields the filter reads go before the others.</summary>
    private const int Judging = 0;

    private readonly FieldReader[] _readers;
    private readonly int[] _every;
    private readonly PageLanes? _pages;
    private readonly LaneCrew _crew;

    /// <summary>The turns that run at once at most.</summary>
    private readonly int _most;
    private readonly ScanContext[] _contexts;
    private readonly int[] _nodes;
    private readonly int[] _next;
    private readonly bool[] _idle;

    /// <summary>The fields the filter reads and the filter, judged by the first chain; null while each field is a chain of its own.</summary>
    private FilterFirst? _first;

    /// <summary>The chains, and per chain the field it decodes, but for the first when it judges.</summary>
    private int _chains;
    private readonly int[] _fieldOf;

    /// <summary>Per field, its chain.</summary>
    private readonly int[] _chainOf;

    /// <summary>Per field, the node of the batch being judged: the first chain's alone.</summary>
    private readonly int[] _judged;

    /// <summary>Per chain, the managed thread that decoded it last, which takes it again first.</summary>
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

    /// <summary>The batches the page index leaves, and how many the first chain has judged: every one while no chain judges.</summary>
    private BatchStep[] _steps = [];
    private int _stepCount;
    private int _judgedSteps;

    /// <summary>The rows judged and kept none of since the last batch kept, and those pruned among them: the other fields step over them.</summary>
    private int _owed;

    /// <summary>The batches the read asks for, those the filter kept a row of, as far as they are known.</summary>
    private BatchStep[] _batches = [];
    private int _batchCount;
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

    /// <summary>The chains put aside until a loop finishes the page their next batch begins in.</summary>
    private int _parked;

    /// <summary>Per chain, what makes it runnable again once that page is done.</summary>
    private readonly Action[] _resume;

    /// <summary>
    /// A pipeline of <paramref name="readers"/>, one a field, on <paramref name="lanes"/> turns of <paramref name="crew"/>'s
    /// at most, which run the pages <paramref name="pages"/> queues ahead before the fields, their contexts' blocks counted
    /// for <paramref name="account"/>, the scan's.
    /// </summary>
    internal FieldPipeline(FieldReader[] readers, VortexReadOptions options, int lanes, PageLanes? pages, LaneCrew crew, Buffers.MemoryAccount account)
    {
        _readers = readers;
        _every = new int[readers.Length];
        for (int field = 0; field < _every.Length; field++)
        {
            _every[field] = field;
        }

        _pages = pages;
        _most = lanes;
        _crew = crew;
        _contexts = new ScanContext[readers.Length * Slots];
        for (int i = 0; i < _contexts.Length; i++)
        {
            _contexts[i] = DetachedContexts.Shared.RentDetached(options, account);
        }

        _nodes = new int[readers.Length * Slots];
        _judged = new int[readers.Length];
        _fieldOf = new int[readers.Length];
        _chainOf = new int[readers.Length];
        _next = new int[readers.Length];
        _idle = new bool[readers.Length];
        _thread = new int[readers.Length];
        _resume = new Action[readers.Length];
        for (int chain = 0; chain < readers.Length; chain++)
        {
            int resumed = chain;
            _resume[chain] = () => Resume(resumed);
        }
    }

    /// <summary>
    /// Starts the decode of the readers' next batches, <paramref name="steps"/>, one at least: the read then asks for batches
    /// 0, 1 and on. Those <paramref name="first"/> keeps a row of alone when it is given, its other fields stepping over
    /// <paramref name="owed"/> rows its own have passed.
    /// </summary>
    internal void Start(ReadOnlySpan<BatchStep> steps, FilterFirst? first, int owed)
    {
        int offer;
        lock (_gate)
        {
            if (_steps.Length < steps.Length)
            {
                _steps = new BatchStep[steps.Length];
                _batches = new BatchStep[steps.Length];
            }

            _first = first;
            _chains = 0;
            if (first is not null)
            {
                _chains = 1;
                foreach (int field in first.Fields)
                {
                    _chainOf[field] = Judging;
                }
            }

            foreach (int field in first?.Others ?? _every)
            {
                _fieldOf[_chains] = field;
                _chainOf[field] = _chains++;
            }

            steps.CopyTo(_steps);
            _stepCount = steps.Length;
            _owed = owed;
            if (first is null)
            {
                steps.CopyTo(_batches);
                _judgedSteps = _stepCount;
                _batchCount = _stepCount;
            }
            else
            {
                _judgedSteps = 0;
                _batchCount = 0;
            }

            _released = -1;
            _stopping = false;
            _failed = null;
            for (int slot = 0; slot < Slots; slot++)
            {
                _pending[slot] = MayExist(slot) ? _chains : 0;
                _errors[slot] = null;
            }

            foreach (FieldReader reader in _readers)
            {
                reader.StartHolding();
            }

            for (int chain = 0; chain < _chains; chain++)
            {
                _next[chain] = 0;
                Queue(chain);
            }

            offer = Offers();
        }

        Offer(offer);
    }

    /// <summary>Whether the read may be handed batch <paramref name="batch"/>: known, or a batch the first chain may yet keep. Under the gate.</summary>
    private bool MayExist(int batch) => batch < _batchCount || _judgedSteps < _stepCount;

    /// <summary>
    /// Makes chain <paramref name="chain"/>, which holds no turn, runnable, or idle until a release or a batch kept makes it so. Under the gate.
    /// </summary>
    private void Queue(int chain)
    {
        bool known = Judges(chain) ? _judgedSteps < _stepCount : _next[chain] < _batchCount;
        _idle[chain] = !known || _next[chain] > _released + Slots;
        if (!_idle[chain])
        {
            _runnable.Add(chain);
        }
    }

    /// <summary>Makes runnable the idle chains whose next batch is known and whose slot is free. Under the gate.</summary>
    private void QueueIdle()
    {
        for (int chain = 0; chain < _chains; chain++)
        {
            if (_idle[chain])
            {
                Queue(chain);
            }
        }
    }

    /// <summary>Whether chain <paramref name="chain"/> decodes the fields the filter reads, and judges it.</summary>
    private bool Judges(int chain) => chain == Judging && _first is not null;

    /// <summary>
    /// Completes once every field of batch <paramref name="batch"/> is decoded, with the slot its nodes lie in, or once it is
    /// known that the row group has no such batch (<see cref="TryBatch"/>); rethrows the first error a field met. The read
    /// decodes itself the fields of the batch no loop took, and completes then with no async state; else it awaits the loops
    /// at work on the others, a field decoded or one put aside for its page.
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
            int chain;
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

                chain = _stopping ? -1 : Take(thread);
                if (chain < 0)
                {
                    _ready.Reset();
                    _awaited = slot;
                    ready = -1;
                    return false;
                }
            }

            if (!Park(chain))
            {
                _ = Decode(chain, thread, turn: false);
            }
        }
    }

    /// <summary>
    /// Batch <paramref name="batch"/>, once awaited: false when the row group has none, the filter having kept no row of the
    /// batches past the last one read.
    /// </summary>
    internal bool TryBatch(int batch, out BatchStep step)
    {
        lock (_gate)
        {
            bool exists = batch < _batchCount;
            step = exists ? _batches[batch] : default;
            return exists;
        }
    }

    /// <summary>Field <paramref name="field"/>'s node in slot <paramref name="slot"/>, and the context whose arena holds it.</summary>
    internal int Node(int field, int slot, out ScanContext context)
    {
        context = _contexts[(_chainOf[field] * Slots) + slot];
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
            _pending[slot] = MayExist(batch + Slots) ? _chains : 0;
            QueueIdle();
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
            reader.StopHolding();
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
        int chain;
        lock (_gate)
        {
            chain = _stopping ? -1 : Take(thread);
        }

        bool due = false;
        while (chain >= 0)
        {
            // A field whose next batch begins in a page a loop still decompresses waits aside for it, holding no lane, and the
            // turn takes another.
            if (Park(chain))
            {
                lock (_gate)
                {
                    chain = _stopping || _pages?.Waiting == true ? -1 : Take(thread);
                }

                continue;
            }

            (chain, due) = Decode(chain, thread, turn: true);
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
    /// Puts chain <paramref name="chain"/> aside when its next batch begins in a page a loop still decompresses, the read
    /// being unable to await it: runnable again once the page is done (<see cref="Resume"/>). Whether it did.
    /// </summary>
    private bool Park(int chain)
    {
        if (_pages is null)
        {
            return false;
        }

        if (Unready(chain) is not { } page)
        {
            return false;
        }

        // Counted aside before the loop can finish and resume it.
        lock (_gate)
        {
            _parked++;
        }

        if (page.OnFinished(_resume[chain]))
        {
            _readers[0].Columns[0].Counters?.AddAwaited();
            return true;
        }

        // Done meanwhile: the field goes now.
        lock (_gate)
        {
            _parked--;
        }

        return false;
    }

    /// <summary>The page decompressing ahead, not yet decompressed, that chain <paramref name="chain"/>'s next batch begins in; null for none.</summary>
    private LaneWork? Unready(int chain)
    {
        if (!Judges(chain))
        {
            BatchStep batch = _batches[_next[chain]];
            return _readers[_fieldOf[chain]].Unready(batch.Skip + batch.Rows);
        }

        BatchStep step = _steps[_judgedSteps];
        foreach (int field in _first!.Fields)
        {
            if (_readers[field].Unready(step.Skip + step.Rows) is { } page)
            {
                return page;
            }
        }

        return null;
    }

    /// <summary>
    /// The page chain <paramref name="chain"/> was put aside for is done, on the thread of the loop that decompressed it: the
    /// chain runnable again, unless the decode ends, and offered to the crew, whose loop takes the turn as it leaves the page
    /// with its lane, if no other did first. The end of the decode completes here, the last chain aside resumed.
    /// </summary>
    private void Resume(int chain)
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
                _runnable.Add(chain);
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
    /// Decodes chain <paramref name="chain"/>'s next batch into its slot, then makes it runnable again, or idle until a release.
    /// On a loop's <paramref name="turn"/>, the chain the turn takes next in the same turn of the gate, or -1 when none may run
    /// or pages wait for a loop, which go first; and whether the decode made the read due, which ends the turn.
    /// </summary>
    private (int Next, bool Due) Decode(int chain, int thread, bool turn)
    {
        int batch = _next[chain];
        int slot = batch % Slots;
        ScanContext context = _contexts[(chain * Slots) + slot];
        bool judges = Judges(chain);
        bool kept = true;
        ExceptionDispatchInfo? error = null;
        try
        {
            // The slot's batch before was released, or kept no row: its arena reset, and the pages it held given back.
            long released = Volatile.Read(ref _released);
            context.ResetBatch();
            if (judges)
            {
                kept = Judge(context, batch, released);
            }
            else
            {
                int field = _fieldOf[chain];
                BatchStep step = _batches[batch];
                if (_first is { } first)
                {
                    // Its next pages decompressed ahead while the filter keeps most batches, else as each is read.
                    _readers[field].ReadAhead(first.MostlyKeeps);
                }

                _nodes[(field * Slots) + slot] = Read(field, context, batch, released, step);
            }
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
            if (error is not null)
            {
                _next[chain] = batch + 1;
                _errors[slot] ??= error;
                _failed ??= error;
                _pending[slot]--;
            }
            else
            {
                if (kept)
                {
                    _next[chain] = batch + 1;
                    _pending[slot]--;
                }

                if (judges)
                {
                    Judged(kept);
                }

                Queue(chain);
            }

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
    /// Field <paramref name="field"/>'s node of batch <paramref name="batch"/>, <paramref name="step"/>, decoded into
    /// <paramref name="context"/>: the rows no field reads before it, pruned or kept none of, stepped over, whole pages unread.
    /// </summary>
    private int Read(int field, ScanContext context, int batch, long released, BatchStep step)
    {
        FieldReader reader = _readers[field];
        reader.BeginBatch(batch, released);
        if (step.Skip > 0)
        {
            reader.Skip(context, step.Skip);
        }

        return reader.Read(context, step.Rows);
    }

    /// <summary>
    /// The first chain's step: the fields the filter reads decoded for the next batch the page index leaves, as batch
    /// <paramref name="batch"/> of the read's, and the filter judged on them; whether it keeps a row.
    /// </summary>
    private bool Judge(ScanContext context, int batch, long released)
    {
        FilterFirst first = _first!;
        BatchStep step = _steps[_judgedSteps];
        int slot = batch % Slots;
        foreach (int field in first.Fields)
        {
            int node = Read(field, context, batch, released, step);
            _judged[field] = node;
            _nodes[(field * Slots) + slot] = node;
        }

        return first.Judge(context.Canonical, _judged, step.Rows, slot);
    }

    /// <summary>
    /// Under the gate, the first chain having judged its step: a batch of the read's when the filter <paramref name="kept"/> a
    /// row of it, which the other fields decode after the rows they owe; else rows they owe. Past the last step, the read's
    /// batches are known, and it awaits none past them.
    /// </summary>
    private void Judged(bool kept)
    {
        BatchStep step = _steps[_judgedSteps++];
        _owed = checked(_owed + step.Skip);
        if (kept)
        {
            _batches[_batchCount++] = step with { Skip = _owed };
            _owed = 0;
        }
        else
        {
            _owed = checked(_owed + step.Rows);
        }

        if (_judgedSteps == _stepCount)
        {
            for (int batch = _batchCount; batch <= _released + Slots; batch++)
            {
                _pending[batch % Slots] = 0;
            }
        }

        if (kept)
        {
            QueueIdle();
        }
    }

    /// <summary>
    /// The runnable chain the turn on <paramref name="thread"/> decodes next, or -1; under the gate: one
    /// it decoded last, of the earliest batch it has one of, else the chain of the earliest batch.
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

        int chain = _runnable[at];
        _thread[chain] = thread;
        _runnable[at] = _runnable[^1];
        _runnable.RemoveAt(_runnable.Count - 1);
        return chain;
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

/// <summary>
/// A batch of a row group to decode: the rows its fields step over first, its own, and where it starts in the group.
/// </summary>
internal readonly record struct BatchStep(int Skip, int Rows, long Start);
