using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Vorticity.Buffers;
using Vorticity.Execution;

namespace Vorticity.Aggregating;

/// <summary>
/// The groups of a query held once, whatever its degree: the key space cut into <see cref="PartCount"/> parts by the top bits of a hash of the keys under
/// <see cref="MergeHash.Seed"/>, each part holding its groups in sub-tables of bounded size. Each lane
/// folds its rows into its own partition, a cache of bounded capacity; at two thirds of it the cache's
/// groups are copied, a record and a key each, into the lane's open batches, one a part, and the cache
/// is cleared. A full batch is deposited on its part's stack; past the part's threshold, α times its
/// groups, the lane that deposits applies the whole stack if no other lane holds the part, sub-table
/// by sub-table, splitting those grown past their bound. At the end the lanes' caches and open batches
/// are deposited and every part's stack applied, the parts side by side: the sub-tables are the
/// result, read as one.
/// </summary>
/// <remarks>
/// <para>
/// A query whose caches never fill runs as it would without the core, its lanes' partitions merged at
/// the end. α is derived from the lanes and the bytes of a group and of an entry. The core a query turns
/// to under pressure holds as little past its groups as it can, α at 1 and a part applied from 256
/// entries pending, and spills to the query's scratch the part its budget cannot hold.
/// </para>
/// <para>
/// A burst: the lane that deposits pushes its batch, adds its entries to the part's count, and past the
/// threshold tries the part's lock. The holder takes the whole stack, applies it, takes its entries off
/// the count and releases the lock, then reads the count again past a full fence, and retries while
/// it is past the threshold. A release alone would let that read pass it, and leave a batch pushed
/// meanwhile by a lane that failed the lock waiting for the end. No lane ever waits on the lock.
/// </para>
/// </remarks>
internal sealed partial class GroupCore
{
    /// <summary>The parts of the key space: a byte of the hash names one, and a lane's open batch of each stays a few lines of its first level of cache.</summary>
    internal const int PartCount = 256;

    /// <summary>The bits of the hash below a part's, its top byte's shift.</summary>
    internal const int PartShift = 64 - 8;

    /// <summary>The bytes of a batch: a deposit and its fences spread over hundreds of entries.</summary>
    private const int BatchBytes = 16 * 1024;

    /// <summary>
    /// The bytes of a batch of the core the governor turns to under pressure: a lane opens
    /// one on every part, 256 kilobytes a lane where sixteen made four megabytes, more than the tables
    /// of many a lane.
    /// </summary>
    private const int LeanBatchBytes = 1024;

    /// <summary>The entries a part of the core the governor turns to holds pending at least before it is applied.</summary>
    private const int LeanFloor = 256;

    /// <summary>
    /// The entries a part holds pending at least before it is applied. A burst early in the pass falls on
    /// a part whose groups are still to come: its sub-tables grow and split under the bursts after it,
    /// where the end splits a part once to the depth of all its groups. Measured on an M4 Pro at fourteen
    /// lanes on 20M rows, 16 384 against 4 096 took ×0.71 to ×0.94 off every cardinality from 10⁵ up,
    /// nothing at 10³ and 10⁴; 65 536, more off 10⁵ and 10⁶, but ×1.17 at 10⁷ and ×1.29 on a key a row,
    /// its entries waiting past what their groups would hold (<c>vortex-queries --matrix small --switch
    /// floor:4096:16384</c>). At most 64 MiB pending past α times the groups, on entries of 16 bytes.
    /// </summary>
    private const int DefaultFloor = 16_384;

    /// <summary>
    /// The bytes of a sub-table past which it splits under pressure, S: within the private cache of any
    /// current core, half a megabyte where the smallest hold one. Measured on an M4 Pro at fourteen lanes
    /// on 20M rows, sub-tables of 16 000 groups against 7 900 (a count and a sum, 528 KB
    /// against 256 KiB) took ×0.91 to ×0.95 off 10⁷, the stride, ten rows a key and a key a row, nothing
    /// below, and ×0.83 off four aggregates at ≈ 900 KB; 32 000 groups more off 10⁷ (×0.81), but a
    /// megabyte fills the whole private cache of a core of a current x64.
    /// </summary>
    private const long TableBytes = 512 * 1024;

    /// <summary>
    /// The groups past which a sub-table splits, its memory not pressed: 65 536, or what holds in
    /// <see cref="WideTableBytes"/> of wide groups. A split moves half a sub-table, and each level of
    /// splits moves every group again, where a table held whole moves each about twice as it doubles:
    /// 10⁷ groups make 39 000 a part, which sub-tables of half a megabyte split three times over (q10)
    /// or once (a key of 8 bytes). Measured on an M4 Pro at fourteen lanes, their arrays pooled: against
    /// half a megabyte, 64 000 groups took ×0.754 off q10 on 10M
    /// (132 to 100 ms) and ×0.787 off the keys of 10⁷ hashed on 40M; 128 000 the same, 256 000 ×1.10 on
    /// the hashed keys (the first sub-table reserves what is pending, four times their groups there),
    /// and 40 000, just past q10's parts, ×1.20: a single split of a sub-table that size costs more than
    /// it saves. A burst's reads then spread over megabytes, a private cache on a current x64 and the
    /// shared cache past it: to measure there.
    /// </summary>
    private const int WholeTableGroups = 65_536;

    /// <summary>The bytes past which a sub-table of wide groups splits before <see cref="WholeTableGroups"/>: eight megabytes.</summary>
    private const long WideTableBytes = 8L << 20;

    /// <summary>The most α: past it, reading the sub-tables back weighs a few percent of the batches' bytes, and only the memory grows.</summary>
    private const int MostAlpha = 8;

    /// <summary>
    /// The lanes from which the core holds a query's groups. Measured on an M4 Pro, each row of the
    /// core costs two to four times a row of a lane's table alone, its cache, its entry and
    /// its application, which a lane's table repays only when many lanes each build a table of every
    /// key and the merge rehashes them all: at one lane two to three times slower, at two 1.3 to 1.9,
    /// at four about even, at eight and fourteen faster by a sixth to a half. Below, the lanes' tables;
    /// to measure again with the governor, which bounds memory at every degree, and on x64.
    /// </summary>
    internal const int DefaultLanes = 8;

    /// <summary>The most bits of the hash a part's directory takes past the part's: never reached below 2^31 groups.</summary>
    internal const int MostDepth = 24;

    /// <summary>
    /// The bytes of a lane's cache at more than one lane: its share of the private cache of the
    /// smallest core it may run on, a megabyte on current ones, less its open batches' lines and a
    /// window of rows. A fixed default until the topology is read.
    /// </summary>
    internal const long LaneCacheBytes = 768 * 1024;

    /// <summary>The bytes of the cache of a lane alone, which has the level of cache its cluster shares to itself.</summary>
    internal const long AloneCacheBytes = 8L * 1024 * 1024;

    /// <summary>
    /// The share of its rows a cache finds below which its lane bypasses it, ε: a row the cache misses
    /// costs an insertion, then an entry, where a row bypassed costs its entry alone, so that a cache
    /// that finds fewer than about half its rows costs more than it saves. To be measured.
    /// </summary>
    private const double DefaultBypass = 0.5;

    /// <summary>The rows over which a lane measures its cache's hit rate, in capacities of the cache.</summary>
    private const int DefaultBypassPeriod = 4;

    private readonly AggregationPlan _plan;
    private readonly AggregateSlot?[] _settled;

    // How a record lays its states out, the same for every sub-table.
    private readonly RecordLayout? _layout;
    private readonly ColumnShape[] _columns;
    private readonly int[] _inputs;
    private readonly ScanSource? _source;
    private readonly CorePart[] _parts = new CorePart[PartCount];
    private readonly TableArrays _account;

    // The account of the part read back from the scratch, for the sub-tables made meanwhile; null for the core's own.
    private TableArrays? _readBack;
    private readonly KeyFacts? _facts;
    private readonly QueryMemory? _memory;
    private readonly long _groupBytes;

    // The bytes a sub-table holds at most before it splits: what a split's two halves take at once, each.
    private readonly long _tableBytes;

    // The batches applied that their lanes did not keep, for any lane to fill again: a lane that never
    // holds a part takes back those others applied, so that the batches made follow the entries in
    // flight, not the deposits. Chains go in and out whole, a lock a slab's worth.
    private readonly Lock _freeGate = new Lock();
    private readonly List<Block<ulong>> _slabs = [];

    // The places in the list of the slabs let go before the end (LetIdleSlabs), for the next made; the batches that were cut
    // from them, linked, which the next slab is cut into; and the batches waiting past which slabs are looked for again.
    private readonly Stack<int> _slabsLet = new Stack<int>();
    private PartBatch? _bare;
    private int _idleAt = SlabBatches;
    private PartBatch? _free;
    private int _freeCount;
    private readonly int _batchWords;
    private readonly int _batchEntries;
    private readonly long _tableGroups;

    private int _engaged;
    private long _flushes;
    private long _flushed;
    private long _bypassed;
    private long _bursts;
    private long _pending;
    private long _pendingPeak;
    private long _reloaded;
    private long _batches;
    private int _splits;
    private long _alone;

    // The entries applied and the groups they made, over the query so far: the share of an entry that
    // makes a group, which sizes a part's sub-tables ahead of a large application.
    private long _applied;
    private long _made;

    // Delivered part by part: the groups of the parts applied and not let go yet, the most at once,
    // the sub-tables of the parts let go, and whether every part is applied.
    private long _heldGroups;
    private long _peakGroups;
    private int _tablesLet;
    private bool _allApplied;

    private GroupCore(
        AggregationPlan plan, AggregateSlot?[] settled, ColumnShape[] columns, int[] inputs, ScanSource? source, KeyFacts? facts, GroupKeys kind, RecordLayout? layout, int lanes,
        QueryMemory? memory, bool lean, (long Least, ulong Span)? values = null)
    {
        _plan = plan;
        _settled = settled;
        _columns = columns;
        _inputs = inputs;
        _source = source;
        _facts = facts;
        Lean = lean;

        // Its sub-tables and slabs under the query's memory, when it counts it: a block counted as it
        // enters the query; what the sub-tables give back stays reserved, the account's credit for the
        // next, until the pass is over.
        _memory = memory;
        _account = TableArrays.OfCore(memory);

        // A core that spills takes past its budget what a stack asks more, and its lane spills
        // parts before its next batch.
        _account.Overdraws = memory is not null && plan.CoreSpills;
        Kind = kind;
        int keyBytes = kind.EntryBytes;
        Shape = EntryShape.Of(layout, keyBytes);
        _layout = layout;
        long groupBytes = GroupBytes(keyBytes, (layout?.Stride ?? 0) * sizeof(ulong));
        _groupBytes = groupBytes;
        int entryBytes = Shape.Words * sizeof(ulong);

        // Under pressure, the core holds its groups once and as little else as it can: α at
        // its floor, and a part applied from 256 entries pending, a megabyte over the 256 parts where the
        // floor of 4 096 let sixteen wait; a cache a quarter of a lane's; batches of a kilobyte, which
        // open on every part of every lane. Bursts read the sub-tables more often: memory comes first.
        Alpha = plan.CoreAlpha ?? (lean ? 1 : (int)Math.Clamp((lanes - 1) * groupBytes / entryBytes, 1, MostAlpha));
        Floor = plan.CoreFloor ?? (lean ? LeanFloor : DefaultFloor);
        long cacheBytes = (lanes == 1 ? AloneCacheBytes : LaneCacheBytes) / (lean ? 4 : 1);
        long batchBytes = lean ? LeanBatchBytes : BatchBytes;

        // Under its budget, the lanes' caches and open batches take an eighth of its ceiling at most,
        // half each: the rest is for the groups. Small batches deposit more often, small caches flush
        // more often; a sub-table splits at a 256th of the ceiling, the two halves of a split a 128th.
        // Under pressure, memory comes first.
        long tableBytes = TableBytes;
        if (lean && memory is not null)
        {
            long ceiling = memory.Ceiling;
            long lane = ceiling / 8 / Math.Max(1, lanes);
            cacheBytes = Math.Min(cacheBytes, lane / 2);
            batchBytes = Math.Clamp(lane / 2 / PartCount, 4L * entryBytes, batchBytes);
            tableBytes = Math.Clamp(ceiling / PartCount, 64 * groupBytes, TableBytes);
        }

        Capacity = plan.CoreCapacity ?? (int)Math.Max(64, cacheBytes / groupBytes);
        FlushAt = Math.Max(1, (int)(2L * Capacity / 3));
        Bypass = plan.CoreBypass ?? DefaultBypass;
        BypassPeriod = plan.CoreBypassPeriod ?? DefaultBypassPeriod;
        _tableGroups = plan.CoreTableGroups ?? (lean ? Math.Max(64, tableBytes / groupBytes) : Math.Clamp(WideTableBytes / groupBytes, 64, WholeTableGroups));
        _tableBytes = _tableGroups * groupBytes;
        _batchEntries = plan.CoreBatchEntries ?? (int)Math.Max(1, batchBytes / entryBytes);
        _batchWords = _batchEntries * Shape.Words;
        LaneBytes = ((long)PartCount * _batchWords * sizeof(ulong)) + (Capacity * groupBytes);
        for (int p = 0; p < PartCount; p++)
        {
            _parts[p] = new CorePart { Index = p };
        }

        // Paged: the span cut into pages of 2^PageBits values, each page in the part its hash names, a
        // part's pages side by side in one sub-table numbered whole. Never for the core the governor
        // turns to, which holds as little past its groups as it can, nor under a budget that would not
        // hold the span's records twice over: a part's sub-table is made whole at its first entry.
        long perValue = ((layout?.Stride ?? 0) * sizeof(ulong)) + keyBytes + sizeof(int);
        if (values is { } span && !lean && span.Span <= int.MaxValue && (memory is null || memory.Ceiling / 2 >= perValue * (long)span.Span))
        {
            _pageLeast = span.Least;
            int pages = (int)((span.Span + (1UL << PageBits) - 1) >> PageBits);
            _pageSlots = new int[pages];
            Span<int> counts = stackalloc int[PartCount];
            counts.Clear();
            for (int page = 0; page < pages; page++)
            {
                _pageSlots[page] = counts[PageHome(page)]++;
            }

            _partPages = new long[PartCount][];
            for (int p = 0; p < PartCount; p++)
            {
                _partPages[p] = new long[counts[p]];
            }

            for (int page = 0; page < pages; page++)
            {
                _partPages[PageHome(page)][_pageSlots[page]] = page;
            }
        }
    }

    /// <summary>
    /// The bits of a page's values in a core that pages its key: 256 values, a few hundred pages a part
    /// at ten million keys, whose shares of the span differ by a few percent.
    /// </summary>
    internal const int PageBits = 8;

    // A key the core pages (Paged): the least value of its span, each page's place among its part's
    // pages, and each part's pages in that order; null for a core of hashes.
    private readonly long _pageLeast;
    private readonly int[]? _pageSlots;
    private readonly long[][]? _partPages;

    /// <summary>
    /// The part a page of the span is in: the top bits of its number, offset by <see cref="MergeHash.Seed"/>,
    /// times the golden ratio's odd constant, which spreads pages in order over every part. One
    /// multiplication where the two of a mix cost k7's lanes 7 % of their cycles at fourteen lanes, its
    /// rows copied into their parts' batches.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int PageHome(long page) => (int)((((ulong)page + MergeHash.Seed) * 0x9E37_79B9_7F4A_7C15UL) >> PartShift);

    /// <summary>
    /// Whether the core pages its key: a key numbered by value over a span no wider than the rows. A
    /// part is then the pages the hashes of their numbers name, side by side in one sub-table numbered
    /// whole: an entry's group is read off its value, no hash, no probe, no growth, no split; the values
    /// no entry met are dropped before anything reads the groups.
    /// </summary>
    internal bool Paged => _pageSlots is not null;

    /// <summary>The least value of the span a paged core's pages cut.</summary>
    internal long PageLeast => _pageLeast;

    /// <summary>
    /// A part's first sub-table: its pages side by side, numbered whole, in a paged core; else one of
    /// hashes made at once for the groups <paramref name="entries"/> entries may hold, which would
    /// otherwise double some ten times, rehashing, through the part's first bursts. Its room is rounded
    /// up to a quarter of a power of two (<see cref="QuarterStep"/>). The rounding was made for arrays
    /// lent by exact length, where a part's exact count asked lengths no other part nor query asked
    /// again (830 a query on q10); the pool's classes, eight an octave past 64 KiB, hold its lengths.
    /// </summary>
    internal SubTable FirstTable(CorePart part, int entries)
    {
        if (Paged)
        {
            return NewPagedTable(part.Index);
        }

        SubTable first = NewTable(part.Shared, part.Prefix);
        first.Reserve((int)Math.Min(QuarterStep(entries), _tableGroups));
        return first;
    }

    /// <summary><paramref name="count"/> rounded up to a multiple of a quarter of the power of two at or below it: four lengths an octave, a quarter wasted at most.</summary>
    internal static int QuarterStep(int count)
    {
        if (count <= 4)
        {
            return Math.Max(count, 1);
        }

        int step = 1 << (BitOperations.Log2((uint)count) - 2);
        return (int)Math.Min(int.MaxValue, ((long)count + step - 1) & -(long)step);
    }

    /// <summary>The sub-table of a part of a paged core: the part's pages side by side, numbered whole.</summary>
    private SubTable NewPagedTable(int part)
    {
        AggregateSlot[] slots = AggregationPartition.NewSlots(_plan, _settled, _source, out GroupRecords? records, _account);
        GroupKeys keys = Kind.ForPages(_pageLeast, PageBits, _pageSlots!, _partPages![part], _account);
        keys.NumberWhole((long)(records?.Layout.Stride ?? 0) * sizeof(ulong));
        return new SubTable(keys, slots, records, MostDepth);
    }

    /// <summary>An empty index of the keys' kind, called for what it does on entries.</summary>
    internal GroupKeys Kind { get; }

    /// <summary>Where a record and a key lie in an entry.</summary>
    internal EntryShape Shape { get; }

    /// <summary>The multiple of a part's groups its pending entries pass before it is applied: ⌊(lanes − 1) × s / e⌋, from 1 to 8.</summary>
    internal int Alpha { get; }

    /// <summary>The entries a part holds pending at least before it is applied.</summary>
    internal int Floor { get; }

    /// <summary>The groups of a lane's cache.</summary>
    internal int Capacity { get; }

    /// <summary>
    /// What a lane holds in the core whatever its rows: a batch open for every part and its cache. A lane
    /// turns to the core under pressure only when its own table holds more: one that
    /// holds less would hold more once it turned.
    /// </summary>
    internal long LaneBytes { get; }

    /// <summary>The groups a lane's cache holds when it is copied into its batches: two thirds of its capacity.</summary>
    internal int FlushAt { get; }

    /// <summary>The share of its rows a lane's cache finds, once it has filled, below which the lane bypasses it, ε.</summary>
    internal double Bypass { get; }

    /// <summary>Whether the core holds as little past the groups as it can: the governor's, or a <c>Distinct</c>'s.</summary>
    internal bool Lean { get; }

    /// <summary>The rows over which a lane measures its cache's hit rate against ε, in capacities of the cache: ε's period.</summary>
    internal int BypassPeriod { get; }

    /// <summary>Whether a lane's cache has filled, which makes the core the query's state.</summary>
    internal bool Engaged => Volatile.Read(ref _engaged) != 0;

    /// <summary>
    /// The pressure the core was made under, by the governor; null for a core the plan
    /// chose. Its account then takes past the budget what a stack it judged room for asks more, while a
    /// lane still holds a table it gives back.
    /// </summary>
    internal CorePressure? Pressure
    {
        get => _account.Pressure;
        set => _account.Pressure = value;
    }

    internal AggregationPlan Plan => _plan;

    /// <summary>Why the query's groups went to the core.</summary>
    internal CoreReason Reason { get; set; } = CoreReason.Plan;

    // The rows the first lane to turn to the core had folded into its own table then; -1 when none turned.
    private long _turnedAfter = -1;

    /// <summary>A lane turns to the core after folding <paramref name="rows"/> rows into its own table: the first one's count is kept.</summary>
    internal void TurnedAfter(long rows) => Atomic.CompareExchange(ref _turnedAfter, rows, -1);

    internal AggregateSlot?[] Settled => _settled;

    internal ScanSource? Source => _source;

    /// <summary>
    /// The core of a query, or null when it runs on its lanes' tables alone: the switch is off, the
    /// lanes are fewer than <see cref="DefaultLanes"/>, their caches and batches would take more than half the budget
    /// (<see cref="Fits"/>), or the core cannot hold its groups (<see cref="Holding"/>).
    /// </summary>
    internal static GroupCore? Of(
        AggregationPlan plan, AggregateSlot?[] settled, ColumnShape[] columns, int[] inputs, ScanSource source, KeyFacts? facts, bool sorted, KeyTop? top, int lanes,
        QueryMemory? memory = null) =>
        plan.Core && lanes >= (plan.CoreLanes ?? DefaultLanes) && (memory is null || plan.CoreLean || plan.CoreLanes is not null || Fits(lanes, memory.Ceiling))
            ? Holding(plan, settled, columns, inputs, source, facts, sorted, top, lanes, memory, lean: plan.CoreLean)
            : null;

    /// <summary>
    /// Whether half a budget of <paramref name="ceiling"/> bytes holds the caches of <paramref name="lanes"/> lanes and the
    /// batch each opens on every part, 5 MiB a lane whatever the groups. Under less, the lanes fold into tables of their own
    /// and turn to a lean core once the budget holds them no more: eight lanes held 41 MiB under a budget of 4 otherwise,
    /// and a group by of a million groups took 2.3 s, folding 64 rows at a time for want of room.
    /// </summary>
    internal static bool Fits(int lanes, long ceiling) => lanes * (LaneCacheBytes + ((long)PartCount * BatchBytes)) <= ceiling / 2;

    /// <summary>
    /// A core that holds the query's groups, or null when it cannot: the key does not travel in
    /// batches (<see cref="GroupKeys.EntryBytes"/>), a state lies apart from the records, the key is
    /// sorted, or a top keeps a lane's best groups. Its arrays reserved under <paramref name="memory"/>;
    /// <paramref name="lean"/> when the governor turns to it, which holds as little past the groups as it can.
    /// </summary>
    internal static GroupCore? Holding(
        AggregationPlan plan, AggregateSlot?[] settled, ColumnShape[] columns, int[] inputs, ScanSource source, KeyFacts? facts, bool sorted, KeyTop? top, int lanes,
        QueryMemory? memory, bool lean)
    {
        if (!plan.Grouped || sorted || top is not null || !Holds(plan, settled, source, facts, memory, out GroupKeys? kind, out GroupRecords? records))
        {
            return null;
        }

        // A key numbered by value over a span no wider than the rows, whose pages its values fill: the core
        // pages it. A sparser one keeps sub-tables of hashes, which hold the groups met alone.
        (long Least, ulong Span)? values = plan.CorePages && plan.Emitter is null && facts?.Rows is long rows and > 0
            && plan.CreateKeys(sorted: false, facts).ValueSpan is { } span && span.Span <= (ulong)rows ? span : null;
        GroupCore core = new GroupCore(plan, settled, columns, inputs, source, CacheFacts(facts), kind.ForPart(), records?.Layout, lanes, memory, lean, values);
        plan.CoreMade?.Invoke(core);
        return core;
    }

    /// <summary>The core's parts, each with its lock and its stack: what a test holds them by.</summary>
    internal CorePart[] Parts => _parts;

    /// <summary>
    /// Whether the core can hold the plan's groups: a key that travels in entries, of fixed width, and
    /// every state in the records. The others, a text key, a composite of two to four columns holding one,
    /// a text's extremes, a distinct count, only the lanes' tables hold, which spill under pressure.
    /// </summary>
    internal static bool Holds(AggregationPlan plan, AggregateSlot?[] settled, ScanSource source, KeyFacts? facts) =>
        plan.Grouped && Holds(plan, settled, source, facts, memory: null, out _, out _);

    /// <summary>Whether the core can hold the plan's groups, and the keys it holds them by: the run's under <paramref name="memory"/>, which its lanes share.</summary>
    private static bool Holds(
        AggregationPlan plan, AggregateSlot?[] settled, ScanSource source, KeyFacts? facts, QueryMemory? memory, [NotNullWhen(true)] out GroupKeys? kind, out GroupRecords? records)
    {
        records = null;
        kind = plan.CreateKeys(sorted: false, CacheFacts(facts), memory: memory);
        if (kind.EntryBytes == 0)
        {
            return false;
        }

        foreach (AggregateSlot slot in AggregationPartition.NewSlots(plan, settled, source, out records))
        {
            if (slot.StateBytes == 0)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// A lane's cache, under the query's <paramref name="memory"/>: the small table a lane goes on with
    /// once its own has emptied into the core.
    /// </summary>
    internal AggregationPartition Cache(QueryMemory? memory) =>
        new AggregationPartition(_plan, _settled, _columns, _inputs, sorted: false, source: _source, facts: _facts, memory: memory);

    /// <summary>
    /// A partition that folds each row of a batch into a group of its own, which a lane bypassing its cache
    /// flushes after each batch. Counted by no query's memory, as it always was; its arrays from the pool
    /// through the account that counts nothing, given back when the partition is let go.
    /// </summary>
    internal AggregationPartition RowPartition()
    {
        TableArrays arrays = TableArrays.Uncounted;
        return new AggregationPartition(_plan, _settled, _columns, _inputs, sorted: false, source: _source, keys: Kind.Appending(arrays), arrays: arrays);
    }

    /// <summary>Counts rows a lane folded apart from its cache.</summary>
    internal void Bypassed(int rows) => Atomic.Add(ref _bypassed, rows);

    /// <summary>
    /// What the statistics say of the key, as a lane's cache reads it: no table of groups by value
    /// sized on the source's rows, which every lane would fill whole over its pass; one of 2^16
    /// values stays.
    /// </summary>
    internal static KeyFacts? CacheFacts(KeyFacts? facts) => facts is { } known ? known with { Rows = -1 } : null;

    /// <summary>A lane's side of the core.</summary>
    internal LaneCore Lane() => new LaneCore(this);

    /// <summary>Whether slot <paramref name="slot"/> folds rows, and so merges.</summary>
    internal bool Folds(int slot) => _inputs[slot] != AggregationPartition.Settled;

    /// <summary>
    /// A group's bytes in a table: its slot at the table's load, its key, its record. A key wider than 16
    /// bytes is in slots of its hash and its group, 8 bytes four tenths full (<see cref="WideKeyTable{TValue}"/>),
    /// not in slots that hold it: a tuple of 64 bytes counted so took sub-tables of half the groups they
    /// held in their bytes.
    /// </summary>
    private static long GroupBytes(int keyBytes, int recordBytes) =>
        (keyBytes > 2 * sizeof(ulong) ? sizeof(ulong) * 10L / 4 : (keyBytes + sizeof(int)) * 5L / 3) + keyBytes + recordBytes;

    /// <summary>Marks the core as the query's state: a lane's cache filled.</summary>
    internal void Engage()
    {
        if (Volatile.Read(ref _engaged) == 0)
        {
            Interlocked.Exchange(ref _engaged, 1);
        }
    }

    /// <summary>Counts a cache copied into its batches, and its groups.</summary>
    internal void Flushed(int groups)
    {
        Atomic.Increment(ref _flushes);
        Atomic.Add(ref _flushed, groups);
    }

    /// <summary>Counts the bytes of a sub-table a burst reads again.</summary>
    internal void Reloaded(long bytes) => Atomic.Add(ref _reloaded, bytes);

    /// <summary>
    /// The bytes of the slabs that <paramref name="entries"/> entries scattered over the parts may take at most, for a lane that
    /// holds <paramref name="free"/> batches to fill: a batch opened on every part, and one more each time one is full.
    /// </summary>
    internal long SlabBytes(long entries, int free)
    {
        long batches = BatchesFor(entries) - free;
        return batches <= 0 ? 0 : (batches + SlabBatches - 1) / SlabBatches * SlabBatches * _batchWords * sizeof(ulong);
    }

    /// <summary>The bytes of batches that emptying a lane's table of <paramref name="groups"/> groups takes (<see cref="LaneCore.Empty"/>): exactly its entries', for one that goes out in batches of its own.</summary>
    internal long EmptyingBytes(int groups) =>
        groups <= Math.Max(Capacity, AggregationPartition.SampledRows) ? SlabBytes(groups, free: 0) : (long)groups * Shape.Words * sizeof(ulong);

    /// <summary>The batches of a slab, cut from one array.</summary>
    internal const int SlabBatches = 64;

    /// <summary>
    /// A slab of new batches, linked first to last, for <paramref name="lane"/> to fill: one large
    /// block, which the collector neither copies nor clears, from the core's account, which takes it back
    /// at the end; past the query's budget for a lane that turned to the core under pressure.
    /// </summary>
    internal PartBatch NewSlab(LaneCore lane)
    {
        Atomic.Add(ref _batches, SlabBatches);
        Block<ulong> slab = _account.Rent<ulong>(SlabBatches * _batchWords, zeroed: false, overdraw: lane.Pressed, lane.Step);
        lock (_freeGate)
        {
            if (_slabsLet.TryPop(out int place))
            {
                _slabs[place] = slab;
            }
            else
            {
                place = _slabs.Count;
                _slabs.Add(slab);
            }

            if (_bare is { } bare)
            {
                _bare = bare.Cut(slab, place, SlabBatches, _batchWords);
                return bare;
            }

            PartBatch first = PartBatch.Linked(slab, place, SlabBatches, _batchWords, _batchEntries);
            Made(first, SlabBatches);
            return first;
        }
    }

    /// <summary>
    /// The slabs no batch of which is being filled or holds an entry, given back to the query: what a spill leaves of the
    /// batches it wrote. All of them, or, with <paramref name="some"/>, only once there are half as many batches waiting to be
    /// filled again as the last time some were left.
    /// </summary>
    /// <remarks>
    /// Kept to the end of the pass, they were what a query that had written every group of its core still held: up to 40 MiB
    /// of empty batches, which eight queries under a limit of 512 MiB kept from each other while they waited for memory.
    /// </remarks>
    internal void LetIdleSlabs(bool some = false)
    {
        lock (_freeGate)
        {
            if (_freeCount < (some ? _idleAt : SlabBatches))
            {
                return;
            }

            using Vorticity.Arrays.Decoders.Canonical.Scratch<int> scratch = new(_slabs.Count, stackalloc int[128]);
            Span<int> idle = scratch.Span[.._slabs.Count];
            idle.Clear();
            for (PartBatch? batch = _free; batch is not null; batch = batch.Next)
            {
                idle[batch.Slab]++;
            }

            // The batches of the slabs let go taken off those to fill, each slab's gathered in a chain of its own.
            PartBatch? kept = null;
            int left = 0;
            Dictionary<int, PartBatch>? let = null;
            for (PartBatch? batch = _free; batch is not null;)
            {
                PartBatch? next = batch.Next;
                if (idle[batch.Slab] == SlabBatches)
                {
                    let ??= [];
                    batch.Next = let.GetValueOrDefault(batch.Slab);
                    let[batch.Slab] = batch;
                }
                else
                {
                    batch.Next = kept;
                    kept = batch;
                    left++;
                }

                batch = next;
            }

            _free = kept;
            _freeCount = left;
            _idleAt = left + Math.Max(SlabBatches, left / 2);
            foreach ((int slab, PartBatch first) in let ?? [])
            {
                _bare = first.Uncut(_bare);
                _account.Return(_slabs[slab]);
                _slabs[slab] = default;
                _slabsLet.Push(slab);
            }
        }
    }

    /// <summary>
    /// A batch of <paramref name="entries"/> entries in an array of its own, past the budget: a part's
    /// share of a lane's table emptied into the core under pressure, which its part gives
    /// back once applied (<see cref="Drop"/>).
    /// </summary>
    internal PartBatch NewAlone(int entries, LaneCore lane)
    {
        Block<ulong> words = _account.Rent<ulong>(entries * Shape.Words, zeroed: false, overdraw: true, lane.Step);
        Atomic.Add(ref _alone, words.Length * sizeof(ulong));
        PartBatch batch = PartBatch.Own(words, entries);
        lock (_freeGate)
        {
            Made(batch, 1);
        }

        return batch;
    }

    // The batches the core made, every one, which the process keeps once its slabs go, linked through their MadeNext:
    // under _freeGate. A list in an array of the core's own grew with the batches, a slot each, at every query.
    private PartBatch? _madeBatches;
    private int _madeCount;

    /// <summary>The <paramref name="count"/> batches linked from <paramref name="first"/> counted among those the core made, under <c>_freeGate</c>.</summary>
    private void Made(PartBatch first, int count)
    {
        PartBatch batch = first;
        for (int b = 0; b < count; b++)
        {
            batch.MadeNext = _madeBatches;
            _madeBatches = batch;
            _madeCount++;
            if (b + 1 < count)
            {
                batch = batch.Next!;
            }
        }
    }

    /// <summary>A batch of its own applied: its array leaves the query's count, to the next collection.</summary>
    internal void Drop(PartBatch batch)
    {
        _account.Drop(batch.Words);
        Atomic.Add(ref _alone, -batch.Words.Length * sizeof(ulong));
    }

    /// <summary>The bytes of the batches of their own not applied yet: memory that comes back as their parts apply them.</summary>
    internal long AloneBytes => Atomic.Read(ref _alone);

    /// <summary>
    /// The batches lanes gave back for any lane, linked, and their <paramref name="count"/>, <paramref name="most"/> of them at
    /// most; null when there is none.
    /// </summary>
    internal PartBatch? TakeShared(out int count, int most = int.MaxValue)
    {
        lock (_freeGate)
        {
            PartBatch? first = _free;
            count = Math.Min(_freeCount, most);
            if (count == _freeCount)
            {
                _free = null;
                _freeCount = 0;
                return first;
            }

            PartBatch last = first!;
            for (int b = 1; b < count; b++)
            {
                last = last.Next!;
            }

            _free = last.Next;
            _freeCount -= count;
            last.Next = null;
            return first;
        }
    }

    /// <summary>The batches a lane may open at most to scatter <paramref name="entries"/> entries over the parts: one on every part, and one more each time one is full.</summary>
    internal long BatchesFor(long entries) => PartCount + (entries / _batchEntries);

    /// <summary>Gives <paramref name="count"/> batches, <paramref name="first"/> to <paramref name="last"/> linked, to any lane.</summary>
    internal void GiveShared(PartBatch first, PartBatch last, int count)
    {
        lock (_freeGate)
        {
            last.Next = _free;
            _free = first;
            _freeCount += count;
        }
    }

    /// <summary>
    /// A sub-table of a part, empty, holding the groups whose hashes share <paramref name="depth"/> bits past the part's,
    /// those bits <paramref name="prefix"/>.
    /// </summary>
    internal SubTable NewTable(int depth, int prefix = 0)
    {
        TableArrays account = _readBack ?? _account;
        AggregateSlot[] slots = AggregationPartition.NewSlots(_plan, _settled, _source, out GroupRecords? records, account, _layout);
        return new SubTable(Kind.ForTable(account), slots, records, depth) { Prefix = prefix };
    }

    /// <summary>The groups past which a sub-table splits.</summary>
    internal long TableGroups => _tableGroups;

    /// <summary>
    /// Pushes a full batch onto its part's stack and counts its entries; past the part's threshold, a
    /// lane applies the stack if no other lane holds the part. At the end, <paramref name="lane"/> is
    /// null: the batch only waits.
    /// </summary>
    internal void Deposit(int index, PartBatch batch, LaneCore? lane)
    {
        CorePart part = _parts[index];
        PartBatch? head = Volatile.Read(ref part.Head.Value);
        while (true)
        {
            batch.Next = head;
            PartBatch? seen = Interlocked.CompareExchange(ref part.Head.Value, batch, head);
            if (ReferenceEquals(seen, head))
            {
                break;
            }

            head = seen;
        }

        long pending = Interlocked.Add(ref part.Pending.Value, batch.Count);
        if (lane is null)
        {
            Pend(batch.Count);
            return;
        }

        lane.Deposited(batch.Count);

        // A lane turning to the core deposits its table and bursts nothing: the sub-tables would grow
        // before the table they replace is given back. The next lane's deposit applies them. Nor does a lane burst while
        // a Distinct's reader is behind: the values a burst tells would pass what may wait for it, and the lane awaits the
        // reader after its batch.
        if (pending > Threshold(part) && !lane.Turning && Emitter is not { Overflowing: true })
        {
            Burst(part, lane);
        }
    }

    /// <summary>
    /// Whether a part's stack of <paramref name="pending"/> entries waits for room: under pressure, while
    /// a lane still holds a table it gives back, or when the core spills, when the budget could not take
    /// a group an entry, twice over for a doubling, and a split's two halves at the sub-tables' bound.
    /// Its lane waits for the next table given back, or spills, before its next batch.
    /// </summary>
    private bool Waits(long pending, out Room room) => !Affords(pending, out room) && (Pressure is { Holding: true } || CanSpill);

    /// <summary>The most a part's application of <paramref name="pending"/> entries may take: a group an entry, twice over for a doubling, and a split's two halves.</summary>
    private long Growth(long pending) => (2 * pending * _groupBytes) + (2 * _tableBytes);

    /// <summary>
    /// The entries pending past which a part is applied: its floor, or α times its groups; none while a
    /// burst reduces nothing (<see cref="Defers"/>).
    /// </summary>
    private long Threshold(CorePart part) => Defers ? long.MaxValue : Math.Max(Floor, (long)Alpha * Volatile.Read(ref part.Groups));

    /// <summary>The entries the query applies before it judges whether its bursts reduce: a few parts' floors.</summary>
    private const long JudgedEntries = 4L * DefaultFloor;

    /// <summary>
    /// Whether the parts wait for the end rather than burst: past the query's first applications, an entry
    /// applied made a group three times in four or more, and the budget could still grant half its ceiling.
    /// Such a burst only moves entries into sub-tables that split at the end, their groups moved again:
    /// ten million keys over forty million rows at fourteen lanes took 205 ms with no burst against 273,
    /// their peak 1.30 GB against 1.57. A million keys, each forty times, reduce: they burst.
    /// </summary>
    private bool Defers
    {
        get
        {
            long applied = Atomic.Read(ref _applied);
            return applied >= JudgedEntries && Atomic.Read(ref _made) * 4 >= applied * 3
                && (_memory is null || _memory.CanGrow(_memory.Ceiling / 2));
        }
    }

    /// <summary>Applies the part's stack while the lock is free and the count past the threshold, unless it waits for room (<see cref="Waits"/>).</summary>
    private void Burst(CorePart part, LaneCore lane)
    {
        CoreApplier applier = lane.Applier;
        while (part.Gate.TryEnter())
        {
            Room room = default;
            try
            {
                if (Waits(Volatile.Read(ref part.Pending.Value), out room))
                {
                    lane.Starved = true;
                    return;
                }

                int applied = applier.Apply(part, Interlocked.Exchange(ref part.Head.Value, null), burst: true);
                Interlocked.Add(ref part.Pending.Value, -applied);
                Atomic.Increment(ref _bursts);

                // A burst that found the stack empty makes no progress: a lane that failed while it
                // applied took the stack and left its count, and the next would spin on the lock forever.
                if (applied == 0)
                {
                    return;
                }
            }
            finally
            {
                part.Gate.Exit();
                LetApplied(room);
            }

            // A full fence: the release alone would let the read pass it.
            Interlocked.MemoryBarrier();
            if (Volatile.Read(ref part.Pending.Value) <= Threshold(part))
            {
                return;
            }
        }
    }

    /// <summary>Counts entries deposited, or applied when negative, and the most pending at once: a lane's deposits come a few batches at a time, which leaves the peak a few batches a lane short.</summary>
    internal void Pend(int entries)
    {
        long now = Atomic.Add(ref _pending, entries);
        long peak = Atomic.Read(ref _pendingPeak);
        while (now > peak)
        {
            long seen = Atomic.CompareExchange(ref _pendingPeak, now, peak);
            if (seen == peak)
            {
                break;
            }

            peak = seen;
        }
    }

    /// <summary>Counts entries applied and the groups they made.</summary>
    internal void Applied(int entries, int groups)
    {
        Atomic.Add(ref _applied, entries);
        Atomic.Add(ref _made, groups);
    }

    /// <summary>
    /// Before the end applies <paramref name="entries"/> entries to a part: its sub-tables split down to
    /// the depth the groups they will make need, at the share of an entry that made a group over the
    /// pass (every one when none was applied), each to three quarters of its bound. A group then goes
    /// once to its sub-table, rather than through every split on its way: keys met once went through
    /// three or four.
    /// </summary>
    internal void Presplit(CorePart part, int entries, CoreApplier applier)
    {
        long applied = Atomic.Read(ref _applied);
        double share = applied > 0 ? (double)Atomic.Read(ref _made) / applied : 1;
        long expected = part.Groups + (long)(entries * share);
        long target = Math.Max(1, _tableGroups * 3 / 4);
        if (expected <= part.Tables.Count * target)
        {
            return;
        }

        int depth = Math.Min(MostDepth, part.Shared + (int)Math.Ceiling(Math.Log2((double)expected / target)));
        for (int t = 0; t < part.Tables.Count; t++)
        {
            while (part.Tables[t].Depth < depth)
            {
                Split(part, t, applier);
            }
        }
    }

    /// <summary>Splits the sub-table at <paramref name="index"/> of the part, and its halves, while one holds more groups than a sub-table's bound.</summary>
    internal void SplitPast(CorePart part, int index, CoreApplier applier)
    {
        SubTable table = part.Tables[index];
        if (table.Keys.Count <= _tableGroups || table.Depth >= MostDepth)
        {
            return;
        }

        int upper = Split(part, index, applier);
        SplitPast(part, index, applier);
        SplitPast(part, upper, applier);
    }

    /// <summary>
    /// Splits a sub-table on the next bit of its keys' hashes, past those its place in the directory
    /// takes: the groups whose bit is clear stay at <paramref name="index"/>, the others go to a sub-table
    /// added at the end, the directory doubled first when the sub-table took all its bits.
    /// </summary>
    /// <returns>The index of the sub-table added.</returns>
    internal int Split(CorePart part, int index, CoreApplier applier)
    {
        SubTable table = part.Tables[index];
        int depth = table.Depth;
        if (depth == part.Depth)
        {
            part.Grow();
        }

        // Each half made at the bound, with a batch's room past it: it then never grows before it
        // splits in turn, and its arrays are the blocks the split before gave back.
        applier.Halves(table.Keys, PartShift - 1 - depth, out ReadOnlySpan<int> clear, out ReadOnlySpan<int> set);
        SubTable lower = NewTable(depth + 1, table.Prefix << 1);
        SubTable upper = NewTable(depth + 1, (table.Prefix << 1) | 1);
        int room = (int)_tableGroups + _batchEntries;
        lower.Reserve(room);
        upper.Reserve(room);
        Move(table, clear, lower, applier);
        Move(table, set, upper, applier);
        table.Release();
        int added = part.Tables.Count;
        part.Tables[index] = lower;
        part.Tables.Add(upper);

        // The directory is indexed by the hash's top bits (Grow doubles each place into two neighbours), so the sub-table's
        // places are the run its bits begin, and its upper half's the second half of that run: written whole, where a walk
        // of the whole directory, two to the twenty-fourth places at its deepest, met every split.
        int below = part.Depth - depth - 1;
        int start = upper.Prefix << below;
        Block<int> directory = part.Directory;
        System.Diagnostics.Debug.Assert(directory[start] == index, "A sub-table's places are the run its prefix begins.");
        directory.AsSpan(start, 1 << below).Fill(added);

        Interlocked.Increment(ref _splits);
        return added;
    }

    /// <summary>The groups <paramref name="groups"/> of a sub-table merged into another, keys and states.</summary>
    private void Move(SubTable from, ReadOnlySpan<int> groups, SubTable into, CoreApplier applier)
    {
        Span<int> map = applier.Map(groups.Length);
        from.Keys.MergeInto(into.Keys, groups, map);
        Merge(from.Slots, groups, into, map);
    }

    /// <summary>The states of <paramref name="groups"/> of <paramref name="from"/> merged into <paramref name="into"/>'s groups <paramref name="map"/>.</summary>
    internal void Merge(AggregateSlot[] from, ReadOnlySpan<int> groups, SubTable into, ReadOnlySpan<int> map)
    {
        AggregateSlot[] slots = into.Slots;
        int count = into.Keys.Count;
        for (int s = 0; s < slots.Length; s++)
        {
            slots[s].EnsureGroups(count);
            if (Folds(s))
            {
                slots[s].MergeFrom(from[s], groups, map);
            }
        }
    }

    /// <summary>
    /// The end of the pass: every lane's cache and open batches deposited, every part's stack applied,
    /// the parts taken from a queue by up to <paramref name="degree"/> workers, the lanes' null groups
    /// merged into the first part, and the sub-tables read as one. A part spilled, or one its budget
    /// cannot apply its stack into, writes its stack to the scratch instead, and comes back when it is
    /// delivered, after the parts held in memory.
    /// </summary>
    /// <returns>
    /// The groups' keys and slots of the parts held in memory, the bytes the core held at the end past
    /// the lanes' caches, its sub-tables and every batch made, and the parts spilled.
    /// </returns>
    internal async ValueTask<(GroupKeys Keys, AggregateSlot[] Slots, long Bytes, CorePart[] Spilled)> FinishAsync(
        AggregationPartition[] lanes, int degree, CancellationToken cancellationToken)
    {
        using CancellationTokenSource failed = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        CancellationToken token = failed.Token;
        await CloseAsync(SessionLanes, lanes, failed).ConfigureAwait(false);

        // The parts applied by the caller and by workers beside it, each on a lane of the session's it holds.
        int[] queue = [-1];
        int workers = Math.Clamp(degree, 1, PartCount);
        if (workers == 1)
        {
            await ApplyPartsAsync(queue, token).ConfigureAwait(false);
        }
        else
        {
            await Execution.Lanes.RunAsync(SessionLanes, workers, _ => ApplyPartsAsync(queue, token), failed).ConfigureAwait(false);
        }

        long bytes = (Atomic.Read(ref _batches) * _batchWords * sizeof(ulong)) + MergeNulls(lanes);
        List<GroupKeys> keys = [];
        List<AggregateSlot[]> slots = [];
        List<CorePart> spilled = [];
        foreach (CorePart part in _parts)
        {
            if (part.Runs is not null)
            {
                spilled.Add(part);
                continue;
            }

            foreach (SubTable table in part.Tables)
            {
                table.DropUnmet();
                keys.Add(table.Keys);
                slots.Add(table.Slots);
                bytes += table.Footprint;
            }
        }

        if (keys.Count == 0)
        {
            SubTable empty = NewTable(0);
            keys.Add(empty.Keys);
            slots.Add(empty.Slots);
        }

        // The slabs, every batch applied, go back to the pool, and what the account kept reserved of
        // the sub-tables' arrays to the query: the result keeps this account, not what it held. A core
        // with parts spilled keeps its account for the parts it brings back, each exact under its
        // budget, and clears it once the last is delivered.
        LetSlabs();
        if (spilled.Count == 0)
        {
            _account.Clear();
        }
        else
        {
            _account.Overdraws = false;
        }

        (GroupKeys joined, AggregateSlot[] joinedSlots, _) = AggregationEngine.Joined([.. keys], [.. slots], keys.Count);
        return (joined, joinedSlots, bytes, [.. spilled]);
    }

    /// <summary>
    /// The slabs of the batches given back to the account, every batch applied or spilled: no lane fills
    /// one again; the batches kept by the process for the next queries.
    /// </summary>
    private void LetSlabs()
    {
        lock (_freeGate)
        {
            _free = null;
            _bare = null;
            for (int s = 0; s < _slabs.Count; s++)
            {
                if (!_slabs[s].IsDefault)
                {
                    _account.Return(_slabs[s]);
                }
            }

            _slabs.Clear();
            _slabsLet.Clear();
            PartBatch.Keep(_madeBatches, _madeCount);
            _madeBatches = null;
            _madeCount = 0;
        }
    }

    /// <summary>
    /// The groups of a part applied, or let go when negative, delivered part by part: the most the
    /// parts held at once is the result's peak.
    /// </summary>
    internal void Held(long groups)
    {
        long held = Atomic.Add(ref _heldGroups, groups);
        long peak;
        while (held > (peak = Atomic.Read(ref _peakGroups)) && Atomic.CompareExchange(ref _peakGroups, held, peak) != peak)
        {
        }
    }

    /// <summary>The most groups the parts applied and not let go held at once, delivered part by part.</summary>
    internal long PeakGroups => Atomic.Read(ref _peakGroups);

    /// <summary>Every lane's cache and open batches deposited, the lanes side by side, for the end to apply.</summary>
    private static ValueTask CloseAsync(Execution.LaneBudget budget, AggregationPartition[] lanes, CancellationTokenSource failed) =>
        Execution.Lanes.ForAsync(budget, lanes.Length, lanes.Length, l => lanes[l].Core!.Close(lanes[l]), failed.Token);

    /// <summary>The session's lanes, which the end of the pass spreads over; the process's for a core of no source.</summary>
    private Execution.LaneBudget SessionLanes => _source?.Session.Lanes ?? Execution.LaneBudget.Process;

    /// <summary>
    /// A lane's cache, and the partition it bypasses it with, keep their null group, which no batch
    /// carries: they meet in the first part's first sub-table, where the parts cut the null to.
    /// </summary>
    /// <returns>The bytes of the partitions the lanes bypassed their caches with.</returns>
    private long MergeNulls(AggregationPartition[] lanes)
    {
        long bytes = 0;
        foreach (AggregationPartition lane in lanes)
        {
            MergeNull(lane);
            if (lane.Core!.Rows is { } apart)
            {
                MergeNull(apart);
                bytes += apart.Footprint;
            }
        }

        return bytes;
    }

    /// <summary>
    /// The end of the pass delivered part by part, when no order needs every
    /// group at once: every lane's cache and open batches deposited, then the parts applied by up to
    /// <paramref name="degree"/> less one workers in the background, each built into its batches by
    /// <paramref name="builder"/> and let go by the worker that applied it, its batches handed to the
    /// result; and by the result's reader, which applies and builds the next part no worker took rather
    /// than wait for one; the null groups in a part of their own, and the parts spilled after.
    /// </summary>
    internal async ValueTask<CoreParts> FinishPartedAsync(
        AggregationPartition[] lanes, int degree, AggregationPlan plan, PartBuilder builder, CancellationToken cancellationToken)
    {
        CancellationTokenSource stopping = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            await CloseAsync(SessionLanes, lanes, stopping).ConfigureAwait(false);
        }
        catch
        {
            stopping.Dispose();
            throw;
        }

        // The null groups join a part of their own now, while the lanes' partitions still hold them. Each
        // part delivered gives its arrays back to the account, which the parts still applied take again.
        CorePart? nulls = NullPart(lanes);

        // The parts built ahead of the reader, a worker's each at most, then the workers wait for it.
        int workers = Math.Clamp(degree - 1, 0, PartCount);
        Channel<PartResult> built = Channel.CreateBounded<PartResult>(new BoundedChannelOptions(Math.Max(1, workers)) { SingleReader = true });
        int[] queue = [-1];
        CancellationToken token = stopping.Token;

        // Each worker on a lane of the session's it holds, as many as are free: the reader builds the parts none took.
        // The flow that completes the channel once they ended: its end and its failure are the channel's, which the reader
        // drains to its completion, and it never throws.
        Task[] applying = Execution.Lanes.Start(SessionLanes, workers, _ => PublishPartsAsync(queue, built.Writer, builder, token));
        _ = CompleteAsync(applying, built.Writer, stopping);
        return new CoreParts(this, built.Reader, queue, stopping, plan, builder, nulls);
    }

    /// <summary>
    /// The workers awaited, the result's channel completed, with their failure if any, which its reader
    /// then throws. It never throws itself.
    /// </summary>
    private static async Task CompleteAsync(Task[] workers, ChannelWriter<PartResult> writer, CancellationTokenSource stopping)
    {
        try
        {
            await AggregationEngine.GuardedAsync(workers, stopping).ConfigureAwait(false);
            writer.Complete();
        }
        catch (Exception failure)
        {
            writer.Complete(failure);
        }
    }

    /// <summary>
    /// The next part no worker took, applied by the result's reader rather than wait for a worker:
    /// whether there was one to take, and the part when it holds groups in memory, null when it spilled.
    /// </summary>
    internal async ValueTask<(bool Taken, CorePart? Part)> ApplyNextAsync(int[] queue, CoreApplier applier, CancellationToken cancellationToken)
    {
        int index = Interlocked.Increment(ref queue[0]);
        if (index >= PartCount)
        {
            return (false, null);
        }

        CorePart part = _parts[index];
        await ApplyPartAsync(part, applier, cancellationToken).ConfigureAwait(false);
        return (true, part.Runs is null && part.Tables.Count > 0 ? part : null);
    }

    /// <summary>
    /// Every part applied, by the workers and the reader: no batch is read again, and the slabs and
    /// what the account kept reserved of the pass leave the query's count, the parts delivered from now on with
    /// them, and the parts spilled brought back under the budget alone.
    /// </summary>
    internal void AppliedAll()
    {
        LetSlabs();
        _account.Clear();
        _account.Overdraws = false;
        Volatile.Write(ref _allApplied, true);
    }

    /// <summary>
    /// A worker's parts applied, as <see cref="ApplyPartsAsync"/> does, each built into its batches, let
    /// go, and its batches handed to the result, unless it spilled.
    /// </summary>
    private async ValueTask PublishPartsAsync(int[] queue, ChannelWriter<PartResult> writer, PartBuilder builder, CancellationToken cancellationToken)
    {
        CoreApplier applier = new CoreApplier(this, lane: null);
        int index;
        while ((index = Interlocked.Increment(ref queue[0])) < PartCount)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CorePart part = _parts[index];
            await ApplyPartAsync(part, applier, cancellationToken).ConfigureAwait(false);
            if (part.Runs is not null || part.Tables.Count == 0)
            {
                continue;
            }

            PartResult result = await BuildAsync(part, builder, cancellationToken).ConfigureAwait(false);
            try
            {
                // The reader makes room, which takes a lane to do it.
                await Execution.HeldLane.AwaitAsync(writer.WriteAsync(result, cancellationToken)).ConfigureAwait(false);
            }
            catch
            {
                builder.Give(result);
                throw;
            }

            // The result's reader goes on in the pool's queue, behind the workers, which hold every
            // thread of it: each worker queues itself behind it after each part.
            await Execution.Lanes.YieldBehind();
            await Execution.HeldLane.GiveWayAsync(cancellationToken).ConfigureAwait(false);
        }

        applier.Release();
    }

    /// <summary>
    /// A part in memory built into its batches by <paramref name="builder"/>, its operators applied, then
    /// let go: its groups held until then.
    /// </summary>
    internal async ValueTask<PartResult> BuildAsync(CorePart part, PartBuilder builder, CancellationToken cancellationToken)
    {
        (GroupKeys keys, AggregateSlot[] slots) = Joined(part);
        Held(keys.Count);
        int count = keys.Count;
        Block<int> order = AggregationEngine.LentOrder(count);
        bool built = false;
        try
        {
            AggregationOutcome outcome = new AggregationOutcome(_plan, slots, keys, AggregationEngine.Shuffled(order, count), count) { Memory = _memory };
            PartResult result = await builder.BuildAsync(outcome, cancellationToken).ConfigureAwait(false);
            built = true;
            return result;
        }
        finally
        {
            Held(-count);

            // An order whose build failed may still be read by a ranking the build started: left to the collector, not
            // rented again.
            if (built)
            {
                Blocks.Return(order);
            }

            Let(part);
        }
    }

    /// <summary>The parts written to the scratch, to bring back after those held in memory.</summary>
    internal CorePart[] SpilledList() => Array.FindAll(_parts, part => part.Runs is not null);

    /// <summary>
    /// The result read whole delivered, its query's memory given back: the sub-tables of the parts held in memory, its
    /// groups, give their arrays back to the pool for the next query, counted nowhere. Left to the collector, the
    /// core's distinct of 4M values made its 360 MB of sub-tables again at every question.
    /// </summary>
    internal void LetDelivered()
    {
        _account.Forget();
        foreach (CorePart part in _parts)
        {
            if (part.Runs is not null)
            {
                continue;
            }

            foreach (SubTable table in part.Tables)
            {
                table.Release();
            }

            part.Tables.Clear();
            part.LetDirectoryGo();
        }
    }

    /// <summary>A part's sub-tables read as one, once it is back in memory: its keys and its slots.</summary>
    internal (GroupKeys Keys, AggregateSlot[] Slots) Joined(CorePart part)
    {
        // Arrays of the tables' count, where lists grew, then were copied to arrays: a part's keys and
        // slots made four times.
        int count = Math.Max(1, part.Tables.Count);
        GroupKeys[] keys = new GroupKeys[count];
        AggregateSlot[][] slots = new AggregateSlot[count][];
        if (part.Tables.Count == 0)
        {
            SubTable empty = NewTable(0);
            keys[0] = empty.Keys;
            slots[0] = empty.Slots;
        }

        for (int t = 0; t < part.Tables.Count; t++)
        {
            SubTable table = part.Tables[t];
            table.DropUnmet();
            keys[t] = table.Keys;
            slots[t] = table.Slots;
        }

        (GroupKeys joined, AggregateSlot[] joinedSlots, _) = AggregationEngine.Joined(keys, slots, count);
        return (joined, joinedSlots);
    }

    /// <summary>The null group of a lane's partition, if it has one, merged into the first part's first sub-table.</summary>
    private void MergeNull(AggregationPartition partition)
    {
        if (partition.Keys!.NullNumber < 0)
        {
            return;
        }

        CorePart first = _parts[0];
        if (first.Tables.Count == 0)
        {
            first.Tables.Add(NewTable(0));
        }

        MergeNull(partition, first.Tables[first.Directory[0]]);
    }

    /// <summary>The null group of a lane's partition, if it has one, merged into <paramref name="home"/>; told to the emitter the first time.</summary>
    private void MergeNull(AggregationPartition partition, SubTable home)
    {
        int nullGroup = partition.Keys!.NullNumber;
        if (nullGroup < 0)
        {
            return;
        }

        int before = home.Keys.Count;
        ReadOnlySpan<int> groups = [nullGroup];
        Span<int> map = stackalloc int[1];
        partition.Keys.MergeInto(home.Keys, groups, map);
        Merge(partition.Slots, groups, home, map);
        if (Emitter is { } emitter && home.Keys.Count > before)
        {
            emitter.EmitAlone(home.Keys, before, home.Keys.Count);
        }
    }

    /// <summary>What the core tells of each group it makes, a <c>Distinct</c>'s reader; null for none.</summary>
    internal CoreEmitter? Emitter => _plan.Emitter;

    /// <summary>
    /// The lanes' null groups, and those of the partitions they bypassed their caches with, merged into a
    /// part of their own, apart from the parts the workers apply and spill: delivered as one more part;
    /// null when no lane met a null key.
    /// </summary>
    private CorePart? NullPart(AggregationPartition[] lanes)
    {
        CorePart? nulls = null;
        foreach (AggregationPartition lane in lanes)
        {
            foreach (AggregationPartition? partition in (AggregationPartition?[])[lane, lane.Core!.Rows])
            {
                if (partition?.Keys is { NullNumber: >= 0 })
                {
                    nulls ??= new CorePart();
                    if (nulls.Tables.Count == 0)
                    {
                        nulls.Tables.Add(NewTable(0));
                    }

                    MergeNull(partition, nulls.Tables[0]);
                }
            }
        }

        return nulls;
    }

    /// <summary>
    /// Applies every part's stack now, with <paramref name="lane"/>'s applier: a lane turned at the end of
    /// the pass under pressure, whose entries become groups while the memory its table gave
    /// back is free, and go to the scratch once the budget holds no more of them (<see cref="ApplyPartAsync"/>).
    /// </summary>
    /// <remarks>Between two parts it waits for a <c>Distinct</c>'s reader when the values told it pass what may wait.</remarks>
    internal async ValueTask ApplyAllAsync(LaneCore lane, CancellationToken cancellationToken)
    {
        CoreApplier applier = lane.Applier;
        foreach (CorePart part in _parts)
        {
            if (Volatile.Read(ref part.Head.Value) is null)
            {
                continue;
            }

            await ApplyPartAsync(part, applier, cancellationToken).ConfigureAwait(false);
            if (Emitter is { Overflowing: true } emitter)
            {
                await emitter.ReaderAsync(_memory, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Applies the parts a worker takes from the queue, the last taken in <paramref name="queue"/>'s one
    /// element, each its whole stack. A part spilled writes its stack to the scratch; one whose budget
    /// cannot take its stack's groups is spilled first.
    /// </summary>
    private async ValueTask ApplyPartsAsync(int[] queue, CancellationToken cancellationToken)
    {
        CoreApplier applier = new CoreApplier(this, lane: null);
        int index;
        while ((index = Interlocked.Increment(ref queue[0])) < PartCount)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await ApplyPartAsync(_parts[index], applier, cancellationToken).ConfigureAwait(false);

            // A Distinct's values told past what may wait for its reader: the worker waits for it between two parts, on a
            // task, where the application under the part's lock could not.
            if (Emitter is { Overflowing: true } emitter)
            {
                await emitter.ReaderAsync(_memory, cancellationToken).ConfigureAwait(false);
            }
        }

        applier.Release();
    }

    /// <summary>A part's whole stack applied; a part spilled, or one whose budget cannot take its stack's groups once it spills, writes the stack to the scratch instead.</summary>
    private async ValueTask ApplyPartAsync(CorePart part, CoreApplier applier, CancellationToken cancellationToken)
    {
        Room room = default;
        if (Spills && (part.Runs is not null || !Affords(Volatile.Read(ref part.Pending.Value), out room)))
        {
            await Execution.HeldLane.AwaitAsync(new ValueTask(_spilling.WaitAsync(cancellationToken))).ConfigureAwait(false);
            try
            {
                if (part.Runs is null && part.Tables.Count > 0)
                {
                    await EvictAsync(part, cancellationToken).ConfigureAwait(false);
                }

                await WritePendingAsync(part, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _spilling.Release();
            }

            return;
        }

        try
        {
            int applied = applier.Apply(part, Interlocked.Exchange(ref part.Head.Value, null), burst: false);
            Interlocked.Add(ref part.Pending.Value, -applied);
        }
        finally
        {
            LetApplied(room);
        }
    }

    /// <summary>What a stack is applied by: the bytes held for it, and those of the room it goes on by, which no other work does.</summary>
    private readonly record struct Room(long Held, long Seen);

    /// <summary>
    /// Whether the budget takes the groups of <paramref name="pending"/> entries applied at once (<see cref="Growth"/>): there is
    /// room for as much that no other work goes on by, or it is held now, <paramref name="room"/> to let go once they are applied
    /// (<see cref="LetApplied"/>). Looked at alone, the same room was found by every lane that applied a part.
    /// </summary>
    private bool Affords(long pending, out Room room)
    {
        room = default;
        if (_memory is not { } memory)
        {
            return true;
        }

        long most = Growth(pending);
        if (!memory.CanGrow(most))
        {
            return false;
        }

        if (memory.TrySee(most))
        {
            room = new Room(Held: 0, Seen: most);
            return true;
        }

        if (!_account.TryHold(most))
        {
            return false;
        }

        room = new Room(Held: most, Seen: 0);
        return true;
    }

    /// <summary>What a stack was applied by (<see cref="Affords"/>) let go, the stack applied.</summary>
    private void LetApplied(Room room)
    {
        if (room.Held > 0)
        {
            _account.LetHeld(room.Held);
        }

        if (room.Seen > 0)
        {
            _memory!.Unsee(room.Seen);
        }
    }

    /// <summary>What the core did, for the plan's last run.</summary>
    internal CoreRun Run()
    {
        int tables = Volatile.Read(ref _tablesLet);
        foreach (CorePart part in _parts)
        {
            tables += part.Tables.Count;
        }

        return new CoreRun(
            Alpha,
            Capacity,
            Atomic.Read(ref _flushes),
            Atomic.Read(ref _flushed),
            Atomic.Read(ref _bypassed),
            Atomic.Read(ref _bursts),
            Atomic.Read(ref _pendingPeak) * Shape.Words * sizeof(ulong),
            Atomic.Read(ref _reloaded),
            tables,
            Volatile.Read(ref _splits),
            Atomic.Read(ref _batches) * _batchWords * sizeof(ulong))
        {
            SpilledParts = SpilledParts,
            SpilledBytes = SpilledBytes,
            SpilledRuns = SpilledRuns,
            SpillReads = SpillReads,
            AppliedEntries = Atomic.Read(ref _applied),
            MadeGroups = Atomic.Read(ref _made),
            Reason = Reason,
            TurnedAfterRows = Atomic.Read(ref _turnedAfter),
        };
    }
}

/// <summary>
/// What the core of a run did: what the plan chose, then what the pass
/// counted, read by the tests and the bench.
/// </summary>
/// <param name="Alpha">The multiple of a part's groups its pending entries passed before a burst.</param>
/// <param name="Capacity">The groups of a lane's cache.</param>
/// <param name="Flushes">The times a lane's cache was copied into its batches.</param>
/// <param name="FlushedGroups">The groups the caches copied, an entry each.</param>
/// <param name="BypassedRows">The rows the lanes folded apart from their caches, a group each.</param>
/// <param name="Bursts">The stacks a lane applied during the pass.</param>
/// <param name="PendingPeakBytes">The most bytes of entries deposited and not yet applied at once.</param>
/// <param name="ReloadedBytes">The bytes of sub-tables a burst read again, holding groups already.</param>
/// <param name="Tables">The sub-tables at the end.</param>
/// <param name="Splits">The sub-tables split.</param>
/// <param name="BatchBytes">The bytes of every batch made.</param>
internal sealed record CoreRun(
    int Alpha, int Capacity, long Flushes, long FlushedGroups, long BypassedRows, long Bursts, long PendingPeakBytes, long ReloadedBytes, int Tables, int Splits,
    long BatchBytes)
{
    /// <summary>The parts the core wrote to its scratch.</summary>
    internal int SpilledParts { get; init; }

    /// <summary>The bytes it wrote there.</summary>
    internal long SpilledBytes { get; init; }

    /// <summary>The runs it wrote there, a part's groups each time some were.</summary>
    internal long SpilledRuns { get; init; }

    /// <summary>The reads of the scratch that brought them back.</summary>
    internal long SpillReads { get; init; }

    /// <summary>The entries the parts applied into their sub-tables, from the lanes' batches and from the scratch.</summary>
    internal long AppliedEntries { get; init; }

    /// <summary>The groups those entries made.</summary>
    internal long MadeGroups { get; init; }

    /// <summary>Why the query's groups went to the core.</summary>
    internal CoreReason Reason { get; init; }

    /// <summary>The rows the first lane to turn to the core had folded into its own table; -1 when no lane turned, the core taken from the start.</summary>
    internal long TurnedAfterRows { get; init; } = -1;
}

/// <summary>Why a query's groups went to the core.</summary>
internal enum CoreReason
{
    /// <summary>The plan asked for it (<see cref="AggregationPlan.Core"/>), the tests and the bench.</summary>
    Plan,

    /// <summary>A lane's first rows of a hashed key were nearly all new groups.</summary>
    FirstRows,

    /// <summary>A lane's first rows of an integer key numbered by value spread over its span as a key in no order spreads.</summary>
    Spread,

    /// <summary>A lane's budget could not let its table grow.</summary>
    Pressure,

    /// <summary>A lane's new groups came at a rate that did not fall, which its rows left would take past half a million.</summary>
    Projection,
}

/// <summary>Where a group's record and its key lie in an entry of a part's batch.</summary>
/// <param name="RecordWords">The words of a record, copied whole from a lane's cache.</param>
/// <param name="Words">The words of an entry.</param>
/// <param name="KeyOffset">The byte of an entry its key starts at: in the record's padding when it fits there, past the record otherwise.</param>
/// <param name="HashOffset">
/// The byte of an entry its key's hash lies at, four bytes, as a sub-table under no seed hashes it; -1 when
/// entries carry none.
/// </param>
internal readonly record struct EntryShape(int RecordWords, int Words, int KeyOffset, int HashOffset = -1)
{
    /// <summary>
    /// The entries of records laid out as <paramref name="layout"/>, or of none, and keys of <paramref name="keyBytes"/>, a power of two.
    /// A key wider than two words carries its hash, before the key, in the record's padding when there is
    /// room: the lane that scatters it has its words folded already, where the core folded them again,
    /// four products for a tuple (q10).
    /// </summary>
    internal static EntryShape Of(RecordLayout? layout, int keyBytes)
    {
        int recordWords = layout?.Stride ?? 0;
        int alignment = Math.Min(sizeof(ulong), keyBytes);
        int width = layout?.Width ?? 0;
        int hashOffset = -1;
        if (keyBytes > 2 * sizeof(ulong))
        {
            hashOffset = (width + sizeof(uint) - 1) & -sizeof(uint);
            width = hashOffset + sizeof(uint);
        }

        int keyOffset = (width + alignment - 1) & -alignment;
        int bytes = Math.Max(recordWords * sizeof(ulong), keyOffset + keyBytes);
        return new EntryShape(recordWords, (bytes + sizeof(ulong) - 1) / sizeof(ulong), keyOffset, hashOffset);
    }
}

/// <summary>
/// A lane's entries for one part: a group of its cache each, its record then
/// its key; deposited on the part's stack once full, linked there through <see cref="Next"/>, and taken
/// whole by the lane that applies the stack, which fills it again. Batches are cut from slabs, a lane's
/// at a time: a large array, which the collector neither copies nor clears.
/// </summary>
internal sealed class PartBatch
{
    // The batches cores let go of, linked by Next, for the next query's: a query of a group a row made
    // one for every 150 or so of its rows, 29 000 on 4M rows of six keys, which lived to its end on
    // the small object heap, copied by every collection.
    private static PartBatch? s_kept;
    private static int s_keptCount;

    // Kept as a holder of the registry of kept memory: all of them go when no query took one since the registry last asked,
    // and when a reservation needs the room. Kept outside it, 6 MB stayed for the process's life.
    private static readonly KeptWhole s_keeping = new KeptWhole(
        "part batches", static () => Volatile.Read(ref s_keptCount) * KeptBatchBytes, static () => (s_kept, s_keptCount) = (null, 0));

    /// <summary>The batches the process keeps for the next queries at most: some 6 MB.</summary>
    private const int MostKept = 1 << 17;

    /// <summary>What a batch kept holds, its slab let go: 6 MB for <see cref="MostKept"/> of them.</summary>
    private const long KeptBatchBytes = 48;

    internal PartBatch(Block<ulong> slab, int start, int capacity)
    {
        Words = slab;
        Start = start;
        Capacity = capacity;
    }

    /// <summary>The slab the entries lie in, at <see cref="EntryShape.Words"/> words each from <see cref="Start"/>.</summary>
    internal Block<ulong> Words { get; private set; }

    /// <summary>The slab's word the batch's first entry starts at.</summary>
    internal int Start { get; private set; }

    /// <summary>The entries the batch holds at most.</summary>
    internal int Capacity { get; private set; }

    /// <summary>The entries it holds.</summary>
    internal int Count;

    /// <summary>The batch below it on a stack, or in a lane's batches to fill.</summary>
    internal PartBatch? Next;

    /// <summary>The batch its core made before it, in the list of every batch the core made, which the process keeps once the query is done.</summary>
    internal PartBatch? MadeNext;

    /// <summary>The place of its slab among its core's; -1 for a batch of an array of its own (<see cref="Alone"/>).</summary>
    internal int Slab { get; private set; }

    /// <summary>
    /// Whether the batch is an array of its own, a part's share of a lane's table emptied into the core
    /// under pressure: given back to the budget once applied, never filled again.
    /// </summary>
    internal bool Alone => Slab < 0;

    /// <summary>
    /// The batches linked from this one, cut from no slab any more (<see cref="Uncut"/>), cut <paramref name="count"/> of them from
    /// <paramref name="slab"/>, at <paramref name="place"/> among its core's: the ones past them returned, unlinked from them.
    /// </summary>
    internal PartBatch? Cut(Block<ulong> slab, int place, int count, int words)
    {
        PartBatch last = this;
        for (int b = 0; b < count; b++)
        {
            last = b == 0 ? this : last.Next!;
            last.Words = slab;
            last.Start = b * words;
            last.Slab = place;
            last.Count = 0;
        }

        PartBatch? rest = last.Next;
        last.Next = null;
        return rest;
    }

    /// <summary>The batches linked from this one, whose slab is let go, nothing of it kept with them, linked before <paramref name="rest"/>: this one.</summary>
    internal PartBatch Uncut(PartBatch? rest)
    {
        PartBatch batch = this;
        while (true)
        {
            batch.Words = default;
            if (batch.Next is not { } next)
            {
                batch.Next = rest;
                return this;
            }

            batch = next;
        }
    }

    /// <summary>
    /// <paramref name="count"/> batches, linked by <see cref="Next"/>, over <paramref name="slab"/>, at <paramref name="place"/>
    /// among its core's, from its start, <paramref name="words"/> words and <paramref name="capacity"/> entries each: those
    /// the process kept first, then new ones.
    /// </summary>
    internal static PartBatch Linked(Block<ulong> slab, int place, int count, int words, int capacity)
    {
        PartBatch? kept;
        lock (s_keeping.Gate)
        {
            s_keeping.Took();
            kept = s_kept;
            PartBatch? last = null;
            int taken = 0;
            for (PartBatch? batch = kept; batch is not null && taken < count; batch = batch.Next)
            {
                last = batch;
                taken++;
            }

            s_kept = last?.Next;
            s_keptCount -= taken;
            if (last is not null)
            {
                last.Next = null;
            }
        }

        PartBatch? next = null;
        for (int b = count - 1; b >= 0; b--)
        {
            PartBatch batch;
            if (kept is not null)
            {
                batch = kept;
                kept = kept.Next;
                batch.Words = slab;
                batch.Start = b * words;
                batch.Capacity = capacity;
                batch.Count = 0;
            }
            else
            {
                batch = new PartBatch(slab, b * words, capacity);
            }

            batch.Slab = place;
            batch.Next = next;
            next = batch;
        }

        return next!;
    }

    /// <summary>A batch of <paramref name="entries"/> entries in an array of its own, <paramref name="words"/>: one the process kept, or a new one.</summary>
    internal static PartBatch Own(Block<ulong> words, int entries) => Linked(words, place: -1, 1, 0, entries);

    /// <summary>
    /// The <paramref name="count"/> batches linked from <paramref name="made"/> through <see cref="MadeNext"/>, which a
    /// query is done with, kept for the next queries as far as the process keeps them, nothing of their slabs kept with them.
    /// </summary>
    internal static void Keep(PartBatch? made, int count)
    {
        PartBatch? first = null;
        PartBatch? last = null;
        for (PartBatch? batch = made; batch is not null;)
        {
            PartBatch? before = batch.MadeNext;
            batch.MadeNext = null;
            batch.Words = default;
            batch.Count = 0;
            batch.Next = first;
            first = batch;
            last ??= batch;
            batch = before;
        }

        if (first is null)
        {
            return;
        }

        lock (s_keeping.Gate)
        {
            if (s_keptCount + count > MostKept)
            {
                return;
            }

            last!.Next = s_kept;
            s_kept = first;
            s_keptCount += count;
        }
    }
}

/// <summary>
/// A part's groups whose hashes share the bits of its places in the part's directory, or, in a core that
/// pages its key, the values of the part's pages: their keys and their records, final.
/// </summary>
internal sealed class SubTable(GroupKeys keys, AggregateSlot[] slots, GroupRecords? records, int depth)
{
    internal GroupKeys Keys { get; } = keys;

    internal AggregateSlot[] Slots { get; } = slots;

    /// <summary>The bits of the hash past the part's its groups share; <see cref="GroupCore.MostDepth"/> for a paged part's, which never splits.</summary>
    internal int Depth { get; } = depth;

    /// <summary>Those bits, its places in the part's directory the run they begin: 0 for a sub-table of no bits.</summary>
    internal int Prefix { get; init; }

    internal long Footprint => Keys.Footprint + AggregateSlot.FootprintOf(Slots);

    /// <summary>
    /// A paged part's values no entry met, dropped, keys and states, before anything reads its groups:
    /// the part delivered, read as one, or written to the scratch. Its keys number values as they come
    /// from then on.
    /// </summary>
    internal void DropUnmet()
    {
        Block<int> met = Keys.Met(out int count);
        if (met.IsDefault)
        {
            return;
        }

        ReadOnlySpan<int> kept = met.AsSpan(0, count);
        Keys.Keep(kept);
        records?.Keep(kept);
        foreach (AggregateSlot slot in Slots)
        {
            slot.Keep(kept);
        }

        Blocks.Return(met);
    }

    /// <summary>Makes room for <paramref name="groups"/> groups at once: keys and records.</summary>
    internal void Reserve(int groups)
    {
        Keys.Reserve(groups);
        records?.Reserve(groups);
    }

    /// <summary>Gives the sub-table's arrays back to the core's account: it split, and its halves hold its groups.</summary>
    internal void Release()
    {
        Keys.Release();
        records?.Release();
    }

    /// <summary>
    /// The groups from <paramref name="from"/> on copied into entries of <paramref name="shape"/>, as many as
    /// <paramref name="entries"/> holds: a paged part's values no entry met dropped first, which no run holds.
    /// </summary>
    /// <returns>The group to copy next.</returns>
    internal int CopyEntries(EntryShape shape, int from, Span<ulong> entries, out int written)
    {
        DropUnmet();
        return Keys.CopyEntries(records is null ? default : records.Made, shape, from, entries, out written);
    }
}

/// <summary>A part's groups written to the query's scratch as it was spilled: their entries, one after the other, from <paramref name="Offset"/>.</summary>
/// <param name="Offset">Where its entries start in the scratch.</param>
/// <param name="Entries">Its entries.</param>
/// <param name="Emitted">
/// Whether its keys were told to the core's emitter as their groups were made: the part's
/// sub-tables, evicted; not its pending entries, written as they came.
/// </param>
internal readonly record struct PartRun(long Offset, long Entries, bool Emitted = false);

/// <summary>
/// What hears of the groups a core makes as it makes them: the reader of a
/// <c>Distinct</c>, each value delivered once it enters its part's set, once, as the rows come.
/// </summary>
internal abstract class CoreEmitter
{
    /// <summary>
    /// The groups [<paramref name="from"/>, <paramref name="to"/>) of <paramref name="keys"/>, a sub-table's,
    /// new to it, copied out for <paramref name="applier"/>'s next flush; told under the part's lock.
    /// </summary>
    internal abstract void Emit(CoreApplier applier, GroupKeys keys, int from, int to);

    /// <summary>What <paramref name="applier"/> copied out since its last flush, handed on.</summary>
    internal abstract void Flush(CoreApplier applier);

    /// <summary>The groups [<paramref name="from"/>, <paramref name="to"/>) of <paramref name="keys"/> copied out and handed on at once: the null group, which no batch carries.</summary>
    internal abstract void EmitAlone(GroupKeys keys, int from, int to);

    /// <summary>
    /// Whether the values handed on and not yet read pass what they may hold. A flush never waits, since it runs under a
    /// part's lock: an applier past the bound awaits <see cref="RoomAsync"/> at its next point free of locks, a lane before
    /// its next batch and a worker before its next part.
    /// </summary>
    internal virtual bool Overflowing => false;

    /// <summary>Completes once the reader has read enough of the values handed on for more to come, holding no thread meanwhile.</summary>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled while it waited.</exception>
    internal virtual ValueTask RoomAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

    /// <summary>What the pass that waits on its reader holds its values under; null before it waited.</summary>
    internal QueryMemory? Pass
    {
        get => Volatile.Read(ref _pass);
        private set => Volatile.Write(ref _pass, value);
    }

    private QueryMemory? _pass;

    /// <summary>
    /// <see cref="RoomAsync"/>, the query of <paramref name="memory"/> waiting on its reader meanwhile: no work of it goes on
    /// that another question's memory could come from.
    /// </summary>
    internal async ValueTask ReaderAsync(QueryMemory? memory, CancellationToken cancellationToken)
    {
        Pass = memory;
        using QueryMemory.Doing waiting = memory?.Outside() ?? default;
        await RoomAsync(cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// One of the parts of the key space: the lock a lane applies it under, the
/// stack of batches the lanes deposited, the count of their entries, and the directory of its
/// sub-tables, indexed by the bits of the hash past the part's. The lanes write the stack's head and the
/// count, each on a line of 128 bytes of its own; the holder alone writes the rest.
/// </summary>
internal sealed class CorePart
{
    internal readonly Lock Gate = new Lock();

    internal HeadLine Head;

    internal CountLine Pending;

    /// <summary>The sub-tables, each once.</summary>
    internal readonly List<SubTable> Tables = [];

    /// <summary>
    /// The sub-table of each value of the bits the directory takes, an index into <see cref="Tables"/>: as many places as
    /// <see cref="Depth"/> gives, in a block of the pool the part keeps as its bytes alone, one field on each of a core's
    /// parts; empty once the part is let go.
    /// </summary>
    internal Block<int> Directory => Block<int>.Over(_directory, 1 << Depth);

    private byte[]? _directory = Blocks.RentCleared<int>(1).Bytes;

    /// <summary>The bits of the hash past the part's the directory takes.</summary>
    internal int Depth;

    /// <summary>The bits of the hash past the part's that the groups brought back share, a share of the part's at a time; 0 for the whole part.</summary>
    internal int Shared { get; private set; }

    /// <summary>Those bits.</summary>
    internal int Prefix { get; private set; }

    /// <summary>The hashes of the part to bring back next, a share of it brought back; null before.</summary>
    internal HashSpan? Next;

    /// <summary>The groups of the sub-tables, as the last application left them.</summary>
    internal int Groups;

    /// <summary>The part's place among the core's, which its pages' hashes name in a paged core.</summary>
    internal int Index { get; init; }

    /// <summary>
    /// The part's groups written to the scratch, one run each time it was spilled; null for a
    /// part never spilled. Written by the eviction alone, which one task runs at a time.
    /// </summary>
    internal List<PartRun>? Runs;

    /// <summary>
    /// Whether the groups the part makes are told to the core's emitter no longer: once evicted, a key new to its sub-tables may be one it wrote to the scratch, and
    /// waits for the end, where the runs it wrote come back first.
    /// </summary>
    internal bool Silent;

    /// <summary>
    /// Doubles the directory: one more bit of the hash, each sub-table at both places its old one gave;
    /// the directories from the pool, which the next part's take again.
    /// </summary>
    internal void Grow()
    {
        Block<int> directory = Directory;
        Block<int> grown = Blocks.Rent<int>(directory.Length * 2);
        for (int j = 0; j < grown.Length; j++)
        {
            grown[j] = directory[j >> 1];
        }

        Blocks.Return(directory);
        _directory = grown.Bytes;
        Depth++;
    }

    /// <summary>The part's directory back to one place, its first sub-table's, the one it held given back to the pool.</summary>
    internal void Restart()
    {
        if (Depth > 0 || _directory is null)
        {
            // Emptied before the rent, which may fail: the owner would give back a second time bytes the pool lends again.
            Blocks.ReturnBytes(_directory);
            _directory = null;
            _directory = Blocks.Rent<int>(1).Bytes;
        }

        Depth = 0;
        Directory[0] = 0;
        Shared = 0;
        Prefix = 0;
    }

    /// <summary>The part, empty, takes the groups alone whose hash has <paramref name="prefix"/> in its <paramref name="shared"/> bits past the part's: every place of its directory is its first sub-table's.</summary>
    internal void Share(int shared, int prefix)
    {
        Restart();
        while (Depth < shared)
        {
            Grow();
        }

        Shared = shared;
        Prefix = prefix;
    }

    /// <summary>The part's directory given back to the pool, the part read and its sub-tables let go.</summary>
    internal void LetDirectoryGo()
    {
        Blocks.ReturnBytes(_directory);
        _directory = null;
        Depth = 0;
    }
}

/// <summary>
/// The core a query turns to under pressure: made
/// by the first lane whose table its budget cannot let grow, never before, so that a query its budget
/// holds allocates nothing for it; null for a query the core cannot hold.
/// </summary>
/// <remarks>
/// Memory comes back only as lanes give back their tables, one at a time: a lane waits for its turn
/// without folding a row, and a lane whose rows the core cannot take yet waits for the next table given
/// back. Both wait on tasks, never on a thread.
/// </remarks>
internal sealed class CorePressure(Func<bool, GroupCore?> make, int lanes)
{
    private readonly Lock _gate = new Lock();
    private GroupCore? _core;
    private bool _made;
    private bool _turned;

    // Whether the first lane turned on what its rows showed rather than on its budget: the core is
    // then the one a query takes for its speed, not the lean one that holds memory down, unless the
    // budget does not hold the first. And what they showed.
    private bool _outgrown;
    private CoreReason _reason = CoreReason.Pressure;

    // The rows the lane whose rows turned the query had folded into its own table then; -1 before.
    private long _outgrownAfter = -1;

    /// <summary>
    /// A lane turns because its rows showed a key the lanes' tables cannot hold well, <paramref name="reason"/>,
    /// <paramref name="rows"/> of them folded: the core, if not made yet, is made for speed rather than
    /// lean, where the budget holds it (<see cref="GroupCore.Fits"/>), and every lane turns. The first lane's judgment turns them all, not most lanes': measured at
    /// fourteen lanes, a key of 10⁷ values on its first quarter of rows and 10³ on the rest
    /// was ×0.67 on the core, which a majority of lanes that met the 10³ values kept from it.
    /// </summary>
    internal void Outgrew(CoreReason reason, long rows)
    {
        lock (_gate)
        {
            if (!_outgrown)
            {
                _reason = reason;
                _outgrownAfter = rows;
                Volatile.Write(ref _outgrown, true);
            }
        }
    }

    /// <summary>Whether a lane turned on what its rows showed: every lane then turns, whatever its table holds.</summary>
    internal bool Outgrown => Volatile.Read(ref _outgrown);

    // The turn, made with the core: a query its budget holds allocates neither.
    private SemaphoreSlim? _turn;

    // The lanes that still run with a table they may give back, and the lanes' tables not given back
    // yet; what completes when either count falls, made when a lane waits for it.
    private int _running = lanes;
    private int _holding = lanes;
    private TaskCompletionSource? _room;

    /// <summary>The core, made at the first call; null when it cannot hold the query's groups. Past it, a read, no lock.</summary>
    internal GroupCore? Core
    {
        get
        {
            if (Volatile.Read(ref _made))
            {
                return _core;
            }

            lock (_gate)
            {
                if (!_made)
                {
                    _core = make(!Volatile.Read(ref _outgrown));
                    if (_core is not null)
                    {
                        _core.Pressure = this;
                        _core.Reason = _reason;
                        if (_outgrownAfter >= 0)
                        {
                            _core.TurnedAfter(_outgrownAfter);
                        }

                        _turn = new SemaphoreSlim(1, 1);
                    }

                    Volatile.Write(ref _turned, _core is not null);
                    Volatile.Write(ref _made, true);
                }

                return _core;
            }
        }
    }

    /// <summary>
    /// Whether a lane turned to the core: the others turn at their next batch, rather than each when its
    /// own table can no longer grow, which would turn them all at once, each emptying its table while
    /// the budget is full. A read, no lock.
    /// </summary>
    internal bool Turned => Volatile.Read(ref _turned);

    /// <summary>
    /// Whether a lane still holds a table it gives back during the pass or at its end: until none does,
    /// a part's stack whose groups the budget cannot take waits for it.
    /// </summary>
    internal bool Holding => Volatile.Read(ref _holding) > 0;

    /// <summary>
    /// Whether memory is still to come back: a lane's table, or the batches of their own a table emptied
    /// into, which come back as their parts apply them. Meanwhile the core's account takes past the budget
    /// what a stack asks more.
    /// </summary>
    internal bool Owed => Holding || (_core is { } core && core.AloneBytes > 0);

    /// <summary>The lanes that still run with a table they may give back.</summary>
    internal int Running => Volatile.Read(ref _running);

    /// <summary>The query's lanes, whose tables the lanes that run out of rows give back during the pass.</summary>
    internal AggregationPartition[] Lanes { get; set; } = [];

    /// <summary>
    /// The lane's turn, a lane at a time: the memory a table takes to empty into the core given back with
    /// the table before the next one empties. Awaited, not blocked on.
    /// </summary>
    internal Task EnterAsync(CancellationToken cancellationToken) => _turn!.WaitAsync(cancellationToken);

    /// <summary>The end of a lane's turn: the next may turn.</summary>
    internal void Exit() => _turn!.Release();

    /// <summary>A partition of the query's no lane reads for, not yet at least: it holds no table to give back, and none waits for it.</summary>
    internal void Without()
    {
        Interlocked.Decrement(ref _running);
        Interlocked.Decrement(ref _holding);
    }

    /// <summary>A lane reads for a partition counted out (<see cref="Without"/>).</summary>
    internal void With()
    {
        Interlocked.Increment(ref _holding);
        Interlocked.Increment(ref _running);
    }

    /// <summary>
    /// A lane runs no more with a table it may give back: it gave back its own, holds too little to turn,
    /// or ran out of rows. The lanes waiting for room stop waiting for it.
    /// </summary>
    /// <returns>The lanes left that run with one.</returns>
    internal int Leave()
    {
        int left = Interlocked.Decrement(ref _running);
        Signal();
        return left;
    }

    /// <summary>A lane's table given back: emptied into the core, merged into another, or too small to count.</summary>
    internal void GaveBack()
    {
        Interlocked.Decrement(ref _holding);
        Signal();
    }

    /// <summary>The pass's end gave every table back: the core's stacks apply under the budget alone, and fail past it.</summary>
    internal void Settle()
    {
        Volatile.Write(ref _holding, 0);
        Volatile.Write(ref _running, 0);
        Signal();
    }

    /// <summary>
    /// Completes once a lane leaves the count of those that may give back a table during the pass; at
    /// once when none is left in it.
    /// </summary>
    internal Task RoomAsync(CancellationToken cancellationToken)
    {
        TaskCompletionSource? room = Volatile.Read(ref _room);
        if (room is null)
        {
            TaskCompletionSource fresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            room = Interlocked.CompareExchange(ref _room, fresh, null) ?? fresh;
        }

        // The count read after the task: a lane that leaves past this read completes it.
        return Volatile.Read(ref _running) > 0 ? room.Task.WaitAsync(cancellationToken) : Task.CompletedTask;
    }

    private void Signal() => Interlocked.Exchange(ref _room, null)?.TrySetResult();

    /// <summary>The core a lane made, or null when none needed it.</summary>
    internal GroupCore? Made
    {
        get
        {
            lock (_gate)
            {
                return _core;
            }
        }
    }
}

/// <summary>The head of a part's stack, alone on its line.</summary>
[StructLayout(LayoutKind.Explicit, Size = 128)]
internal struct HeadLine
{
    [FieldOffset(0)]
    internal PartBatch? Value;
}

/// <summary>
/// A part's count of pending entries, alone on its line. An int: a stack is applied by a count of one, and in a 32-bit process
/// a long is read by a locked instruction, which holds every core's bus when it straddles two lines of the cache, as an
/// object's may there. An Intel server took a question that spills eighty times longer than an AMD one.
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = 128)]
internal struct CountLine
{
    [FieldOffset(0)]
    internal int Value;
}

/// <summary>
/// A lane's side of the core: its open batch of each part, the batches it
/// fills again, and what it applies a part's stack with when it takes one.
/// </summary>
internal sealed class LaneCore
{
    /// <summary>The rows a lane bypasses its cache for before it measures it again, in capacities: keys that change as the rows go find it useful again.</summary>
    private const int BypassedCaches = 32;

    /// <summary>The entries a lane deposits before it adds them to the query's count of pending ones.</summary>
    private const int PendingReport = 16 * 1024;

    private readonly GroupCore _core;
    private readonly PartBatch?[] _open = new PartBatch?[GroupCore.PartCount];
    private readonly int _entryWords;
    private CoreApplier? _applier;

    // The batches the lane fills next, linked, and their count; the entries it deposited since it last
    // added them to the query's count.
    private PartBatch? _free;
    private int _freeCount;
    private int _deposited;

    // The cache's hit rate over the core's BypassPeriod capacities of rows, judged once it has filled: the rows
    // it folded and the groups they added; the rows left to bypass it for.
    private bool _filled;
    private long _measured;
    private long _added;
    private long _bypassing;

    internal LaneCore(GroupCore core)
    {
        _core = core;
        Shape = core.Shape;
        _entryWords = Shape.Words;
        _pageLeast = core.PageLeast;
        _pageBits = core.Paged ? GroupCore.PageBits : -1;
    }

    // The core's pages, when it pages its key: the least value of the span and the bits of a page; -1
    // bits for a core of hashes.
    private readonly long _pageLeast;
    private readonly int _pageBits;

    /// <summary>The core the lane's side belongs to.</summary>
    internal GroupCore Core => _core;

    /// <summary>
    /// The part an entry of <paramref name="key"/> goes to: the top bits of the key's hash under
    /// <see cref="MergeHash.Seed"/>, or in a core that pages its key, of its page's.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int PartOf<TKey>(TKey key)
        where TKey : unmanaged =>
        _pageBits < 0
            ? (int)(EntryKeys.Hash(key, MergeHash.Seed) >> GroupCore.PartShift)
            : GroupCore.PageHome((EntryKeys.Integer(key) - _pageLeast) >> _pageBits);

    internal EntryShape Shape { get; }

    /// <summary>
    /// Whether the lane is turning to the core, its own table emptying into its batches:
    /// its deposits burst nothing until its table is given back.
    /// </summary>
    internal bool Turning { get; set; }

    /// <summary>
    /// Whether the lane turned to the core under pressure: its slabs come past the
    /// query's budget when they must, as its cache, bounded by α times the groups pending; the
    /// sub-tables, which hold the groups themselves, are what its budget refuses.
    /// </summary>
    internal bool Pressed { get; set; }

    /// <summary>The lane's own piece of the pass, whose memory held ahead its batches draw on first; null outside a pass.</summary>
    internal MemoryStep? Step { get; set; }

    /// <summary>The bytes of batches a cache of <paramref name="groups"/> groups may take at most as it is copied into them.</summary>
    internal long FlushBytes(long groups) => _core.SlabBytes(groups, _freeCount);

    /// <summary>Takes for the lane, of the batches any lane may fill, those a cache of <paramref name="groups"/> groups may take: it asks for no new ones instead (<see cref="FlushBytes"/>).</summary>
    internal void Stock(long groups)
    {
        long lacks = _core.BatchesFor(groups) - _freeCount;
        if (lacks > 0 && _core.TakeShared(out int count, (int)lacks) is { } first)
        {
            Append(first, count);
        }
    }

    private void Append(PartBatch first, int count)
    {
        PartBatch last = first;
        while (last.Next is { } next)
        {
            last = next;
        }

        last.Next = _free;
        _free = first;
        _freeCount += count;
    }

    /// <summary>Whether the lane holds batches, to fill or being filled, which it can give back (<see cref="GiveBatches"/>).</summary>
    internal bool HoldsBatches => _free is not null || Array.Exists(_open, open => open is not null);

    /// <summary>The lane's batches given back between two of the pass's batches: those being filled deposited, for a spill to write, the others for any lane.</summary>
    internal void GiveBatches()
    {
        for (int p = 0; p < _open.Length; p++)
        {
            if (_open[p] is not { } batch)
            {
                continue;
            }

            _open[p] = null;
            if (batch.Count > 0)
            {
                _core.Deposit(p, batch, lane: null);
            }
            else
            {
                batch.Next = _free;
                _free = batch;
                _freeCount++;
            }
        }

        if (_free is { } first)
        {
            PartBatch last = first;
            while (last.Next is { } next)
            {
                last = next;
            }

            _core.GiveShared(first, last, _freeCount);
            _free = null;
            _freeCount = 0;
        }
    }

    /// <summary>Whether a stack the lane would have applied waits for room: the lane waits for the next table given back before its next batch.</summary>
    internal bool Starved { get; set; }

    /// <summary>What the lane applies a part's stack with: made at its first burst.</summary>
    internal CoreApplier Applier => _applier ??= new CoreApplier(_core, this);

    /// <summary>The lane's applier and the partition it bypassed its cache with given back, the lane's partition let go.</summary>
    internal void Release()
    {
        _applier?.Release();
        _applier = null;
        Rows?.Release();
    }

    /// <summary>The partition the lane folds its rows into while it bypasses its cache, a group a row; null before it does.</summary>
    internal AggregationPartition? Rows { get; private set; }

    /// <summary>
    /// Before a batch: whether the lane bypasses its cache for it, the batch then folded a group a row
    /// and copied into the open batches at once, a flush with no probe.
    /// </summary>
    internal bool Bypasses(RecordBatch batch)
    {
        if (_bypassing <= 0)
        {
            return false;
        }

        _bypassing -= batch.SelectedRows;
        _core.Bypassed(batch.SelectedRows);
        AggregationPartition rows = Rows ??= _core.RowPartition();
        rows.Process(batch);
        Flush(rows);
        return true;
    }

    /// <summary>
    /// After the cache folded a batch of <paramref name="rows"/> rows, from <paramref name="before"/>
    /// groups: the cache copied into the open batches and cleared once it holds two thirds of its
    /// capacity; once it has, its hit rate measured, and the cache bypassed for a while below ε.
    /// </summary>
    internal void Fold(AggregationPartition cache, int rows, int before)
    {
        GroupKeys keys = cache.Keys!;
        _measured += rows;
        _added += keys.Count - before;
        if (keys.Count >= _core.FlushAt)
        {
            Flush(cache);
            _filled = true;
        }

        // Only a cache that has filled is judged: under its capacity, every key stays in it.
        if (_filled && _measured >= (long)_core.BypassPeriod * _core.Capacity)
        {
            if (_added > (1 - _core.Bypass) * _measured)
            {
                _bypassing = (long)BypassedCaches * _core.Capacity;
            }

            _measured = 0;
            _added = 0;
        }
    }

    /// <summary>At the end of the pass: the cache and every open batch deposited, for the end to apply.</summary>
    internal void Close(AggregationPartition cache)
    {
        GroupKeys keys = cache.Keys!;
        if (keys.Count > (keys.NullNumber >= 0 ? 1 : 0))
        {
            Flush(cache);
        }

        for (int p = 0; p < _open.Length; p++)
        {
            if (_open[p] is { Count: > 0 } batch)
            {
                _core.Deposit(p, batch, lane: null);
            }

            _open[p] = null;
        }

        _core.Pend(_deposited);
        _deposited = 0;
        _free = null;
        _freeCount = 0;
    }

    /// <summary>Counts entries the lane deposited, added to the query's count of pending ones a few batches at a time.</summary>
    internal void Deposited(int entries)
    {
        _deposited += entries;
        if (_deposited >= PendingReport)
        {
            _core.Pend(_deposited);
            _deposited = 0;
        }
    }

    /// <summary>
    /// Takes back the <paramref name="count"/> batches of a stack the lane applied, <paramref name="first"/>
    /// to <paramref name="last"/> linked; past two slabs' worth, they go to any lane instead.
    /// </summary>
    internal void Free(PartBatch first, PartBatch last, int count)
    {
        if (_freeCount + count > 2 * GroupCore.SlabBatches)
        {
            _core.GiveShared(first, last, count);
            return;
        }

        last.Next = _free;
        _free = first;
        _freeCount += count;
    }

    /// <summary>A batch to fill: the lane's own, those other lanes gave back, or a new slab's.</summary>
    private PartBatch Take()
    {
        PartBatch? batch = _free;
        if (batch is null)
        {
            batch = _core.TakeShared(out _freeCount) ?? _core.NewSlab(this);
            if (_freeCount == 0)
            {
                _freeCount = GroupCore.SlabBatches;
            }
        }

        _free = batch.Next;
        _freeCount--;
        batch.Next = null;
        batch.Count = 0;
        return batch;
    }

    /// <summary>
    /// A lane's own table emptied into the core, its null group aside, which it keeps alone: the lane
    /// turning to the core when its budget cannot let the table grow. Its groups counted
    /// by part first, each part's share goes into a batch of its own, exactly its size, deposited whole:
    /// given back as its part applies it, where batches the lanes fill again would stay held to the end.
    /// A table no larger than a cache, or than a sample of a lane's first rows, goes into the lane's open
    /// batches, as its cache's flushes do: the table of a lane that turned on its first rows, judged on
    /// a sample, made a batch of its own on every part, an array of its length that no other batch
    /// takes again, 3 600 of them a query at fourteen lanes.
    /// </summary>
    internal void Empty(AggregationPartition table)
    {
        if (table.Keys!.Count <= Math.Max(_core.Capacity, AggregationPartition.SampledRows))
        {
            Flush(table);
            return;
        }

        Span<int> counts = stackalloc int[GroupCore.PartCount];
        counts.Clear();
        table.Keys!.CountParts(counts, this);
        for (int p = 0; p < counts.Length; p++)
        {
            if (counts[p] > 0)
            {
                if (_open[p] is { Count: > 0 } open)
                {
                    _core.Deposit(p, open, this);
                }

                _open[p] = _core.NewAlone(counts[p], this);
            }
        }

        Flush(table);
        for (int p = 0; p < counts.Length; p++)
        {
            if (_open[p] is { Alone: true } alone)
            {
                _open[p] = null;
                _core.Deposit(p, alone, this);
            }
        }
    }

    /// <summary>The cache's groups copied into the open batches, its null group aside, which it keeps alone.</summary>
    private void Flush(AggregationPartition cache)
    {
        _core.Engage();
        GroupKeys keys = cache.Keys!;
        int nullGroup = keys.NullNumber;
        _core.Flushed(keys.Count - (nullGroup >= 0 ? 1 : 0));
        keys.Scatter(cache.Records is { } records ? records.Made : default, this);
        if (nullGroup >= 0)
        {
            cache.Keep([nullGroup]);
        }
        else
        {
            cache.Keep([]);
        }
    }

    /// <summary>The first word of a new entry in the open batch of part <paramref name="part"/>, the full one deposited first.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ref ulong Entry(int part)
    {
        PartBatch? batch = _open[part];
        if (batch is null || batch.Count == batch.Capacity)
        {
            batch = Turn(part);
        }

        return ref batch.Words[batch.Start + (batch.Count++ * _entryWords)];
    }

    /// <summary>Deposits the part's full batch, if any, and opens another.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private PartBatch Turn(int part)
    {
        if (_open[part] is { } full)
        {
            _open[part] = null;
            _core.Deposit(part, full, this);
        }

        PartBatch fresh = Take();
        _open[part] = fresh;
        return fresh;
    }
}

/// <summary>
/// What applies a part's batches: a lane's, for its bursts, or a worker's at
/// the end. Its slots read a batch's entries as records, at the entry's stride; its scratch cuts the
/// entries by sub-table.
/// </summary>
internal sealed class CoreApplier
{
    private readonly GroupCore _core;
    private readonly LaneCore? _lane;
    private readonly AggregateSlot[] _entries;
    private readonly GroupRecords? _view;
    private readonly int _keyBytes;
    private PartBatch[] _taken = [];
    private ScratchBlock<int> _map;
    private ScratchBlock<ulong> _keys;
    private ScratchBlock<int> _tableOf;
    private ScratchBlock<int> _starts;
    private ScratchBlock<int> _next;
    private ScratchBlock<int> _entryAt;
    private ScratchBlock<int> _batchAt;

    /// <summary>
    /// The numbers 0, 1, 2 and on past those every thread shares (<see cref="Numbers"/>), for a batch of more entries: a
    /// part's share of a lane's table emptied under pressure. A table shared by every applier grew to the largest batch
    /// a process met and stayed for its life.
    /// </summary>
    private int[]? _numbers;

    private ScratchBlock<byte> _bits;
    private ScratchBlock<int> _clear;
    private ScratchBlock<int> _set;
    private ScratchBlock<int> _setEntries;
    private ScratchBlock<int> _setBatches;

    // Whether the part applied tells its new groups to the core's emitter.
    private bool _emitting;

    /// <summary>What the core's emitter keeps of this applier between two flushes: the batch of values it copies them into.</summary>
    internal object? Emission { get; set; }

    internal CoreApplier(GroupCore core, LaneCore? lane)
    {
        _core = core;
        _lane = lane;
        _keyBytes = core.Kind.EntryBytes;
        _entries = AggregationPartition.NewSlots(core.Plan, core.Settled, core.Source, out GroupRecords? records);
        if (records is not null)
        {
            RecordLayout widened = records.Layout.Widened(core.Shape.Words);
            _view = new GroupRecords(widened);
            for (int s = 0; s < _entries.Length; s++)
            {
                if (widened.Offsets[s] >= 0)
                {
                    _entries[s].Bind(_view, widened.Offsets[s]);
                }
            }
        }
    }

    /// <summary>The applier's scratch back to the pool, its worker or its lane done with it: the next query's appliers grow into it.</summary>
    internal void Release()
    {
        _taken = [];
        _numbers = null;
        Scratch.Return(ref _map);
        Scratch.Return(ref _keys);
        Scratch.Return(ref _tableOf);
        Scratch.Return(ref _starts);
        Scratch.Return(ref _next);
        Scratch.Return(ref _entryAt);
        Scratch.Return(ref _batchAt);
        Scratch.Return(ref _bits);
        Scratch.Return(ref _clear);
        Scratch.Return(ref _set);
        Scratch.Return(ref _setEntries);
        Scratch.Return(ref _setBatches);
    }

    /// <summary>
    /// Applies a stack of batches to the part: every entry's key found or added in its sub-table, its
    /// record merged into its group's, a sub-table at a time; then the sub-tables past their bound
    /// split. The batches go back to the lane, to fill again.
    /// </summary>
    /// <returns>The entries applied.</returns>
    internal int Apply(CorePart part, PartBatch? stack, bool burst)
    {
        int count = 0;
        int entries = 0;
        for (PartBatch? batch = stack; batch is not null; batch = batch.Next)
        {
            if (count == _taken.Length)
            {
                // The applier's own, which holds references no block can.
                PartBatch[] grown = new PartBatch[Math.Max(16, count * 2)];
                _taken.AsSpan(0, count).CopyTo(grown);
                _taken = grown;
            }

            _taken[count++] = batch;
            entries += batch.Count;
        }

        if (entries > 0)
        {
            // A part's first sub-table made at once for the groups its first entries may hold: it
            // would otherwise double some ten times, rehashing, through its first bursts. A paged part's
            // is its pages, whole.
            if (part.Tables.Count == 0)
            {
                part.Tables.Add(_core.FirstTable(part, entries));
            }

            // A split appends its upper half: the sub-tables cut here are the first ones. Only the end
            // splits ahead: early in the pass nearly every entry makes a group, which no later burst
            // follows, and the parts would split for groups that never come.
            int before = part.Groups;
            if (!burst)
            {
                _core.Presplit(part, entries, this);
            }

            int tables = Cut(part, count, entries);
            _emitting = _core.Emitter is not null && !part.Silent;
            for (int t = 0; t < tables; t++)
            {
                if (_starts[t] < _starts[t + 1])
                {
                    Share(part, t, _starts[t], _starts[t + 1], burst);
                }
            }

            if (_emitting)
            {
                _core.Emitter!.Flush(this);
            }

            // A page counts the values its entries met, not those it numbers ahead of them.
            int groups = 0;
            foreach (SubTable table in part.Tables)
            {
                groups += table.Keys.MetGroups;
            }

            Volatile.Write(ref part.Groups, groups);
            _core.Pend(-entries);
            _core.Applied(entries, groups - before);
        }

        // The batches applied, linked again as the stack held them, for the lane to fill again; at the
        // end, nobody fills them. Those a lane's emptied table came in go back to the budget.
        int kept = 0;
        for (int i = 0; i < count; i++)
        {
            PartBatch batch = _taken[i];
            if (batch.Alone)
            {
                _core.Drop(batch);
                continue;
            }

            if (kept > 0)
            {
                _taken[kept - 1].Next = batch;
            }

            _taken[kept++] = batch;
        }

        if (kept > 0)
        {
            _lane?.Free(_taken[0], _taken[kept - 1], kept);
        }

        Array.Clear(_taken, 0, count);
        return entries;
    }

    /// <summary>
    /// Each entry's place among its sub-table's, by a count of each one's, the batches in their order:
    /// the batch and the entry at each place, from each sub-table's start. A part of one sub-table takes
    /// its entries as they come.
    /// </summary>
    /// <returns>The part's sub-tables.</returns>
    private int Cut(CorePart part, int count, int entries)
    {
        Scratch.Grow(ref _entryAt, entries);
        Scratch.Grow(ref _batchAt, entries);
        int tables = part.Tables.Count;
        Scratch.Grow(ref _starts, tables + 1);
        Span<int> starts = _starts.AsSpan(0, tables + 1);
        starts.Clear();
        if (tables == 1)
        {
            // Each batch's entries in order: a copy of the first numbers and a fill, where a row at a time wrote both.
            int place = 0;
            for (int i = 0; i < count; i++)
            {
                int length = _taken[i].Count;
                Numbers.Upto(length, ref _numbers).CopyTo(_entryAt.AsSpan(place, length));
                _batchAt.AsSpan(place, length).Fill(i);
                place += length;
            }

            starts[1] = entries;
            return tables;
        }

        int shift = GroupCore.PartShift - part.Depth;
        int mask = (1 << part.Depth) - 1;
        Block<int> directory = part.Directory;
        Scratch.Grow(ref _tableOf, entries);
        int at = 0;
        for (int i = 0; i < count; i++)
        {
            PartBatch batch = _taken[i];
            Span<int> of = _tableOf.AsSpan(at, batch.Count);
            _core.Kind.TablesOf(batch, _core.Shape, shift, mask, of);
            for (int e = 0; e < of.Length; e++)
            {
                int table = directory[of[e]];
                of[e] = table;
                starts[table + 1]++;
            }

            at += batch.Count;
        }

        for (int t = 0; t < tables; t++)
        {
            starts[t + 1] += starts[t];
        }

        Scratch.Grow(ref _next, tables);
        Span<int> next = _next.AsSpan(0, tables);
        starts[..tables].CopyTo(next);
        at = 0;
        for (int i = 0; i < count; i++)
        {
            int length = _taken[i].Count;
            for (int e = 0; e < length; e++)
            {
                int place = next[_tableOf[at + e]]++;
                _entryAt[place] = e;
                _batchAt[place] = i;
            }

            at += length;
        }

        return tables;
    }

    /// <summary>
    /// The entries [<paramref name="start"/>, <paramref name="end"/>) of the cut into the sub-table at
    /// <paramref name="index"/>, a run of one batch at a time while the sub-table is in cache. Past its
    /// bound it splits at once, and the rest of its share goes to either half by the split's bit: no
    /// sub-table grows far past its bound, out of cache, to split again and again.
    /// </summary>
    private void Share(CorePart part, int index, int start, int end, bool burst)
    {
        SubTable table = part.Tables[index];
        if (burst && table.Keys.Count > 0)
        {
            _core.Reloaded(table.Footprint);
        }

        while (start < end)
        {
            int batch = _batchAt[start];
            int past = _batchAt.AsSpan(start + 1, end - start - 1).IndexOfAnyExcept(batch);
            int run = past < 0 ? end : start + 1 + past;

            Apply(table, _taken[batch], _entryAt.AsSpan(start, run - start));
            start = run;
            if (start < end && table.Keys.Count > _core.TableGroups && table.Depth < GroupCore.MostDepth)
            {
                int shift = GroupCore.PartShift - 1 - table.Depth;
                int upper = _core.Split(part, index, this);
                int middle = Partition(start, end, shift);
                Share(part, index, start, middle, burst: false);
                Share(part, upper, middle, end, burst: false);
                return;
            }
        }

        _core.SplitPast(part, index, this);
    }

    /// <summary>
    /// Moves the entries of [<paramref name="start"/>, <paramref name="end"/>) whose key's hash has bit
    /// <paramref name="shift"/> set past those where it is clear, each half in its order.
    /// </summary>
    /// <returns>Where the entries whose bit is set start.</returns>
    private int Partition(int start, int end, int shift)
    {
        Scratch.Grow(ref _setEntries, end - start);
        Scratch.Grow(ref _setBatches, end - start);
        GroupKeys kind = _core.Kind;
        EntryShape shape = _core.Shape;
        int clear = start;
        int set = 0;
        for (int i = start; i < end; i++)
        {
            int entry = _entryAt[i];
            int batch = _batchAt[i];
            if (((kind.HashAt(_taken[batch], shape, entry) >> shift) & 1) == 0)
            {
                _entryAt[clear] = entry;
                _batchAt[clear] = batch;
                clear++;
            }
            else
            {
                _setEntries[set] = entry;
                _setBatches[set] = batch;
                set++;
            }
        }

        _setEntries.AsSpan(0, set).CopyTo(_entryAt.AsSpan(clear));
        _setBatches.AsSpan(0, set).CopyTo(_batchAt.AsSpan(clear));
        return clear;
    }

    /// <summary>The entries of <paramref name="batch"/> whose keys are among those <paramref name="part"/> takes (<see cref="CorePart.Share"/>), side by side at its start: how many.</summary>
    internal int Keep(CorePart part, PartBatch batch)
    {
        Scratch.Grow(ref _tableOf, batch.Count);
        Span<int> bits = _tableOf.AsSpan(0, batch.Count);
        _core.Kind.TablesOf(batch, _core.Shape, GroupCore.PartShift - part.Shared, (1 << part.Shared) - 1, bits);
        int words = _core.Shape.Words;
        Span<ulong> entries = batch.Words.AsSpan(batch.Start, batch.Count * words);
        int kept = 0;
        for (int e = 0; e < bits.Length; e++)
        {
            if (bits[e] == part.Prefix)
            {
                if (kept < e)
                {
                    entries.Slice(e * words, words).CopyTo(entries[(kept * words)..]);
                }

                kept++;
            }
        }

        return kept;
    }

    /// <summary>The entries <paramref name="entries"/> of a batch into a sub-table: their keys found or added, their records merged.</summary>
    private void Apply(SubTable table, PartBatch batch, ReadOnlySpan<int> entries)
    {
        int before = table.Keys.Count;
        Span<int> map = Map(entries.Length);
        Scratch.Grow(ref _keys, GroupKeys.EntryScratch(entries.Length, _keyBytes));
        table.Keys.GroupsOf(batch, _core.Shape, entries, map, _keys);
        _view?.Over(batch.Words, batch.Start, batch.Count);
        _core.Merge(_entries, entries, table, map);

        // The keys new to the part's set, before a split moves them.
        if (_emitting && table.Keys.Count > before)
        {
            _core.Emitter!.Emit(this, table.Keys, before, table.Keys.Count);
        }
    }

    /// <summary>Room for <paramref name="length"/> groups, the applier's own.</summary>
    internal Span<int> Map(int length)
    {
        Scratch.Grow(ref _map, length);
        return _map.AsSpan(0, length);
    }

    /// <summary>A sub-table's groups by bit <paramref name="shift"/> of their keys' hashes: those where it is clear, and those where it is set.</summary>
    internal void Halves(GroupKeys keys, int shift, out ReadOnlySpan<int> clearGroups, out ReadOnlySpan<int> setGroups)
    {
        int count = keys.Count;
        Scratch.Grow(ref _bits, count);
        Scratch.Grow(ref _clear, count);
        Scratch.Grow(ref _set, count);
        Span<byte> bits = _bits.AsSpan(0, count);
        keys.Parts(MergeHash.Seed, shift, bits);
        int clear = 0;
        int set = 0;
        for (int g = 0; g < count; g++)
        {
            if ((bits[g] & 1) == 0)
            {
                _clear[clear++] = g;
            }
            else
            {
                _set[set++] = g;
            }
        }

        clearGroups = _clear.AsSpan(0, clear);
        setGroups = _set.AsSpan(0, set);
    }
}

/// <summary>What the keys of one fixed width do on entries: a fixed-width column's value, or the word of a tuple.</summary>
internal static class EntryKeys
{
    /// <summary>A key's hash under <paramref name="seed"/>: a mix of one word, or of two for a wider key.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong Hash<TKey>(TKey key, ulong seed)
        where TKey : unmanaged
    {
        (ulong low, ulong high) = KeyWords.Of(key);
        return Unsafe.SizeOf<TKey>() <= sizeof(ulong) ? MergeHash.Of(low, seed) : MergeHash.Of(low, high, seed);
    }

    /// <summary>
    /// Each key but group <paramref name="skip"/>'s into an entry of the lane's batch of its part: the
    /// group's record, <see cref="EntryShape.RecordWords"/> words of <paramref name="records"/>, then
    /// the key.
    /// </summary>
    internal static void Scatter<TKey>(ReadOnlySpan<TKey> keys, int skip, ReadOnlySpan<ulong> records, LaneCore lane)
        where TKey : unmanaged
    {
        EntryShape shape = lane.Shape;
        int stride = shape.RecordWords;
        nint keyOffset = shape.KeyOffset;
        if (records.Length < keys.Length * stride)
        {
            throw new InvalidOperationException("A cache's records are fewer than its groups.");
        }

        ref ulong first = ref MemoryMarshal.GetReference(records);
        if (shape.HashOffset >= 0)
        {
            // A wide key's words folded once: its part from them, and its hash in the sub-table, which the
            // core then reads where it folded the words again.
            nint hashOffset = shape.HashOffset;
            for (int g = 0; g < keys.Length; g++)
            {
                if (g == skip)
                {
                    continue;
                }

                TKey key = keys[g];
                (ulong low, ulong high) = KeyWords.Of(key);
                ref ulong entry = ref lane.Entry((int)(MergeHash.Of(low, high, MergeHash.Seed) >> GroupCore.PartShift));
                ref ulong record = ref Unsafe.Add(ref first, (nint)g * stride);
                for (int w = 0; w < stride; w++)
                {
                    Unsafe.Add(ref entry, w) = Unsafe.Add(ref record, w);
                }

                // The hash and the key last: they may lie in the record's padding.
                ref byte bytes = ref Unsafe.As<ulong, byte>(ref entry);
                Unsafe.WriteUnaligned(ref Unsafe.AddByteOffset(ref bytes, hashOffset), TableHash(low, high));
                Unsafe.WriteUnaligned(ref Unsafe.AddByteOffset(ref bytes, keyOffset), key);
            }

            return;
        }

        for (int g = 0; g < keys.Length; g++)
        {
            if (g == skip)
            {
                continue;
            }

            TKey key = keys[g];
            ref ulong entry = ref lane.Entry(lane.PartOf(key));
            ref ulong record = ref Unsafe.Add(ref first, (nint)g * stride);
            for (int w = 0; w < stride; w++)
            {
                Unsafe.Add(ref entry, w) = Unsafe.Add(ref record, w);
            }

            // The key last: it may lie in the record's padding.
            Unsafe.WriteUnaligned(ref Unsafe.AddByteOffset(ref Unsafe.As<ulong, byte>(ref entry), keyOffset), key);
        }
    }

    /// <summary>
    /// The groups from <paramref name="from"/> on, but group <paramref name="skip"/>, copied into entries
    /// of <paramref name="shape"/> one after the other, as many as <paramref name="entries"/> holds: a
    /// sub-table written to the scratch as a part is spilled.
    /// </summary>
    /// <returns>The group to copy next.</returns>
    internal static int Copy<TKey>(ReadOnlySpan<TKey> keys, int skip, ReadOnlySpan<ulong> records, EntryShape shape, int from, Span<ulong> entries, out int written)
        where TKey : unmanaged
    {
        int stride = shape.RecordWords;
        int words = shape.Words;
        nint keyOffset = shape.KeyOffset;
        int room = entries.Length / words;
        int g = from;
        int n = 0;
        for (; g < keys.Length && n < room; g++)
        {
            if (g == skip)
            {
                continue;
            }

            Span<ulong> entry = entries.Slice(n * words, words);
            entry.Clear();
            records.Slice(g * stride, stride).CopyTo(entry);

            // The hash and the key last: they may lie in the record's padding.
            ref byte bytes = ref Unsafe.As<ulong, byte>(ref MemoryMarshal.GetReference(entry));
            if (shape.HashOffset >= 0)
            {
                (ulong low, ulong high) = KeyWords.Of(keys[g]);
                Unsafe.WriteUnaligned(ref Unsafe.AddByteOffset(ref bytes, shape.HashOffset), TableHash(low, high));
            }

            Unsafe.WriteUnaligned(ref Unsafe.AddByteOffset(ref bytes, keyOffset), keys[g]);
            n++;
        }

        written = n;
        return g;
    }

    /// <summary>Counts each key but group <paramref name="skip"/>'s by its part, as <see cref="Scatter"/> would place it in <paramref name="lane"/>'s core.</summary>
    internal static void CountParts<TKey>(ReadOnlySpan<TKey> keys, int skip, Span<int> counts, LaneCore lane)
        where TKey : unmanaged
    {
        for (int g = 0; g < keys.Length; g++)
        {
            if (g != skip)
            {
                counts[lane.PartOf(keys[g])]++;
            }
        }
    }

    /// <summary>The part of each entry of <paramref name="batch"/> from <paramref name="first"/> on, one for each of <paramref name="parts"/>, as <see cref="Scatter"/> would place it in <paramref name="lane"/>'s core.</summary>
    internal static void PartsOf<TKey>(PartBatch batch, int first, LaneCore lane, Span<int> parts)
        where TKey : unmanaged
    {
        EntryShape shape = lane.Shape;
        for (int i = 0; i < parts.Length; i++)
        {
            parts[i] = lane.PartOf(KeyAt<TKey>(batch, shape, first + i));
        }
    }

    /// <summary>An integer key as a long, as <see cref="FixedKeys{TValue}"/> numbers it by value; an unsigned one past the longs as a negative.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static long Integer<TKey>(TKey key)
        where TKey : unmanaged =>
        typeof(TKey) == typeof(sbyte) ? Unsafe.BitCast<TKey, sbyte>(key)
        : typeof(TKey) == typeof(short) ? Unsafe.BitCast<TKey, short>(key)
        : typeof(TKey) == typeof(int) ? Unsafe.BitCast<TKey, int>(key)
        : typeof(TKey) == typeof(long) ? Unsafe.BitCast<TKey, long>(key)
        : typeof(TKey) == typeof(byte) ? Unsafe.BitCast<TKey, byte>(key)
        : typeof(TKey) == typeof(ushort) ? Unsafe.BitCast<TKey, ushort>(key)
        : typeof(TKey) == typeof(uint) ? Unsafe.BitCast<TKey, uint>(key)
        : typeof(TKey) == typeof(ulong) ? (long)Unsafe.BitCast<TKey, ulong>(key)
        : throw new NotSupportedException("Only integer keys are numbered by value.");

    /// <summary>The bits of each entry's key's hash from <paramref name="shift"/> up, under <paramref name="mask"/>.</summary>
    internal static void TablesOf<TKey>(PartBatch batch, EntryShape shape, int shift, int mask, Span<int> tables)
        where TKey : unmanaged
    {
        ulong seed = MergeHash.Seed;
        tables = tables[..batch.Count];
        for (int i = 0; i < tables.Length; i++)
        {
            tables[i] = (int)(Hash(KeyAt<TKey>(batch, shape, i), seed) >> shift) & mask;
        }
    }

    /// <summary>The key of entry <paramref name="entry"/> of a batch.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static TKey KeyAt<TKey>(PartBatch batch, EntryShape shape, int entry)
        where TKey : unmanaged
    {
        if ((uint)entry >= (uint)batch.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(entry));
        }

        ref byte first = ref Unsafe.As<ulong, byte>(ref Unsafe.Add(ref batch.Words.GetReference(), (nint)batch.Start));
        return Unsafe.ReadUnaligned<TKey>(ref Unsafe.AddByteOffset(ref first, ((nint)entry * shape.Words * sizeof(ulong)) + shape.KeyOffset));
    }

    /// <summary>The hash entry <paramref name="entry"/> of a batch carries (<see cref="EntryShape.HashOffset"/>), as <see cref="TableHash"/> took it.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static uint HashAt(PartBatch batch, EntryShape shape, int entry)
    {
        if ((uint)entry >= (uint)batch.Count || shape.HashOffset < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(entry));
        }

        ref byte first = ref Unsafe.As<ulong, byte>(ref Unsafe.Add(ref batch.Words.GetReference(), (nint)batch.Start));
        return Unsafe.ReadUnaligned<uint>(ref Unsafe.AddByteOffset(ref first, ((nint)entry * shape.Words * sizeof(ulong)) + shape.HashOffset));
    }

    /// <summary>
    /// A key's hash in a sub-table under no seed, its words folded (<see cref="KeyWords"/>) then their
    /// halves: what <see cref="WideKeyTable{TValue}"/> takes for any key but a short text's.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static uint TableHash(ulong low, ulong high)
    {
        ulong folded = low ^ high;
        return (uint)(folded ^ (folded >> 32));
    }
}
