using System;
using System.Runtime;
using System.Threading;
using Vorticity.Buffers;
using Vorticity.Execution;
using Vorticity.Paging;

namespace Vorticity;

/// <summary>
/// The memory the work of the sessions that share it may hold at once: the segments their scans read and
/// the batches built from them, the tables of their queries' groups, lane by lane, and the pages they set
/// aside; given as a session's <see cref="VortexSessionOptions.JobMemoryBudget"/>, what its
/// writers and its datasets' background work hold. A host makes one and gives it to each session it
/// shares through <see cref="VortexSessionOptions.MemoryBudget"/>; a session given none shares the
/// process's, whose ceiling is what the process's limit leaves past the rest of its memory.
/// </summary>
/// <remarks>
/// <para>
/// A query takes its memory under its budget's ceiling and under the process's: the sum of the ceilings the host
/// sets may pass its limits, the process's ceiling stays the last guard, and no ceiling is ever passed. While there is
/// room, everything stays in memory. A query that finds none waits for what the others give back, and what can leave the
/// memory goes to the scratch, the largest first: it goes slower, and does not fail. Only one value, or one block of a
/// file, that the whole budget has no room for fails, with a <see cref="VortexMemoryException"/> that says how many bytes
/// it takes, everything the query held given back.
/// </para>
/// <para>
/// The budget belongs to the host: a session disposed leaves it to the sessions that share it. The batch a query's caller
/// reads is counted until the caller comes back for the next, or lets it go.
/// </para>
/// </remarks>
public sealed class QueryMemoryBudget
{
    /// <summary>The least a budget may be, 4 MiB: what one query gets on with, one lane of it, slowly.</summary>
    internal const long LeastBytes = 4L << 20;

    /// <summary>
    /// The share of a container's limit, one in this many, the process keeps as a margin: what the container uses past
    /// its last reading, a timer's period at most. What no work and no holder of kept memory counted grew by 155 MiB
    /// in a second at most, while a backlog compacted under 2 GiB, whose eighth is 256 MiB, and by 150 MiB under 4 GiB
    /// (measured 2026-11-16).
    /// </summary>
    private const int ContainerMarginShare = 8;

    /// <summary>
    /// How often the process's budget reads its container's memory again, in milliseconds: within a second, what nothing
    /// counts grows by less than the margin (<see cref="ContainerMarginShare"/>, measured 2026-11-16).
    /// </summary>
    internal const int ContainerReadMilliseconds = 1_000;

    // What the process used against its limit at the last reading: a container's, or the limit the host set or the
    // machine's memory, with what leaves the process no more room than the machine has (VortexMemory.Weigh); null when
    // nothing tells it but the collector.
    private static ContainerMemory? s_reading = VortexMemory.Read();

    /// <summary>
    /// The share of the process's limit, one in this many, the jobs' own budget holds by default (<see cref="Jobs"/>). A
    /// backlog of 9 million metric records compacted in 6 jobs and 60 s under 2 GiB at a half, 10 jobs and 68 s at a third;
    /// under 4 GiB, 3 jobs and 50 s, 5 jobs and 60 s. The whole limit made one job of 41 s under 4 GiB but 7 jobs and 93 s
    /// under 2 GiB, the rest of the process held in what the collector leaves: a host whose process runs jobs alone gives
    /// them more through <see cref="VortexSessionOptions.JobMemoryBudget"/> from 4 GiB up (measured 2026-11-16).
    /// </summary>
    internal const int JobsShare = 2;

    // What the process's own knows of the rest of its heap; null for any other.
    private readonly ProcessHeap? _heap;

    // One full collection at a time, whoever asks for it.
    private readonly Lock _collecting = new Lock();

    // The full collections that had run when one the budget asked for took too little to be worth it; -1 before one did.
    private int _futile = -1;

    // What the process's container uses past its heap, or its machine outside one, as last read, and the timer that reads it.
    private long _beside;
    private Timer? _containerTimer;

    /// <summary>
    /// A budget of <paramref name="ceilingBytes"/>, 4 MiB at least, under the process's own. What the sessions that share it
    /// hold never passes it.
    /// </summary>
    /// <param name="ceilingBytes">The bytes the work under it holds at most.</param>
    /// <exception cref="ArgumentOutOfRangeException">Fewer than 4 MiB, what one query gets on with.</exception>
    public QueryMemoryBudget(long ceilingBytes)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(ceilingBytes, LeastBytes);
        Engine = Process.Engine;
        Ceiling = new MemoryCeiling(ceilingBytes, Process.Ceiling);
    }

    /// <summary>A budget of <paramref name="ceilingBytes"/> under <paramref name="above"/>, which stands for the process's in tests.</summary>
    internal QueryMemoryBudget(long ceilingBytes, QueryMemoryBudget above)
    {
        Engine = above.Engine;
        Ceiling = new MemoryCeiling(ceilingBytes, above.Ceiling);
    }

    /// <summary>A budget apart from the process's, of pages of <paramref name="pageBytes"/>: for tests, whose memories are small.</summary>
    internal QueryMemoryBudget(long ceilingBytes, int pageBytes)
    {
        Engine = new MemoryEngine(ceilingBytes, pageBytes);
        Ceiling = Engine.Top;
    }

    /// <summary>The jobs' own, a share of the process's limit, whatever that becomes.</summary>
    private QueryMemoryBudget(QueryMemoryBudget process, int share)
    {
        Engine = process.Engine;
        Ceiling = new ShareCeiling(share, process.Ceiling);
    }

    /// <summary>The process's own, whose ceiling moves with the rest of its heap.</summary>
    private QueryMemoryBudget()
    {
        ProcessCeiling ceiling = new ProcessCeiling(this);
        _heap = new ProcessHeap(ceiling);
        Ceiling = ceiling;
        Engine = new MemoryEngine(ceiling);
        if (Volatile.Read(ref s_reading) is not null)
        {
            Watch();
        }
    }

    /// <summary>The ceiling the work under the budget is held to.</summary>
    internal MemoryCeiling Ceiling { get; }

    /// <summary>The engine that lends the memory, one for the process.</summary>
    internal MemoryEngine Engine { get; }

    /// <summary>
    /// Reads again what the process uses against its limit, once the host set one (<see cref="VortexMemory.SetLimit"/>), and
    /// from then on each second: the process's own budget alone.
    /// </summary>
    internal void ReadMemory()
    {
        Volatile.Write(ref s_reading, VortexMemory.Read());
        if (_heap is not null && Volatile.Read(ref s_reading) is not null)
        {
            Watch();
        }
    }

    /// <summary>
    /// Reads the process's memory now, and starts the timer that reads it again off the threads that take memory, once. Made with
    /// no flow of the thread that starts it: its locals are no business of the timer's.
    /// </summary>
    private void Watch()
    {
        ReadContainer();
        if (Volatile.Read(ref _containerTimer) is not null)
        {
            return;
        }

        Timer timer;
        using (ExecutionContext.SuppressFlow())
        {
            timer = new Timer(static budget => ((QueryMemoryBudget)budget!).ReadMachine(), this, Timeout.Infinite, Timeout.Infinite);
        }

        if (Interlocked.CompareExchange(ref _containerTimer, timer, null) is null)
        {
            timer.Change(ContainerReadMilliseconds, ContainerReadMilliseconds);
        }
        else
        {
            timer.Dispose();
        }
    }

    /// <summary>
    /// The bytes the work under the budget holds together at most. For the process's own, what its limit leaves past the rest
    /// of its memory, as it stands.
    /// </summary>
    public long CeilingBytes => Ceiling.Limit;

    /// <summary>The least of the ceilings over the work under the budget: its own, and the process's.</summary>
    internal long LeastCeiling => MemoryEngine.LeastLimit(Ceiling);

    /// <summary>The bytes the work under the budget holds now.</summary>
    public long ReservedBytes => Ceiling.Taken;

    /// <summary>The most the work under the budget has held at once.</summary>
    internal long PeakBytes => Ceiling.Peak;

    /// <summary>The works under the budget now, those whose caller reads a batch among them.</summary>
    internal int ActiveQueries => Ceiling.Works;

    /// <summary>
    /// The process's own budget, which a session given none shares and every other is under: its ceiling is what the
    /// process's limit leaves past the rest of its memory.
    /// </summary>
    internal static QueryMemoryBudget Process { get; } = new QueryMemoryBudget();

    /// <summary>
    /// The budget the writers and the background work of a session given none share, half of the process's limit: the questions
    /// have the rest, and what the jobs do not hold.
    /// </summary>
    internal static QueryMemoryBudget Jobs { get; } = new QueryMemoryBudget(Process, JobsShare);

    /// <summary>The budget the queries of <paramref name="session"/> are under.</summary>
    internal static QueryMemoryBudget Of(VortexSession session) => session.Options.MemoryBudget ?? Process;

    /// <summary>The budget the writers and the background work of <paramref name="session"/> are under.</summary>
    internal static QueryMemoryBudget JobsOf(VortexSession session) => session.Options.JobMemoryBudget ?? Jobs;

    /// <summary>A query of <paramref name="session"/> begins (<see cref="Begin"/>).</summary>
    internal static Work Start(VortexSession session) => Of(session).Begin(session);

    /// <summary>
    /// A work begins under the budget. Its pages go, if they must, where the options of <paramref name="session"/> say, sealed
    /// when it seals its files.
    /// </summary>
    internal Work Begin(VortexSession session)
    {
        VortexSessionOptions options = session.Options;
        return Engine.Begin(Ceiling, new PageFileOptions(options.ScratchDirectory, SealsScratch(options), options.ScratchBudget));
    }

    /// <summary>Whether what the sessions of <paramref name="options"/> write to the scratch is sealed: when their files are.</summary>
    internal static bool SealsScratch(VortexSessionOptions options) => options.EncryptFiles && options.Keyring is not null;

    /// <summary>
    /// The process's own: the parts of the rest of its memory as its heap holds them now (<see cref="ProcessHeap.Parts"/>), and
    /// what its container uses past that heap. For the memory report, and for a tool that tells which part of the
    /// rest moves (<c>vortex-queries --memory-timeline</c>).
    /// </summary>
    internal (ProcessHeap.Parts Heap, long Container) RestParts => (Process._heap!.Read(), Atomic.Read(ref Process._beside));

    /// <summary>The process's own: the bytes its work measures now.</summary>
    internal long MeasuredBytes => Process._heap!.Measured;

    /// <summary>
    /// The rest of the process's memory, past its work and what its pools keep for it: what its heap holds
    /// (<see cref="ProcessHeap"/>), and what its container uses past that heap, or the machine outside one, which the
    /// collector does not see: what the native allocator and the runtime keep, and the machine's other programs.
    /// </summary>
    internal long RestBytes => _heap!.Read().Rest + BesideBytes;

    /// <summary>What is used beside the process's heap that counts against its limit (<see cref="AgainstHeap"/>).</summary>
    private long BesideBytes =>
        Volatile.Read(ref _containerTimer) is null || Volatile.Read(ref s_reading) is not { } container
            ? 0
            : AgainstHeap(Atomic.Read(ref _beside), container.Limit, VortexMemory.CollectorBytes);

    /// <summary>
    /// The part of <paramref name="rest"/>, what a container of <paramref name="limit"/> bytes uses past the process's
    /// heap, that counts against the process's limit when the collector may commit <paramref name="collector"/> bytes. All
    /// of it when the heap is the container's share. Held to less, by a limit of its own or by the addresses of a 32-bit
    /// process, the heap leaves the container room, which the rest takes first: weighed whole against a heap of 2 GiB, the
    /// 2 GiB that everything in a container of 16 used left the questions none.
    /// </summary>
    internal static long AgainstHeap(long rest, long limit, long collector) =>
        Math.Max(0, rest - Math.Max(0, VortexMemory.HeapOf(limit) - collector));

    // The full collections the budget asked for since the process started, those after which the collector still kept what
    // a collection gives back, and the works told that the memory will never have what they ask for: what the memory report
    // and the meter count.
    private static long s_collectionsAsked;
    private static long s_collectionsFutile;
    private static long s_refusals;

    /// <summary>The full collections the process's budget asked for since the process started, for the work's room or at rest.</summary>
    internal static long CollectionsAsked => Atomic.Read(ref s_collectionsAsked);

    /// <summary>Of <see cref="CollectionsAsked"/>, those after which the collector still kept a sixteenth of the ceiling it could give back.</summary>
    internal static long CollectionsFutile => Atomic.Read(ref s_collectionsFutile);

    /// <summary>The times a work asked for more than the memory will ever have since the process started: each a <see cref="VortexMemoryException"/> raised, or a job that ended at the key it reached.</summary>
    internal static long Refusals => Atomic.Read(ref s_refusals);

    /// <summary>Counts one such refusal, as it is raised.</summary>
    internal static void CountRefusal() => Atomic.Increment(ref s_refusals);

    /// <summary>
    /// The process's own: the rest of its memory and its parts, as a refusal's message tells them, so that the reader sees
    /// which part left the work short. Read when a refusal is raised.
    /// </summary>
    internal string RestText()
    {
        (ProcessHeap.Parts heap, long container) = RestParts;
        return string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"{RestBytes:N0}: {heap.Live:N0} live, {heap.Uncertain:N0} grown since the last full collection, {heap.PinnedFree:N0} free between the arrays of the pinned heap, which no collection gives back, {heap.SlabsFree:N0} free in the slabs, {heap.Pending:N0} let go and not yet collected, and {container:N0} its container or its machine uses past the process's heap, other programs included; {heap.Reclaimable:N0} the collector keeps committed and free, which the next blocks take");
    }

    /// <summary>What the process has of its container or its machine, read again on the budget's timer: the memory, and the cores.</summary>
    private void ReadMachine()
    {
        if (ContainerCores.Read() is { } cores)
        {
            LaneBudget.Follow(cores);
        }

        ReadContainer();
    }

    /// <summary>
    /// Reads the process's memory again, a container's or what the machine has left outside one, and what is used past
    /// the process's heap. On the budget's timer, and after a collection the budget asked for.
    /// </summary>
    private void ReadContainer()
    {
        if (VortexMemory.Read() is { } reading)
        {
            Volatile.Write(ref s_reading, reading);
        }

        if (Volatile.Read(ref s_reading) is { } now)
        {
            _heap!.Observe();
            Atomic.Write(ref _beside, BesideHeap(now.WorkingSet, _heap.Committed, VortexMemory.ResidentBytes()));
        }

        // Whoever waits for room under the process's ceiling may have it now.
        Engine?.Moved();
    }

    /// <summary>
    /// What is used beside the process's heap of the <paramref name="used"/> bytes its container or its machine counts: all but
    /// the heap's <paramref name="committed"/>, of which no more are the machine's than the <paramref name="resident"/> bytes
    /// the process holds.
    /// </summary>
    /// <remarks>
    /// Taken off whole, blocks committed that no one had written to yet hid as much of what the other programs held: of 256 MiB
    /// one took, 88 were counted.
    /// </remarks>
    internal static long BesideHeap(long used, long committed, long resident) => Math.Max(0, used - Math.Min(committed, resident));

    /// <summary>The slabs a process's limit is to have room for, for one to be made.</summary>
    private const int LeastSlabs = 8;

    /// <summary>
    /// Whether the process has room for a new slab of <paramref name="span"/> bytes, of which <paramref name="piece"/> are
    /// counted, beside all its work holds and what the slabs hold free. Asked under the gate that makes slabs one at a time,
    /// before the slab is made. None under a limit of fewer than <see cref="LeastSlabs"/>, whose blocks take arrays of their own: a
    /// slab for a few megabytes of blocks took a fifth of a heap held to 150 MiB, and left the runtime's own objects no room.
    /// </summary>
    internal static bool SlabRoom(long span, long piece)
    {
        QueryMemoryBudget process = Process;
        process._heap!.Observe();
        return SlabFits(span, piece, HeapLimit(), process.ReservedBytes, process._heap.Read().Rest, process.BesideBytes);
    }

    /// <summary>
    /// <see cref="SlabRoom"/> under <paramref name="limit"/>, the work holding <paramref name="held"/> bytes, the heap
    /// <paramref name="heap"/> past that, and what is beside it <paramref name="beside"/>.
    /// </summary>
    /// <remarks>
    /// A block of more than half a slab is a piece of one of twice its size, or refused, for good when its work cannot do with less:
    /// the heap's own limit alone tells then. What is used beside the heap has lowered what the work may hold already; weighed here
    /// again, the other programs of a machine nearly full had a writer refused 32 MiB in a heap a quarter full.
    /// </remarks>
    internal static bool SlabFits(long span, long piece, long limit, long held, long heap, long beside)
    {
        if (piece > Slabs.SpanBytes / 2)
        {
            return held + heap + span - piece <= limit;
        }

        return span <= limit / LeastSlabs && held + heap + beside + span - piece <= limit;
    }

    /// <summary>
    /// Has the pools let go of what they keep before <paramref name="bytes"/> are allocated that no block kept serves, when the
    /// heap would hold more than the process's limit with them: the blocks kept are the work's room, and give way to the ones
    /// it takes. Then a collection takes what was let go, once it is worth one.
    /// </summary>
    /// <remarks>
    /// What the collector keeps committed and free serves the next blocks, but not all of them: its regions come in kinds, by
    /// the size of what they hold. Under a limit of 1 GiB it held 690 to 753 MiB committed of the 768 it may, 460 to 560 of
    /// them in use, and refused a block it had the bytes for. So before what it holds may come within a sixteenth of its own
    /// limit, which the process's small objects live on, one collection compacts, for it to hand back what it keeps free.
    /// </remarks>
    /// <param name="bytes">The bytes about to be allocated, which the other threads see from here to the <see cref="Way"/>'s end.</param>
    internal static Way MakeWay(long bytes)
    {
        Way way = new Way(bytes);
        QueryMemoryBudget process = Process;
        process._heap!.Observe();
        if (process.PassesLimit())
        {
            process.LetPoolsGo();
        }

        if (process.NearsHeapLimit())
        {
            process.LeaveHeapLimit();
        }

        return way;
    }

    /// <summary>The bytes of a block that others give way to, announced until it is allocated, or not after all.</summary>
    internal readonly struct Way : IDisposable
    {
        private readonly long _bytes;

        internal Way(long bytes)
        {
            _bytes = bytes;
            ProcessHeap.Announce(bytes);
        }

        public void Dispose() => ProcessHeap.Announce(-_bytes);
    }

    /// <summary>Whether the heap passes the process's limit with the blocks about to be allocated.</summary>
    private bool PassesLimit() => _heap!.InUse + ProcessHeap.Coming > HeapLimit();

    /// <summary>
    /// Whether the blocks about to be allocated may bring what the collector holds committed within a sixteenth of its limit, or
    /// what it takes before it runs by itself, where a collection may take it back from.
    /// </summary>
    /// <remarks>
    /// A large region it emptied stays committed, and serves no small object: 118 MiB in use of 150 were 147 committed, and an object
    /// of a few bytes ended the process. The larger the processor's cache, the later the collector would have run by itself.
    /// </remarks>
    private bool NearsHeapLimit()
    {
        long limit = VortexMemory.CollectorBytes;
        return _heap!.MostCommitted > limit - Math.Max(limit / 16, Math.Min(limit / 2, Regions.WorkingBytes)) && _heap.Spared + _heap.AllocatedSince >= limit / 16;
    }

    /// <summary>
    /// The collections that leave the collector room under its limit. One of the youngest objects first, once the process has
    /// allocated a sixteenth of the limit since the last: it takes most of them, and tells what is committed. Then one that
    /// compacts, for the collector to hand back what it keeps free, when that is as much.
    /// </summary>
    private void LeaveHeapLimit()
    {
        long worth = VortexMemory.CollectorBytes / 16;
        lock (_collecting)
        {
            _heap!.Observe();
            if (NearsHeapLimit() && _heap.AllocatedSince >= worth)
            {
                CollectNow(GCCollectionMode.Forced, isBlocking: true, compacts: false, youngest: true);
            }

            if (NearsHeapLimit() && _heap.Spared >= worth)
            {
                CollectNow(GCCollectionMode.Aggressive, isBlocking: true, compacts: true);
            }
        }
    }

    private void LetPoolsGo()
    {
        _heap!.HoldToHeap();
        long limit = HeapLimit();
        long worth = limit / 16;
        long over = _heap.InUse + ProcessHeap.Coming - limit - _heap.Read().Pending;
        if (over > 0)
        {
            _ = HeldMemory.GiveBack(Math.Max(over, worth), KeptKind.Blocks);
        }

        if (!WorthCollecting())
        {
            return;
        }

        // Behind the one under way, which may leave the room: gone on meanwhile, the threads that did not wait were refused by
        // a heap at its limit.
        lock (_collecting)
        {
            _heap.Observe();
            if (WorthCollecting())
            {
                CollectNow(GCCollectionMode.Forced, isBlocking: true, compacts: false);
            }
        }

        bool WorthCollecting() => PassesLimit() && _heap!.Read().Pending >= worth;
    }

    /// <summary>
    /// What the process's limit leaves the work past the rest of its memory: the library's blocks are managed, so the
    /// collector counts them with the rest of its heap. A sixteenth of the limit at least: whatever else fills the
    /// heap, one work at a time gets on.
    /// </summary>
    /// <remarks>
    /// Within what the collector can use of its regions too (<see cref="HeapLimit"/>), beside the rest of the heap alone: what the
    /// process holds outside it takes none of them.
    /// </remarks>
    private long Available()
    {
        long limit = ProcessLimit();
        long heap = _heap!.Read().Rest;
        return Math.Max(limit / 16, Math.Min(limit - BesideBytes, HeapLimit()) - heap);
    }

    /// <summary>
    /// The process's own, short of room for <paramref name="bytes"/> more: before anyone's state goes to disk, what was let go
    /// is held to what the heap can hold of it, the pools give back what they keep, garbage worth it is collected, and what the
    /// container uses is read again.
    /// </summary>
    private void Relieve(long bytes)
    {
        _heap!.Observe();
        _heap.HoldToHeap();
        if (IsShort())
        {
            HeldMemory.GiveToPools(bytes);
        }

        if (IsShort())
        {
            Collect(bytes);
        }

        if (IsShort() && Volatile.Read(ref _containerTimer) is not null)
        {
            ReadContainer();
        }

        bool IsShort() => ReservedBytes + bytes > Available();
    }

    /// <summary>
    /// The collection that takes what the queries let go, when that is what stands between what they hold and
    /// <paramref name="bytes"/> more, and is worth a sixteenth of the limit at least. What the collector keeps committed and free
    /// after it is no part of that: the next blocks take it. Nor is the free space between the pinned heap's arrays, which no
    /// collection gives back. Each such collection takes that much, which the queries must let go again before the next. One
    /// that took less is not asked for again before the collector runs a full collection of its own. A thread that finds one
    /// under way waits for it, which every thread that allocates does anyway.
    /// </summary>
    /// <remarks>
    /// It does not compact: compacting, for the collector to hand back what it keeps free, one took 30 ms where one that
    /// only frees takes 3, and thirty-two questions at once under 1 GiB asked for seven a second.
    /// </remarks>
    private void Collect(long bytes)
    {
        ProcessHeap.Parts heap = _heap!.Read();
        long worth = ProcessLimit() / 16;
        long garbage = heap.Uncertain + heap.Pending + heap.Grown;

        // One that took too little is asked for again all the same once a sixteenth of the ceiling was let go since, which it
        // takes: told futile on what it left, the next never came, while 1.1 GB of slabs let go waited for it, and a job was
        // refused everything (2026-11-16).
        bool futile = GC.CollectionCount(2) == Volatile.Read(ref _futile) && heap.Pending < worth;
        if (garbage < Math.Max(bytes, worth) || ReservedBytes + bytes > Available() + garbage || futile)
        {
            return;
        }

        if (!_collecting.TryEnter())
        {
            // Counted against the ceiling past what lived at the last full collection, as if the collection would take all
            // the heap grew by since, eight queries under a heap held to 512 MiB took 276 MiB beside 235 MiB the
            // collection found live, and the heap ran out (2026-11-16). The lock is taken once the collection under way
            // ended, and let go at once.
            _collecting.Enter();
            _collecting.Exit();
            _heap.Observe();
            return;
        }

        try
        {
            CollectNow(GCCollectionMode.Forced, isBlocking: true, compacts: false);
            ProcessHeap.Parts left = _heap.Read();
            if (garbage - left.Uncertain - left.Pending - left.Grown < worth)
            {
                Atomic.Increment(ref s_collectionsFutile);
                Volatile.Write(ref _futile, GC.CollectionCount(2));
            }
        }
        finally
        {
            _collecting.Exit();
        }
    }

    /// <summary>
    /// The process's own: what lives in the heap now as far as it knows, and what the collector holds committed past that, but
    /// for the holes of the pinned heap (<see cref="ProcessHeap.Now"/>).
    /// </summary>
    internal (long Live, long Spare) HeapNow() => _heap!.Now();

    /// <summary>
    /// The full collection that hands back what the heap of a process at rest holds for nothing (<see cref="HeapAtRest"/>);
    /// none when one is under way for the work's room, which does the same.
    /// </summary>
    internal void CollectAtRest() => CollectUnlessUnderWay(GCCollectionMode.Aggressive, blocking: true);

    /// <summary>
    /// The full collection in the background that tells what lives in the heap of a process that came to rest
    /// (<see cref="HeapAtRest"/>), read once it is done; none when one is under way for the work's room, which tells it too.
    /// </summary>
    internal void CollectToKnow() => CollectUnlessUnderWay(GCCollectionMode.Forced, blocking: false);

    /// <summary>
    /// The process's own, once the heap refused an array: everything the memory kept holds above its floors let go, and the
    /// collection that takes it and packs what lives. After the one under way, which began before this was let go.
    /// </summary>
    internal void MakeRoom()
    {
        _ = HeldMemory.GiveBack(long.MaxValue);
        lock (_collecting)
        {
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            CollectNow(GCCollectionMode.Aggressive, isBlocking: true, compacts: true);
        }
    }

    /// <summary>A collection the budget asks for, counted, and the heap read after it: a full one, unless of the <paramref name="youngest"/> objects alone. Under <see cref="_collecting"/>.</summary>
    private void CollectNow(GCCollectionMode mode, bool isBlocking, bool compacts, bool youngest = false)
    {
        Atomic.Increment(ref s_collectionsAsked);
        GC.Collect(youngest ? 0 : GC.MaxGeneration, mode, isBlocking, compacts);
        _heap!.Observe();
    }

    private void CollectUnlessUnderWay(GCCollectionMode mode, bool blocking)
    {
        if (!_collecting.TryEnter())
        {
            return;
        }

        try
        {
            CollectNow(mode, isBlocking: blocking, compacts: blocking);
        }
        finally
        {
            _collecting.Exit();
        }
    }

    /// <summary>
    /// The process's limit, less a margin for what the collector needs to work: an eighth of the
    /// collector's limit, and in a container, read again as it runs, an eighth of the container's when
    /// that is less, the container's use being measured rather than modelled. A limit the host set is
    /// taken as a container's is (<see cref="VortexMemory"/>).
    /// </summary>
    internal static long ProcessLimit()
    {
        long collector = VortexMemory.CollectorBytes;
        long limit = collector - (collector / 8);
        if (Volatile.Read(ref s_reading) is { } container)
        {
            limit = Math.Min(limit, container.Limit - (container.Limit / ContainerMarginShare));
        }

        return Math.Max(limit, Math.Min(LeastLimit, collector / 2));
    }

    /// <summary>The least the process's limit leaves the work and the rest, where the collector has twice as much.</summary>
    private const long LeastLimit = 64L << 20;

    /// <summary>What the process's heap may have in use: the process's limit, and what its collector can use of its regions (<see cref="WorkLimit"/>).</summary>
    private static long HeapLimit()
    {
        long collector = VortexMemory.CollectorBytes;
        return Math.Min(ProcessLimit(), Math.Max(collector / 2, WorkLimit(collector, Regions.WorkingBytes)));
    }

    /// <summary>
    /// What a collector that may commit <paramref name="collector"/> bytes leaves in use, <paramref name="working"/> of which it takes
    /// past that before it collects (<see cref="Regions.WorkingBytes"/>): all but those, or but an eighth.
    /// </summary>
    /// <remarks>
    /// It commits by regions, one an age of small objects at least, and what the large arrays leave free in theirs serves no small
    /// object. With an eighth alone, a heap held to 150 MiB had 131 in use and 147 committed, and refused an object of a few bytes,
    /// which nothing recovers from. Nor with a region alone where the processor's cache is large: 208 MiB in use of 240, and 48 the
    /// collector would let the youngest objects take before it ran.
    /// </remarks>
    internal static long WorkLimit(long collector, long working) => collector - Math.Max(collector / 8, working);

    /// <summary>
    /// The process's ceiling: what its limit leaves past the rest of its memory. Read again once a millisecond at most, since
    /// it sums what every core keeps for later.
    /// </summary>
    private sealed class ProcessCeiling(QueryMemoryBudget process) : MemoryCeiling(0)
    {
        private long _read;
        private long _at = -1;

        internal override bool Falls => true;

        internal override long Limit
        {
            get
            {
                long now = Environment.TickCount64;
                if (Atomic.Read(in _at) != now)
                {
                    process._heap!.Observe();
                    Atomic.Write(ref _read, process.Available());
                    Atomic.Write(ref _at, now);
                }

                return Atomic.Read(in _read);
            }
        }

        internal override void Relieve(long bytes)
        {
            process.Relieve(bytes);
            Atomic.Write(ref _at, -1);
        }
    }

    /// <summary>One in <paramref name="share"/> of the process's limit, as it stands.</summary>
    private sealed class ShareCeiling(int share, MemoryCeiling process) : MemoryCeiling(0, process)
    {
        internal override bool Falls => true;

        internal override long Limit => ProcessLimit() / share;
    }
}
