using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Execution;

namespace Vorticity.Dataset;

internal sealed partial class DatasetScanBuilder
{
    /// <summary>
    /// This scan again, to read an object beside the others it reads: what a scan works out as it reads, each reader works
    /// out and keeps for itself. Called where nothing else runs on this scan but the caller, its walk.
    /// </summary>
    private DatasetScanBuilder Reader()
    {
        // What the reads of a question share they share here too.
        _ = Reads;
        DatasetScanBuilder reader = (DatasetScanBuilder)MemberwiseClone();
        reader._choosing = null;
        reader._scratch = null;
        reader._narrowing = null;
        return reader;
    }

    /// <summary>
    /// The objects a scan of rows reads, in the walk's order, each opened and positioned on its first batch: once the consumer
    /// has read a batch and asks on, the next ones ahead of their turn.
    /// </summary>
    /// <remarks>
    /// <para>
    /// An object of several batches decodes them on the scan's lanes, and one more is begun beside it. Objects of a batch or
    /// less, those a level 0 holds by the hundred, have nothing for a second lane to do: workers, each on a lane of the
    /// session's, take them one after another, as many as make the scan's degree with the consumer, where the objects were
    /// decoded in turn whatever the degree. The window starts at one object and doubles as the consumer comes back, up to
    /// twice the degree, so that a scan that stops at its first rows decodes few for nothing and a worker finds its next
    /// object begun.
    /// </para>
    /// <para>
    /// The walk goes on by itself while the window has room, and the consumer waits for it only when no object is begun. An
    /// object no worker has taken when its turn comes is the consumer's to read, and so are the next ones while a worker is
    /// still on the one it waits for: a consumer that holds a lane itself, where no other is free, reads them all and waits
    /// for none.
    /// </para>
    /// </remarks>
    private sealed class BatchesAhead : IAsyncDisposable
    {
        /// <summary>
        /// The most stored bytes of an object read beside others: twice the degree of them hold their batches decoded at once,
        /// and one of wide rows, however few, holds what a larger object does.
        /// </summary>
        private const long MostBriefBytes = 4L << 20;

        private readonly DatasetScanBuilder _scan;
        private readonly IAsyncEnumerator<PositionedObject> _walk;
        private readonly LaneBudget _lanes;
        private readonly CancellationTokenSource _stopped;

        // The objects begun and not taken, in the walk's order, and how many there are for the consumer to take, one more
        // once the walk has ended.
        private readonly Queue<Unit> _begun = new Queue<Unit>();
        private readonly SemaphoreSlim _ready = new SemaphoreSlim(0);
        private readonly Lock _gate = new Lock();

        // The walk's task, then the workers', one fewer than the scan's degree, the consumer reading too: each one's place is
        // another's once it ended.
        private readonly Task[] _flows;
        private readonly int _workers;

        // The readers no object uses, and the object the consumer reads.
        private readonly Stack<DatasetScanBuilder> _readers = new Stack<DatasetScanBuilder>();
        private Unit? _reading;

        // The most objects begun at once now; whether the consumer reads on.
        private int _most = 1;
        private bool _on;

        // Whether the walk goes on and whether it has ended, its failure when it did by one, and the object it stands on that
        // the window has no room for.
        private bool _walks;
        private bool _ended;
        private ExceptionDispatchInfo? _failure;
        private Unit? _next;

        internal BatchesAhead(DatasetScanBuilder scan, IAsyncEnumerator<PositionedObject> walk, CancellationToken cancellationToken)
        {
            _scan = scan;
            _walk = walk;
            scan._taken = 0;
            _lanes = scan._dataset.Session.Lanes;
            _workers = scan.ScanDegree - 1;
            _flows = new Task[1 + _workers];
            Array.Fill(_flows, Task.CompletedTask);
            _stopped = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        }

        /// <summary>The consumer reads past the scan's first batch: the next objects are begun, when the options have it read ahead.</summary>
        internal void ReadOn()
        {
            if (!_on && _scan._options.Prefetch > 0)
            {
                _on = true;
                Begin();
            }
        }

        /// <summary>The batches of the walk's next object, the caller's to dispose before it asks for the next; null past the last.</summary>
        internal async ValueTask<ObjectBatches?> NextAsync()
        {
            lock (_gate)
            {
                if (_reading is { } read)
                {
                    _reading = null;
                    _readers.Push(read.Reader);
                }
            }

            Begin();
            await Execution.HeldLane.AwaitAsync(new ValueTask(_ready.WaitAsync(_stopped.Token))).ConfigureAwait(false);
            Unit? next;
            bool taken;
            lock (_gate)
            {
                if (!_begun.TryDequeue(out next))
                {
                    // The walk's end, told once, stays told.
                    _ready.Release();
                    _failure?.Throw();
                    return null;
                }

                _reading = next;
                Volatile.Write(ref _scan._taken, _scan._taken + 1);
                taken = next.Taken;
                next.Taken = true;
                _most = Math.Min(_most * 2, _workers == 0 ? 1 : 2 * (_workers + 1));
            }

            if (_on)
            {
                Begin();
            }

            if (!taken)
            {
                return await PositionedAsync(next).ConfigureAwait(false);
            }

            // A worker is on it: the consumer reads one nobody took rather than wait, whose turn comes soon.
            while (!next.IsRead && TakeOne() is { } other)
            {
                await other.ReadAsync(PositionedAsync(other)).ConfigureAwait(false);
            }

            return await next.ResultAsync().ConfigureAwait(false);
        }

        /// <summary>Whether an object is read in one batch, or nearly: no more rows than a batch the reader decodes at once.</summary>
        private static bool IsBrief(ObjectEntry entry) =>
            entry.PhysicalRows <= Scanning.SplitPlan.DefaultBatchRows && entry.Bytes <= MostBriefBytes;

        /// <summary>Has the walk go on, unless it does, has ended, or stands on an object there is no room for.</summary>
        private void Begin()
        {
            lock (_gate)
            {
                if (_walks || _ended || !HasRoom(_next))
                {
                    return;
                }

                _walks = true;
            }

            _flows[0] = WalkAsync();
        }

        /// <summary>
        /// Whether <paramref name="next"/>, not known yet when null, may be begun now: alone, beside the one the consumer
        /// reads once it reads on, or beside others then when all of them are brief. Under the gate.
        /// </summary>
        private bool HasRoom(Unit? next) =>
            (_begun.Count == 0 && (_on || _reading is null))
            || (_on && _begun.Count < _most && _begun.Peek().Brief && next?.Brief != false);

        /// <summary>The walk, until it ends or the window is full: the one flow that works on the scan itself.</summary>
        private async Task WalkAsync()
        {
            try
            {
                while (true)
                {
                    if (_next is null)
                    {
                        // A consumer that may stop at the object it reads has the walk look for no other: it would open some.
                        lock (_gate)
                        {
                            if (!_on && !HasRoom(null))
                            {
                                _walks = false;
                                return;
                            }
                        }

                        if (!await _walk.MoveNextAsync().ConfigureAwait(false))
                        {
                            End(null);
                            return;
                        }

                        PositionedObject held = _walk.Current;
                        if (_scan.Covered(held) == 0)
                        {
                            continue;
                        }

                        // Its open, when the scan's opener began it, is the unit's from here: the walk gives back what nobody
                        // took once it goes on.
                        _next = new Unit(held, IsBrief(held.Entry), _scan._opener?.TakeAsync(held.Entry));
                    }

                    // An object that is not brief, or that no worker reads, begins on this flow, its batches on the scan's lanes.
                    Unit next = _next;
                    bool begins;
                    lock (_gate)
                    {
                        if (!HasRoom(next))
                        {
                            _walks = false;
                            return;
                        }

                        next.Reader = _readers.TryPop(out DatasetScanBuilder? reader) ? reader : _scan.Reader();
                        next.Open = _begun.Count + 1 + (_reading is null ? 0 : 1);
                        next.Taken = begins = _on && (!next.Brief || _workers == 0);
                        _next = null;
                        _begun.Enqueue(next);
                        if (_on && next.Brief)
                        {
                            Employ();
                        }
                    }

                    if (begins)
                    {
                        next.Begin(PositionedAsync(next));
                    }

                    _ready.Release();
                }
            }
            catch (Exception failure)
            {
                End(ExceptionDispatchInfo.Capture(failure));
            }
        }

        private void End(ExceptionDispatchInfo? failure)
        {
            lock (_gate)
            {
                _failure = failure;
                _ended = true;
                _walks = false;
            }

            _ready.Release();
        }

        /// <summary>
        /// Starts one more worker when fewer run than there may be and a lane is free, which it takes as it starts: one that
        /// finds none then ends, the objects left to the others and to the consumer. Under the gate.
        /// </summary>
        private void Employ()
        {
            int place = Array.FindIndex(_flows, 1, static worker => worker.IsCompleted);
            if (place > 0 && Lanes.Start(_lanes, 1, _ => WorkAsync()) is [Task started])
            {
                _flows[place] = started;
            }
        }

        /// <summary>A worker: the objects begun that nobody took, the first of them first, until it finds none.</summary>
        private async ValueTask WorkAsync()
        {
            while (TakeOne() is { } next)
            {
                await next.ReadAsync(PositionedAsync(next)).ConfigureAwait(false);
            }
        }

        /// <summary>The first of the objects begun that nobody took, which the caller reads; null for none, or once the scan is called off.</summary>
        private Unit? TakeOne()
        {
            lock (_gate)
            {
                if (!_stopped.IsCancellationRequested)
                {
                    foreach (Unit begun in _begun)
                    {
                        if (!begun.Taken)
                        {
                            begun.Taken = true;
                            return begun;
                        }
                    }
                }

                return null;
            }
        }

        /// <summary>The object of <paramref name="unit"/>, opened and positioned on its first batch.</summary>
        private async ValueTask<ObjectBatches> PositionedAsync(Unit unit)
        {
            Task<ObjectLease>? opened = unit.Opened;
            unit.Opened = null;
            IAsyncEnumerator<RecordBatch> batches = unit.Reader.RowsAsync(unit.Held, unit.Open, _stopped.Token, opened).GetAsyncEnumerator(_stopped.Token);
            try
            {
                return new ObjectBatches(batches, await batches.MoveNextAsync().ConfigureAwait(false));
            }
            catch
            {
                await batches.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        /// <summary>
        /// Calls off the walk, the workers and the objects begun nobody took, and waits for them: they hold rows nobody asked
        /// for, and whatever their open met is not the scan's answer.
        /// </summary>
        public async ValueTask DisposeAsync()
        {
            await _stopped.CancelAsync().ConfigureAwait(false);

            // The walk and the workers keep their failures: their tasks never carry one.
            await Task.WhenAll(_flows).ConfigureAwait(false);
            if (_next is { } unread)
            {
                await unread.GiveBackAsync().ConfigureAwait(false);
            }

            while (_begun.TryDequeue(out Unit? left))
            {
                await left.GiveBackAsync().ConfigureAwait(false);
            }

            _stopped.Dispose();
            _ready.Dispose();
        }

        /// <summary>An object being read: its batches as the dataset's rows, positioned on the first one when <paramref name="Any"/>.</summary>
        internal readonly record struct ObjectBatches(IAsyncEnumerator<RecordBatch> Batches, bool Any);

        /// <summary>An object of the walk, <paramref name="held"/>, brief or not, with its open when the scan's opener began it.</summary>
        private sealed class Unit(PositionedObject held, bool brief, Task<ObjectLease>? opened)
        {
            // The read a worker took the object for, closed as it ends, and the one the walk began, kept until it is awaited.
            private readonly LaneSignal<ObjectBatches> _read = new LaneSignal<ObjectBatches>();
            private Begun<ObjectBatches> _begun;

            internal PositionedObject Held => held;

            internal bool Brief => brief;

            /// <summary>The open to take over, null for none or once taken.</summary>
            internal Task<ObjectLease>? Opened { get; set; } = opened;

            /// <summary>The scan that reads the object, its own while it does.</summary>
            internal DatasetScanBuilder Reader { get; set; } = null!;

            /// <summary>How many objects are open with this one, itself included.</summary>
            internal int Open { get; set; }

            /// <summary>Whether a worker, the walk or the consumer took the object, which nobody else reads then. Under the gate.</summary>
            internal bool Taken { get; set; }

            /// <summary>Whether the read a worker took the object for has ended.</summary>
            internal bool IsRead => _read.IsClosed;

            /// <summary>What the read a worker or the walk took the object for gave, awaited once, without the lane of the flow that awaits it.</summary>
            internal ValueTask<ObjectBatches> ResultAsync() => Execution.HeldLane.AwaitAsync(_begun.IsHeld ? _begun.TakeAsync() : _read.ResultAsync());

            /// <summary>Has the object's read end as <paramref name="reading"/> ends, its failure for whoever reaches the object.</summary>
            internal async ValueTask ReadAsync(ValueTask<ObjectBatches> reading)
            {
                try
                {
                    _read.Set(await reading.ConfigureAwait(false));
                }
                catch (Exception failure)
                {
                    _read.Fail(failure);
                }
            }

            /// <summary>Keeps <paramref name="reading"/>, the object's read, which goes on beside the walk that began it.</summary>
            internal void Begin(ValueTask<ObjectBatches> reading) => _begun.Keep(reading);

            /// <summary>Gives back what the unread object holds: its open, or the batches its read is on.</summary>
            internal async ValueTask GiveBackAsync()
            {
                if (Opened is { } opened)
                {
                    await ObjectOpener.GiveBackAsync(opened).ConfigureAwait(false);
                }

                if (!Taken)
                {
                    return;
                }

                Task<ObjectBatches> read = ResultAsync().AsTask();
                await ((Task)read).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                if (read.IsCompletedSuccessfully)
                {
                    await (await read.ConfigureAwait(false)).Batches.DisposeAsync().ConfigureAwait(false);
                }

                VortexTelemetry.Ended(read, "dataset.read_ahead");
            }
        }
    }
}
